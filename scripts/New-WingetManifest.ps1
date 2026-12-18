#Requires -Version 7.0
<#
.SYNOPSIS
  Finishes a Sonolocal release after Microsoft Store certification.

.DESCRIPTION
  The release workflow (.github/workflows/release-artifact.yml) builds the Store
  submission package, uploads it as a workflow artifact and creates the GitHub
  release as a DRAFT. After the package passed Store certification:

    1. Download the Store-signed MSIX from Partner Center
       (Submission > Packages) - it is the only installable package of the
       release.
    2. Run this script with it:
         pwsh scripts/New-WingetManifest.ps1 -MsixPath <downloads>\Sonolocal_<version>.0_x64.msix

  The script
    * verifies the package against the checked-in Package.appxmanifest (identity,
      publisher, version): it must be the package of this release and it must be
      signed;
    * attaches it to the draft release v<version> (replacing an older asset of the
      same name) and publishes the release - published releases are immutable,
      so nothing can be attached afterwards;
    * renders the winget manifests from winget/templates (version, release date,
      installer URL, the SHA-256 of the file and of its signature, and the package
      family name derived from the publisher) and validates them with winget when
      winget is installed;
    * commits the manifests onto a branch of the winget-pkgs fork and opens the
      pull request to microsoft/winget-pkgs.

  Every step is idempotent: a second run attaches nothing new, leaves a published
  release alone and finds the existing pull request.

  Needs the GitHub CLI (gh) logged in and git.

.PARAMETER MsixPath
  The Store-signed MSIX downloaded from Partner Center.

.PARAMETER Version
  The released version (MAJOR.MINOR.PATCH). Defaults to the <Version> in
  Directory.Build.props.

.PARAMETER Fork
  The winget-pkgs fork (owner/repo) the pull request branch is pushed to.

.PARAMETER WorkDir
  Scratch directory for the winget-pkgs checkout and the rendered manifests.
  Default: %TEMP%\sonolocal-winget.

.PARAMETER ManifestOnly
  Only verify the package and render the manifests into <WorkDir>\manifests:
  nothing is attached, published, committed or pushed.

.PARAMETER SkipRelease
  Do not attach or publish. The release must already be published when the pull
  request is opened, because the winget validation downloads the installer.

.EXAMPLE
  pwsh scripts/New-WingetManifest.ps1 -MsixPath .\Sonolocal_0.20.0.0_x64.msix

.EXAMPLE
  pwsh scripts/New-WingetManifest.ps1 -MsixPath .\Sonolocal_0.20.0.0_x64.msix -ManifestOnly
#>
param(
    [Parameter(Mandatory)][string] $MsixPath,
    [string] $Version,
    [string] $Fork = 'JohannesHolzhaeuer/winget-pkgs',
    [string] $WorkDir = (Join-Path ([IO.Path]::GetTempPath()) 'sonolocal-winget'),
    [switch] $ManifestOnly,
    [switch] $SkipRelease
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$appxManifestPath = Join-Path $repoRoot 'src/Sonolocal/Package.appxmanifest'
$templatesDir = Join-Path $repoRoot 'winget/templates'
$upstream = 'microsoft/winget-pkgs'

function Invoke-Native {
    # Runs a command, returns its output lines and fails the script on a non-zero exit code.
    # The parameters are named so that no git/gh flag (-C, -c, -m, ...) is taken for one of them.
    param([Parameter(Mandatory, Position = 0)][string] $Exe, [Parameter(ValueFromRemainingArguments)][string[]] $Arguments)
    $output = & $Exe @Arguments
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) { throw "'$Exe $($Arguments -join ' ')' failed with exit code $exitCode" }
    return @($output | Where-Object { $null -ne $_ })
}

function Invoke-Git {
    # git -C <directory> ...
    param([Parameter(Mandatory, Position = 0)][string] $Directory, [Parameter(ValueFromRemainingArguments)][string[]] $Arguments)
    Invoke-Native -Exe git -Arguments (@('-C', $Directory) + $Arguments)
}

function Get-PackageFamilyName {
    # <Name>_<publisher id>. The publisher id is the Crockford Base32 encoding of the
    # first 8 bytes of the SHA-256 hash of the UTF-16 encoded publisher string - the
    # way Windows derives it. It matches the package family name on Partner Center's
    # Product identity page.
    param([Parameter(Mandatory)][string] $Name, [Parameter(Mandatory)][string] $Publisher)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $hash = $sha.ComputeHash([Text.Encoding]::Unicode.GetBytes($Publisher)) } finally { $sha.Dispose() }
    $alphabet = '0123456789abcdefghjkmnpqrstvwxyz'
    $bits = ($hash[0..7] | ForEach-Object { [Convert]::ToString($_, 2).PadLeft(8, '0') }) -join ''
    $bits += '0'
    $publisherId = ''
    for ($i = 0; $i -lt 65; $i += 5) { $publisherId += $alphabet[[Convert]::ToInt32($bits.Substring($i, 5), 2)] }
    return "${Name}_$publisherId"
}

function Get-StreamSha256 {
    param([Parameter(Mandatory)][IO.Stream] $Stream)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($Stream)) -replace '-', '') } finally { $sha.Dispose() }
}

# The released version and the identity the package must carry come from the repo.
if (-not $Version) {
    $props = Get-Content (Join-Path $repoRoot 'Directory.Build.props') -Raw
    $Version = [regex]::Match($props, '<Version>([^<]+)</Version>').Groups[1].Value
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "version '$Version' is not MAJOR.MINOR.PATCH" }
$tag = "v$Version"

[xml]$appxManifest = Get-Content $appxManifestPath -Raw
$expected = $appxManifest.Package.Identity
$MsixPath = (Resolve-Path $MsixPath).Path
$fileName = Split-Path $MsixPath -Leaf

# 1. Verify the package: the identity of this release, x64 and signed.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$package = [IO.Compression.ZipFile]::OpenRead($MsixPath)
try {
    $manifestEntry = $package.GetEntry('AppxManifest.xml')
    if ($null -eq $manifestEntry) { throw "no AppxManifest.xml in $MsixPath" }
    $reader = [IO.StreamReader]::new($manifestEntry.Open())
    try { [xml]$packageManifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
    $identity = $packageManifest.Package.Identity
    if ($identity.Name -ne $expected.Name) { throw "package identity name '$($identity.Name)' is not '$($expected.Name)' - not a Sonolocal package" }
    if ($identity.Publisher -ne $expected.Publisher) { throw "package publisher '$($identity.Publisher)' is not the Store publisher '$($expected.Publisher)' of Package.appxmanifest" }
    if ($identity.Version -ne "$Version.0") { throw "package version $($identity.Version) does not match the release version $Version" }
    if ($identity.ProcessorArchitecture -ne 'x64') { throw "package architecture is $($identity.ProcessorArchitecture), expected x64" }
    $signatureEntry = $package.GetEntry('AppxSignature.p7x')
    if ($null -eq $signatureEntry) { throw "$fileName is not signed" }
    $signatureStream = $signatureEntry.Open()
    try { $signatureSha256 = Get-StreamSha256 $signatureStream } finally { $signatureStream.Dispose() }
}
finally { $package.Dispose() }

$installerSha256 = (Get-FileHash $MsixPath -Algorithm SHA256).Hash
$packageFamilyName = Get-PackageFamilyName -Name $identity.Name -Publisher $identity.Publisher
try {
    $signatureStatus = (Get-AuthenticodeSignature $MsixPath).Status
}
catch {
    $signatureStatus = "unknown ($($_.Exception.Message))"
}
if ($signatureStatus -ne 'Valid') {
    Write-Warning "the signature of $fileName is not trusted on this machine ($signatureStatus); it must be the Store signature"
}

Write-Output "package OK: $fileName"
Write-Output "  identity $($identity.Name) $($identity.Version) x64, family $packageFamilyName"
Write-Output "  installer SHA256 $installerSha256"
Write-Output "  signature SHA256 $signatureSha256"

# 2. Attach the package to the release and publish it.
$origin = Invoke-Git $repoRoot remote get-url origin | Select-Object -First 1
if ($origin -notmatch '[:/]([^/:]+/[^/]+?)(\.git)?/?$') { throw "cannot read the GitHub repository from the origin remote '$origin'" }
$repo = $Matches[1]
$installerUrl = "https://github.com/$repo/releases/download/$tag/$([Uri]::EscapeDataString($fileName))"

if ($ManifestOnly) {
    $releaseDate = (Get-Date).ToString('yyyy-MM-dd')
}
else {
    $release = ((Invoke-Native gh release view $tag --json isDraft,publishedAt,assets) -join "`n") | ConvertFrom-Json
    $hasAsset = @($release.assets | Where-Object { $_.name -eq $fileName }).Count -gt 0
    if (-not $hasAsset) {
        if (-not $release.isDraft) { throw "release $tag is published and has no asset $fileName - published releases are immutable" }
        Invoke-Native gh release upload $tag $MsixPath | Out-Null
        Write-Output "attached $fileName to release $tag"
    }
    if ($release.isDraft -and -not $SkipRelease) {
        Invoke-Native gh release edit $tag --draft=false | Out-Null
        $release = ((Invoke-Native gh release view $tag --json isDraft,publishedAt,assets) -join "`n") | ConvertFrom-Json
        Write-Output "published release $tag"
    }
    if ($release.isDraft) { throw "release $tag is still a draft: publish it first (run without -SkipRelease) - the winget validation downloads the installer" }
    $releaseDate = ([DateTime]$release.publishedAt).ToString('yyyy-MM-dd')
}

# 3. Render the manifests from the templates.
$manifestDir = Join-Path $WorkDir "manifests/JohannesHolzhaeuer.Sonolocal/$Version"
$values = [ordered]@{
    '{{VERSION}}' = $Version
    '{{RELEASE_DATE}}' = $releaseDate
    '{{INSTALLER_URL}}' = $installerUrl
    '{{INSTALLER_SHA256}}' = $installerSha256
    '{{SIGNATURE_SHA256}}' = $signatureSha256
    '{{PACKAGE_FAMILY_NAME}}' = $packageFamilyName
}
New-Item -ItemType Directory -Path $manifestDir -Force | Out-Null
foreach ($template in Get-ChildItem $templatesDir -Filter '*.yaml') {
    $text = Get-Content $template.FullName -Raw
    foreach ($placeholder in $values.Keys) { $text = $text.Replace($placeholder, $values[$placeholder]) }
    if ($text -match '\{\{[A-Z_]+\}\}') { throw "unfilled placeholder in $($template.Name)" }
    [IO.File]::WriteAllText((Join-Path $manifestDir $template.Name), $text, [Text.UTF8Encoding]::new($false))
}
Write-Output "manifests rendered: $manifestDir"

if (Get-Command winget -ErrorAction SilentlyContinue) {
    Invoke-Native winget validate --manifest $manifestDir | ForEach-Object { Write-Output "  $_" }
    Write-Output 'winget validate OK'
}
else {
    Write-Output 'winget is not installed: manifest validation skipped'
}

if ($ManifestOnly) { return }

# 4. Commit the manifests onto a branch of the winget-pkgs fork and open the pull request.
$forkOwner = $Fork.Split('/')[0]
$branch = "sonolocal-$Version"
$checkout = Join-Path $WorkDir 'winget-pkgs'
$manifestPath = "manifests/j/JohannesHolzhaeuer/Sonolocal/$Version"
$forkUrl = "https://github.com/$Fork.git"
if ((& gh config get git_protocol --host github.com) -eq 'ssh') { $forkUrl = "git@github.com:$Fork.git" }

$existing = Invoke-Native gh pr list --repo $upstream --head "${forkOwner}:$branch" --state open --json url --jq '.[].url'
if (@($existing).Count -gt 0) {
    Write-Output "pull request already exists: $(@($existing)[0])"
    return
}

if (-not (Test-Path (Join-Path $checkout '.git'))) {
    # A sparse, blobless clone: only the manifests of this package are checked out.
    New-Item -ItemType Directory -Path $checkout -Force | Out-Null
    Invoke-Native git clone --depth 1 --filter=blob:none --sparse "https://github.com/$upstream.git" $checkout | Out-Null
}
Invoke-Git $checkout sparse-checkout set manifests/j/JohannesHolzhaeuer | Out-Null
$remotes = @(Invoke-Git $checkout remote | ForEach-Object { $_.Trim() })
if ($remotes -notcontains 'fork') {
    Invoke-Git $checkout remote add fork $forkUrl
}
Invoke-Git $checkout fetch origin master --depth 1 | Out-Null
Invoke-Git $checkout checkout -B $branch origin/master | Out-Null

$target = Join-Path $checkout $manifestPath
New-Item -ItemType Directory -Path $target -Force | Out-Null
Copy-Item (Join-Path $manifestDir '*.yaml') $target
Invoke-Git $checkout add -- $manifestPath | Out-Null

# The commit author is the git identity; without one, the GitHub account gh is logged in with.
$userName = (& git -C $checkout config user.name) | Select-Object -First 1
$userEmail = (& git -C $checkout config user.email) | Select-Object -First 1
if (-not $userName -or -not $userEmail) {
    $id, $login = ((Invoke-Native gh api user --jq '[.id, .login] | @tsv') -join '') -split "`t"
    $userName = $login
    $userEmail = "${id}+${login}@users.noreply.github.com"
}
Invoke-Git $checkout -c "user.name=$userName" -c "user.email=$userEmail" commit --quiet `
    -m "New version: JohannesHolzhaeuer.Sonolocal version $Version" | Out-Null
Invoke-Git $checkout push --force fork "${branch}:${branch}" 2>&1 | ForEach-Object { Write-Output "  $_" }

$pullRequest = Invoke-Native gh pr create --repo $upstream --base master --head "${forkOwner}:${branch}" `
    --title "New version: JohannesHolzhaeuer.Sonolocal version $Version" `
    --body "Version $Version of JohannesHolzhaeuer.Sonolocal (the Microsoft Store-signed MSIX)."
Write-Output "pull request opened: $(@($pullRequest)[0])"
