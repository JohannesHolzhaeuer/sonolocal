# Generates the raster images of Sonolocal from the SVG icon master
# (src/Sonolocal/Assets/sonolocal-icon.svg) - see scripts/Generate-Icons.py.
#
#   pwsh scripts/Generate-Icons.ps1            # Assets only (what the build needs)
#   pwsh scripts/Generate-Icons.ps1 -Store     # Store listing images only
#   pwsh scripts/Generate-Icons.ps1 -All       # both
#
# The GenerateIcons MSBuild target in Sonolocal.csproj runs this with
# -Assets before every build (incrementally: only when the SVG or the
# generator is newer than the outputs), so a plain `dotnet build` works.
# The release workflow runs it with -All; the Store images are never
# committed, only uploaded as a release artifact. Needs Python 3 + Pillow
# (`python -m pip install pillow`).

param(
    [switch]$Store,
    [switch]$All
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$generator = Join-Path $PSScriptRoot 'Generate-Icons.py'

$python = $null
foreach ($candidate in @('python', 'python3', 'py')) {
    if (Get-Command $candidate -ErrorAction SilentlyContinue) {
        $python = $candidate
        break
    }
}
if (-not $python) {
    throw 'Python 3 was not found on the PATH - install it, then: python -m pip install pillow'
}
& $python -c "import PIL" 2>$null
if ($LASTEXITCODE -ne 0) {
    throw 'Pillow is not installed - install it with: python -m pip install pillow'
}

$args = @($generator)
if ($All) {
    $args += '--all'
}
elseif ($Store) {
    $args += '--store'
}
else {
    $args += '--assets'
}
& $python @args
if ($LASTEXITCODE -ne 0) {
    throw 'icon generation failed'
}
