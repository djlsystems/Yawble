# The desktop repository's full test run on Windows: the steps of scripts/test-all.sh (scripts/test-steps.ps1), each
# run through the recorder scripts/test-run/test-run.mjs, so the run is written to a run folder as it goes
# (run.json, events.jsonl with one event per test, summary.json, failed.json, and the .NET TRX files in trx\).
#
#   scripts\test.ps1                                  every step
#   scripts\test.ps1 -Only build,core                 the named steps, in table order (an unknown name is refused)
#   scripts\test.ps1 -Only core -Filter 'A.B.C|D.E.F' the core step runs only those tests (full names, | between)
#   scripts\test.ps1 -Only core -StepName 'core (rerun)'  the one chosen step, recorded under that name
#
# Every chosen step runs, whatever an earlier one returned. The exit code is the first failing step's, 0 when all pass.
# Run folders go to $env:YAWBLE_TEST_RUNS (default ~/yawble-runs/test-runs). When YAWBLE_TEST_RUN_DIR names a run that
# has not ended (a caller such as release.ps1 started it), the steps are recorded into it and the caller ends it.
# run.json records -Filter as the run's filter and the -Only steps as only. When the recorder cannot start a run, the
# steps still run, unrecorded. The last line is the steps' exit codes, after the run folder.
# A step whose package has no node_modules gets `npm ci --no-audit --no-fund` there first; if that fails, so does the
# step. Without the build step, the .NET steps build for themselves.
# YAWBLE_TEST_STEPS_FILE (for scripts/tests/test-steps.tests.ps1 only): a JSON list of steps that replaces the table.
# Written for Windows PowerShell 5.1 as well as PowerShell 7.
param(
    [string[]]$Only,
    [string]$Filter,
    [string]$StepName
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'test-steps.ps1')
$root = Split-Path -Parent $PSScriptRoot
$recorder = Join-Path $PSScriptRoot 'test-run/test-run.mjs'

function Get-StepTable {
    param([string]$RunDir, [bool]$NoBuild)
    if ($env:YAWBLE_TEST_STEPS_FILE) {
        $list = Get-Content -Raw -LiteralPath $env:YAWBLE_TEST_STEPS_FILE | ConvertFrom-Json
        return @($list | ForEach-Object {
                $dir = if ([IO.Path]::IsPathRooted("$($_.Dir)")) { "$($_.Dir)" } else { Join-Path $root "$($_.Dir)" }
                [pscustomobject]@{ Name = "$($_.Name)"; Dir = $dir; Parse = "$($_.Parse)"; Command = @($_.Command | ForEach-Object { "$_" }); Needs = @($_.Needs | Where-Object { $_ } | ForEach-Object { "$_" }) }
            })
    }
    return @(Get-TestSteps -Root $root -RunDir $RunDir -Filter $Filter -NoBuild $NoBuild)
}

# The names first: an unknown -Only name is refused before anything runs.
try {
    $chosenNames = @(Select-TestSteps -Steps (Get-StepTable -RunDir '' -NoBuild $true) -Only $Only | ForEach-Object { $_.Name })
} catch {
    Write-Host "test.ps1: $($_.Exception.Message)"
    exit 2
}
if ($StepName -and $chosenNames.Count -ne 1) {
    Write-Host 'test.ps1: -StepName names one step; choose exactly one with -Only.'
    exit 2
}
$suiteNames = if ($StepName) { @($StepName) } else { $chosenNames }

# Join the caller's run when it has not ended; otherwise start one. No run folder: the steps run unrecorded.
$previousRunDir = $env:YAWBLE_TEST_RUN_DIR
$joined = $false
if ($previousRunDir) {
    try {
        $existing = Get-Content -Raw -LiteralPath (Join-Path $previousRunDir 'run.json') | ConvertFrom-Json
        $joined = ($null -eq $existing.endedAt)
    } catch {
        $joined = $false
    }
}
$runDir = $null
# run.json records -Filter as the run's filter and -Only as the steps chosen (only), so a partial run is known as one.
$startArgs = @('start', '--repo', 'desktop', '--suites', ($suiteNames -join ','), '--pid', $PID)
if ($Filter) { $startArgs += @('--filter', $Filter) }
if ($Only) { $startArgs += @('--only', ($chosenNames -join ',')) }
# In the repository root, so the run is at this checkout's commit wherever the script was started from.
Push-Location -LiteralPath $root
try {
    $runDir = @(& node $recorder @startArgs | Where-Object { "$_".Trim() }) | Select-Object -Last 1
} catch {
    Write-Host "test-run: recording stopped: $($_.Exception.Message)"
} finally {
    Pop-Location
}
if ($runDir) { $runDir = "$runDir".Trim() } else { $joined = $false }
$env:YAWBLE_TEST_RUN_DIR = $runDir
if ($runDir) { Write-Host "Run folder: $runDir" }

$steps = @(Get-StepTable -RunDir $runDir -NoBuild ($chosenNames -contains 'build') | Where-Object { $chosenNames -contains $_.Name })
$exitCode = 0
$results = @()
$finished = $false
try {
    foreach ($step in $steps) {
        $label = if ($StepName) { $StepName } else { $step.Name }
        Write-Host ''
        Write-Host "== $label =="
        $code = 0
        foreach ($package in @($step.Needs)) {
            if (Test-Path -LiteralPath (Join-Path $package 'node_modules')) { continue }
            Write-Host "npm ci in $package"
            Push-Location -LiteralPath $package
            try {
                & npm ci --no-audit --no-fund
                $code = $LASTEXITCODE
            } catch {
                Write-Host "npm ci could not start: $($_.Exception.Message)"
                $code = 1
            } finally {
                Pop-Location
            }
            if ($code -ne 0) {
                Write-Host "npm ci in $package failed (exit code $code); the $label step fails with it."
                break
            }
        }
        if ($code -eq 0) {
            $program = $step.Command[0]
            $arguments = @($step.Command | Select-Object -Skip 1)
            Push-Location -LiteralPath $step.Dir
            try {
                & node $recorder suite $label --parse (Get-RecorderParse $step.Parse) -- $program @arguments
                $code = $LASTEXITCODE
            } catch {
                Write-Host "The $label step could not start: $($_.Exception.Message)"
                $code = 1
            } finally {
                Pop-Location
            }
        }
        if ($null -eq $code) { $code = 1 }
        $results += "$label $code"
        if ($code -ne 0 -and $exitCode -eq 0) { $exitCode = $code }
    }
    $finished = $true
} finally {
    # A run stopped part way (Ctrl+C, an error here) does not end as passed.
    if (-not $finished -and $exitCode -eq 0) { $exitCode = 1 }
    if ($runDir -and -not $joined) {
        try {
            & node $recorder end --exit $exitCode
        } catch {
            Write-Host "test-run: recording stopped: $($_.Exception.Message)"
        }
    }
    $env:YAWBLE_TEST_RUN_DIR = $previousRunDir
}

Write-Host ''
if ($runDir) { Write-Host "Run folder: $runDir" }
Write-Host "Steps (exit codes): $($results -join ', ')"
exit $exitCode
