# MC/DC gate for Transcribe.Core.
#
# No .NET coverage tool measures modified condition/decision coverage
# directly (coverlet and Microsoft's collector report line, branch and
# method coverage only). For C#'s short-circuit `&&` and `||`, every IL
# branch is one condition's outcome, so a decision whose every branch
# outcome was taken demonstrates each condition changing the decision's
# result with the others held - i.e. MC/DC. This script enforces exactly
# that, decision by decision: every line of the cobertura report that
# carries branch points must show 100 % condition coverage. One line can
# aggregate several decisions, so a violation may hide among them - cover
# all of them.
#
# The report's header branch total can stay below 100 % through
# compiler-generated branches (async state machines) that no source line
# carries; they are not decisions and the gate deliberately ignores them.
# The same holds for bitwise `&` and `|` on bool operands, which are always
# evaluated and produce no branches - there are none in this codebase; if
# one is introduced, verify it by hand.
#
# Run right after the coverage test run, which (re)writes the report:
#   dotnet test tests/Transcribe.Core.Tests/Transcribe.Core.Tests.csproj -p:CollectCoverage=true
#   pwsh scripts/Test-Mcdc.ps1

param([string]$ReportPath = (Join-Path $PSScriptRoot '..\coverage.cobertura.xml'))

if (-not (Test-Path $ReportPath)) {
    throw "no coverage report at '$ReportPath' - run the Core tests with -p:CollectCoverage=true first"
}

[xml]$coverage = Get-Content $ReportPath
$sourceDir = @($coverage.coverage.sources.source | Where-Object { $_ }) | Select-Object -First 1
$decisionLines = 0
$outcomes = 0
$violations = @()
foreach ($class in $coverage.coverage.packages.package.classes.class) {
    foreach ($line in $class.lines.line) {
        if ($line.branch -ne 'true') { continue }
        $decisionLines++
        if ($line.'condition-coverage' -match '\((\d+)/(\d+)\)') {
            $outcomes += [int]$Matches[2]
            if ($Matches[1] -ne $Matches[2]) {
                $violations += [pscustomobject]@{ File = $class.filename; Line = $line.number; Coverage = $line.'condition-coverage' }
            }
        }
        else {
            $violations += [pscustomobject]@{ File = $class.filename; Line = $line.number; Coverage = 'missing' }
        }
    }
}

if ($violations.Count -gt 0) {
    Write-Output "MC/DC violations: $($violations.Count) of $decisionLines decision lines are not fully covered:"
    foreach ($violation in $violations) {
        $text = ''
        try {
            $lines = Get-Content (Join-Path $sourceDir $violation.File) -ErrorAction Stop
            $text = $lines[[int]$violation.Line - 1].Trim()
        }
        catch {
            # the source file may be unavailable; the location alone identifies the gap
        }

        Write-Output ("  {0}:{1} [{2}] {3}" -f $violation.File, $violation.Line, $violation.Coverage, $text)
    }

    exit 1
}

Write-Output "MC/DC OK: $decisionLines decision lines, $outcomes condition outcomes, all fully covered."
exit 0
