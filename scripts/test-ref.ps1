# Runs the desktop suites of any commit on this machine without touching this checkout: adds a detached git worktree
# at -Ref in a fresh folder under $env:TEMP (ytr-<8 hex>), runs that worktree's own scripts\test.ps1 (so the commit's
# own steps are what run), passes its exit code through, and always removes the worktree afterwards (when git cannot,
# the folder is deleted with a few retries; a warning names it only when it is still there).
# Never changes this checkout's working tree or current branch, never commits, never pushes.
#
#   scripts\test-ref.ps1 -Ref 1a2b3c4d                           every step
#   scripts\test-ref.ps1 -Ref origin/some-branch -Only core      the named steps (test.ps1 -Only)
#   scripts\test-ref.ps1 -Ref 1a2b3c4d -Only core -Filter 'A.B.C|D.E.F'   core tests by full test, class or namespace name (test.ps1 -Filter)
#
# A commit with no scripts\test.ps1 is refused in one line with exit code 2. When a chosen step needs node_modules
# (shell, typecheck, lint, shell-build, fuses, e2e, or every step), `npm ci --no-audit --no-fund` runs first in the
# worktree's shell\ folder. The run is recorded when the commit has scripts\test-run\test-run.mjs: this script starts
# the run (with -Filter as its filter and -Only as the steps chosen), records npm ci as its own step, lets the commit's
# test.ps1 join it and ends it with the exit code; a commit without the recorder runs unrecorded and says so. Run as a
# host task (YAWBLE_HOST_TASK set, with YAWBLE_TEAM when the task belongs to a team), the run's starter (YAWBLE_TEST_RUN_BY) is host-task:<task> (<team>), or host-task:<task>
# without a team; otherwise it is left as it is. The last line is the one test.ps1 prints last.
# With the e2e step chosen (-Only e2e, or every step), the Playwright JSON report shell\test-results\e2e-results.json
# is copied from the worktree to the same path in this checkout before the worktree goes (an older one there is
# deleted at the start). The npm ci step adds the run-report line `::yawble step npm ci`.
# YAWBLE_TEST_REF_NPM_CI (for scripts/tests/test-ref.tests.ps1 only): a node script that runs in place of npm ci.
# Written for Windows PowerShell 5.1 as well as PowerShell 7.
param([string]$Ref, [string[]]$Only, [string]$Filter)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($Ref) -or $Ref.StartsWith('-')) {
    throw "Give -Ref a branch or commit; it may not be empty or start with '-'."
}
$root = Split-Path -Parent $PSScriptRoot
# Git for Windows stops at 260 characters ("Filename too long") without core.longpaths; a checkout or a temp folder
# under a deep profile (an app's sandbox) goes past that, so every git call here turns it on.
$git = @('-c', 'core.longpaths=true', '-C', $root)
$commit = git @git rev-parse --verify --quiet "$Ref^{commit}"
if ($LASTEXITCODE -ne 0 -or -not $commit) { throw "No commit found for -Ref $Ref" }
$onlyNames = @($Only | ForEach-Object { "$_" -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
# The e2e step's Playwright JSON report is written in the worktree, which is removed at the end: it is copied to the
# same path in this checkout first, so the run's results outlive the worktree. A report from an earlier run there is
# deleted when e2e is chosen, so the file is always this run's (or missing).
$e2eReportPath = 'shell\test-results\e2e-results.json'
$e2eReportOut = Join-Path $root $e2eReportPath
$e2eChosen = ($onlyNames.Count -eq 0) -or ($onlyNames -contains 'e2e')
if ($e2eChosen) {
    try { if (Test-Path -LiteralPath $e2eReportOut) { Remove-Item -LiteralPath $e2eReportOut -Force -ErrorAction Stop } } catch { }
}

$tree = Join-Path $env:TEMP ("ytr-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
git @git worktree add --quiet --detach -- $tree $commit
if ($LASTEXITCODE -ne 0) { throw "git worktree add at $Ref failed" }
$code = 1
$finished = $false
$savedBy = $env:YAWBLE_TEST_RUN_BY
$savedRunDir = $env:YAWBLE_TEST_RUN_DIR
$runDir = $null
$joined = $false
$recorder = Join-Path $tree 'scripts/test-run/test-run.mjs'
try {
    $script = Join-Path $tree 'scripts\test.ps1'
    if (-not (Test-Path -LiteralPath $script)) {
        Write-Host "test-ref: $Ref ($commit) has no scripts\test.ps1; run it with its own test script, or on a later commit."
        $code = 2
    } else {
        Write-Host "Testing $Ref ($commit) in $tree"
        if ($env:YAWBLE_HOST_TASK) {
            $env:YAWBLE_TEST_RUN_BY = if ($env:YAWBLE_TEAM) { "host-task:$($env:YAWBLE_HOST_TASK) ($($env:YAWBLE_TEAM))" } else { "host-task:$($env:YAWBLE_HOST_TASK)" }
        }
        $needsNodeModules = ($onlyNames.Count -eq 0) -or (@($onlyNames | Where-Object { @('shell', 'typecheck', 'lint', 'shell-build', 'fuses', 'e2e') -contains $_ }).Count -gt 0)
        $recorded = Test-Path -LiteralPath $recorder
        if ($recorded) {
            # Join the caller's run when it has not ended; otherwise start one for this commit.
            if ($savedRunDir) {
                try {
                    $existing = Get-Content -Raw -LiteralPath (Join-Path $savedRunDir 'run.json') | ConvertFrom-Json
                    $joined = ($null -eq $existing.endedAt)
                } catch {
                    $joined = $false
                }
            }
            $suites = @()
            if ($needsNodeModules) { $suites += 'npm ci' }
            if ($onlyNames.Count -gt 0) {
                $suites += $onlyNames
            } else {
                try {
                    . (Join-Path $tree 'scripts\test-steps.ps1')
                    $suites += @(Get-TestSteps -Root $tree | ForEach-Object { $_.Name })
                } catch {
                    # The suites are the steps test.ps1 records as it runs.
                }
            }
            # The run carries -Filter as its filter and -Only as the steps chosen (test.ps1 joins it as it is).
            $startArgs = @('start', '--repo', 'desktop', '--suites', ($suites -join ','), '--commit', $commit, '--ref', $Ref, '--pid', $PID)
            if ($Filter) { $startArgs += @('--filter', $Filter) }
            if ($onlyNames.Count -gt 0) { $startArgs += @('--only', ($onlyNames -join ',')) }
            Push-Location -LiteralPath $tree
            try {
                $runDir = @(& node $recorder @startArgs | Where-Object { "$_".Trim() }) | Select-Object -Last 1
            } catch {
                Write-Host "test-run: recording stopped: $($_.Exception.Message)"
            } finally {
                Pop-Location
            }
            if ($runDir) { $runDir = "$runDir".Trim(); $env:YAWBLE_TEST_RUN_DIR = $runDir } else { $recorded = $false; $joined = $false }
        }
        if (-not $recorded) { Write-Host "test-ref: this run is not recorded (no recorder at $Ref)." }

        $code = 0
        if ($needsNodeModules) {
            $ci = if ($env:YAWBLE_TEST_REF_NPM_CI) { @('node', $env:YAWBLE_TEST_REF_NPM_CI) } else { @('npm', 'ci', '--no-audit', '--no-fund') }
            # The run-report line for this step (test.ps1 prints its own steps' lines after it).
            if ($env:YAWBLE_RUN_LINES_BY_CALLER -ne '1') { Write-Host '::yawble step npm ci' }
            Write-Host "npm ci in $(Join-Path $tree 'shell')"
            Push-Location -LiteralPath (Join-Path $tree 'shell')
            try {
                if ($runDir) {
                    & node $recorder suite 'npm ci' --parse none -- $ci[0] @($ci | Select-Object -Skip 1)
                } else {
                    & $ci[0] @($ci | Select-Object -Skip 1)
                }
                $code = $LASTEXITCODE
            } catch {
                Write-Host "npm ci could not start: $($_.Exception.Message)"
                $code = 1
            } finally {
                Pop-Location
            }
            if ($null -eq $code) { $code = 1 }
            if ($code -ne 0) { Write-Host "npm ci failed (exit code $code); the tests did not run." }
        }
        if ($code -eq 0) {
            $childArgs = @()
            if ($onlyNames.Count -gt 0) { $childArgs += @('-Only', ($onlyNames -join ',')) }
            if ($Filter) { $childArgs += @('-Filter', $Filter) }
            $shellExe = (Get-Process -Id $PID).Path
            & $shellExe -NoProfile -ExecutionPolicy Bypass -File $script @childArgs | ForEach-Object { Write-Host "$_" }
            $code = $LASTEXITCODE
            if ($null -eq $code) { $code = 1 }
        }
    }
    $finished = $true
} finally {
    # A run stopped part way (Ctrl+C, an error here) does not end as passed.
    if ($runDir -and -not $joined) {
        $endCode = if ($finished) { $code } else { 1 }
        try {
            & node $recorder end --exit $endCode
        } catch {
            Write-Host "test-run: recording stopped: $($_.Exception.Message)"
        }
    }
    $env:YAWBLE_TEST_RUN_BY = $savedBy
    $env:YAWBLE_TEST_RUN_DIR = $savedRunDir
    if ($e2eChosen) {
        $e2eReportIn = Join-Path $tree $e2eReportPath
        try {
            if (Test-Path -LiteralPath $e2eReportIn -PathType Leaf) {
                New-Item -ItemType Directory -Force -Path (Split-Path -Parent $e2eReportOut) | Out-Null
                Copy-Item -LiteralPath $e2eReportIn -Destination $e2eReportOut -Force -ErrorAction Stop
            }
        } catch { }
    }
    git @git worktree remove --force -- $tree
    # A file still held open (a test process not yet gone, a virus scanner) can make git give up: the folder is then
    # deleted here, retrying for about ten seconds, and git forgets the worktree.
    for ($try = 1; $try -le 5 -and (Test-Path -LiteralPath $tree); $try++) {
        try {
            Remove-Item -LiteralPath $tree -Recurse -Force -ErrorAction Stop
        } catch {
            if ($try -lt 5) { Start-Sleep -Seconds 2 }
        }
    }
    git @git worktree prune
    if (Test-Path -LiteralPath $tree) { Write-Warning "Could not remove the worktree $tree; delete the folder, then run: git worktree prune" }
}
exit $code
