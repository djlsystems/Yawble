# The desktop repository's full test run on Windows: the steps of scripts/test-all.sh (scripts/test-steps.ps1), each
# run through the recorder scripts/test-run/test-run.mjs, so the run is written to a run folder as it goes
# (run.json, events.jsonl with one event per test, summary.json, failed.json, and the .NET TRX files in trx\).
#
#   scripts\test.ps1                                  every step
#   scripts\test.ps1 -Only build,core                 the named steps, in table order (an unknown name is refused)
#   scripts\test.ps1 -Only core -Filter 'A.B.C|D.E.F' the core step runs only those tests (full test, class or namespace names, | between)
#   scripts\test.ps1 -Only core -StepName 'core (rerun)'  the one chosen step, recorded under that name
#
# Every chosen step runs, whatever an earlier one returned. The exit code is the first failing step's, 0 when all pass.
# Run folders go to $env:YAWBLE_TEST_RUNS (default ~/yawble-runs/test-runs). When YAWBLE_TEST_RUN_DIR names a run that
# has not ended (a caller such as release.ps1 started it), the steps are recorded into it and the caller ends it.
# run.json records -Filter as the run's filter and the -Only steps as only. When the recorder cannot start a run, the
# steps still run, unrecorded. The last line is the steps' exit codes, after the run folder.
# Run-report lines for a host task's runner are added among the others, which are unchanged: `::yawble progress 0/<n>
# steps` before the first step, `::yawble step <name>` before each step's blank line and heading, `::yawble failure
# <test>` for each failed test the run folder names for a failing step (at most 200 a step), `::yawble progress
# <done>/<n> steps` after each step, and `::yawble result passed|failed [<p> passed, <f> failed, <s> skipped]` (counts
# when the run folder recorded any) just before the closing blank line. Not printed when YAWBLE_RUN_LINES_BY_CALLER is
# 1 (release.ps1 reports its own run).
# A step whose package has no node_modules, or one out of date with its package-lock.json, gets
# `npm ci --no-audit --no-fund` there first (the log says why); if that fails, so does the step. Without the build step, the .NET steps build for themselves.
# YAWBLE_TEST_STEPS_FILE (for scripts/tests/test-steps.tests.ps1 only): a JSON list of steps that replaces the table.
# Written for Windows PowerShell 5.1 as well as PowerShell 7.
#   scripts\test.ps1 -Changed                         only the tests the change can affect (base: the merge base of HEAD
#                                                     and origin/main, else main, else the team bundle's main)
#   scripts\test.ps1 -Changed -Base <ref>             the same against another base; -Only narrows the chosen steps
#
# -Changed prints the base first: `base <sha8> (<where from>): <n> commits, <m> changed files`. With no origin/main,
# no main and no $env:YAWBLE_TEAM_BUNDLE it stops (exit 2) and asks for -Base.
# -Changed asks scripts/test-coverage/cli.mjs which core test classes the change (base to working tree) can affect, from
# the coverage map core/tests/coverage-map.json: the core step runs those classes, the shell step runs vitest related
# the changed shell files (no changed shell files: no shell step). The shell step runs whole when the CLI says shellAll
# (shell configuration, a removed or renamed file, a file type vitest does not import) or a listed file is not on disk.
# The e2e step (selection.json "e2e", printed as "e2e <mode>  <why>"): only the changed *.spec.ts files under
# shell/tests/e2e, else skipped; never every spec, which run only with -Only e2e (without -Changed) or in a full run; see docs/development.md.
# The selection is printed, written to the run folder
# as selection.json, and the run is recorded with filter changed:<base8> (changed:<base8> (all) when everything runs),
# so run-time medians ignore it. It is not combined with -Filter. When git fails the run is refused (exit 2).
# YAWBLE_TEST_SELECTION_FILE (for scripts/tests/test-steps.tests.ps1 only): a file that replaces the CLI call, holding
# the CLI's JSON, or { "exitCode": n, "stdout": "..." } for a failed call.
param(
    [string[]]$Only,
    [string]$Filter,
    [string]$StepName,
    [switch]$Changed,
    [string]$Base
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'test-steps.ps1')
$root = Split-Path -Parent $PSScriptRoot
$recorder = Join-Path $PSScriptRoot 'test-run/test-run.mjs'

# Why a package's node_modules is not current with its package-lock.json, or '' when it is. npm writes
# node_modules/.package-lock.json on every install, listing what is installed. The install is current when every
# package the lock names (except optional or platform-bound ones, which may be left out) is installed at the same
# version and nothing installed is missing from the lock. Compared by content, not timestamps: a checkout sets those.
$nodeModulesCompare = @'
const fs = require('fs');
const read = (f) => (JSON.parse(fs.readFileSync(f, 'utf8')).packages || {});
const want = read(process.argv[1]), have = read(process.argv[2]);
const bad = [];
for (const [k, v] of Object.entries(want)) {
  if (k === '' || v.link || v.optional || v.os || v.cpu) continue;
  if (!have[k]) bad.push(k + ' is not installed'); else if (have[k].version !== v.version) bad.push(k + ' is ' + have[k].version + ', the lock has ' + v.version);
}
for (const k of Object.keys(have)) if (!want[k]) bad.push(k + ' is not in the lock');
console.log(bad.slice(0, 3).join('; '));
'@
function Get-NodeModulesStale([string]$Package) {
    if (-not (Test-Path -LiteralPath (Join-Path $Package 'node_modules'))) { return 'node_modules is missing' }
    $lock = Join-Path $Package 'package-lock.json'
    if (-not (Test-Path -LiteralPath $lock)) { return '' }
    $hidden = Join-Path $Package 'node_modules/.package-lock.json'
    if (-not (Test-Path -LiteralPath $hidden)) { return 'node_modules is out of date with package-lock.json: it has no .package-lock.json' }
    $out = & node -e $nodeModulesCompare $lock $hidden
    if ($LASTEXITCODE -ne 0) { return 'node_modules could not be compared with package-lock.json' }
    $why = ("$out").Trim()
    if ($why) { return "node_modules is out of date with package-lock.json: $why" }
    return ''
}

function Get-StepTable {
    param([string]$RunDir, [bool]$NoBuild, [string[]]$Classes, [string[]]$ShellFiles, [bool]$ShellBuilt = $true, [string[]]$E2eSpecs)
    if ($env:YAWBLE_TEST_STEPS_FILE) {
        $list = Get-Content -Raw -LiteralPath $env:YAWBLE_TEST_STEPS_FILE | ConvertFrom-Json
        return @($list | ForEach-Object {
                $dir = if ([IO.Path]::IsPathRooted("$($_.Dir)")) { "$($_.Dir)" } else { Join-Path $root "$($_.Dir)" }
                $command = @($_.Command | ForEach-Object { "$_" })
                # The fake table has no classes or related files of its own: the selection is appended as arguments.
                if ("$($_.Name)" -eq 'core') { foreach ($c in @($Classes | Where-Object { $_ })) { $command += @('--filter-class', $c) } }
                if ("$($_.Name)" -eq 'shell' -and @($ShellFiles | Where-Object { $_ }).Count -gt 0) { $command += @('related') + @($ShellFiles) }
                if ("$($_.Name)" -eq 'e2e') { $command += @($E2eSpecs | Where-Object { $_ }) }
                $prepare = @($_.Prepare | Where-Object { $_ } | ForEach-Object {
                        $prepDir = if ([IO.Path]::IsPathRooted("$($_.Dir)")) { "$($_.Dir)" } else { Join-Path $root "$($_.Dir)" }
                        [pscustomobject]@{ Label = "$($_.Label)"; Dir = $prepDir; Command = @($_.Command | ForEach-Object { "$_" }) }
                    })
                [pscustomobject]@{ Name = "$($_.Name)"; Dir = $dir; Parse = "$($_.Parse)"; Command = $command; Needs = @($_.Needs | Where-Object { $_ } | ForEach-Object { "$_" }); Prepare = $prepare }
            })
    }
    return @(Get-TestSteps -Root $root -RunDir $RunDir -Filter $Filter -NoBuild $NoBuild -Classes $Classes -ShellFiles $ShellFiles -ShellBuilt $ShellBuilt -E2eSpecs $E2eSpecs)
}

if ($Changed -and $Filter) {
    Write-Host 'test.ps1: -Changed and -Filter are separate: choose one.'
    exit 2
}

# -Changed: the selection, before anything runs.
$selection = $null
$selectionJson = $null
$selectedClasses = @()
$shellFiles = @()
$shellAll = $false
$e2eMode = 'all'
$e2eSpecs = @()
$recordFilter = $Filter
if ($Changed) {
    $cliOut = ''
    $cliCode = 0
    if ($env:YAWBLE_TEST_SELECTION_FILE) {
        # The CLI's result in a file: its JSON, or { "exitCode": n, "stdout": "..." } for a failed call.
        $fake = Get-Content -Raw -LiteralPath $env:YAWBLE_TEST_SELECTION_FILE
        $fakeResult = $fake | ConvertFrom-Json
        if ($null -ne $fakeResult.PSObject.Properties['exitCode']) {
            $cliCode = [int]$fakeResult.exitCode
            $cliOut = "$($fakeResult.stdout)"
        } else {
            $cliOut = $fake
        }
    } else {
        $cliArgs = @('scripts/test-coverage/cli.mjs', 'select')
        if ($PSBoundParameters.ContainsKey('Base') -and $Base) { $cliArgs += @('--base', $Base) }
        $cliArgs += '--json'
        $cliCode = 1
        Push-Location -LiteralPath $root
        $ErrorActionPreference = 'Continue'
        try {
            $cliOut = (@(& node @cliArgs | ForEach-Object { "$_" }) -join "`n")
            $cliCode = $LASTEXITCODE
        } catch {
            $cliOut = $_.Exception.Message
        } finally {
            $ErrorActionPreference = 'Stop'
            Pop-Location
        }
    }
    if ($cliCode -ne 0) {
        Write-Host "test.ps1: $($cliOut.Trim())"
        exit 2
    }
    $selectionJson = $cliOut
    try {
        $selection = $selectionJson | ConvertFrom-Json
    } catch {
        Write-Host "test.ps1: the selection could not be read: $($_.Exception.Message)"
        exit 2
    }
    $base8 = "$($selection.base)"
    if ($base8.Length -gt 8) { $base8 = $base8.Substring(0, 8) }
    $recordFilter = "changed:$base8"
    if ($selection.all) {
        $recordFilter = "$recordFilter (all)"
    } else {
        $selectedClasses = @($selection.classes | ForEach-Object { "$($_.cls)" })
        $listedShellFiles = @($selection.shellFiles | Where-Object { $_ } | ForEach-Object { "$_" })
        $shellFiles = @($listedShellFiles | Where-Object { Test-Path -LiteralPath (Join-Path (Join-Path $root 'shell') $_) -PathType Leaf })
        $shellAll = [bool]$selection.shellAll
        if ($shellFiles.Count -lt $listedShellFiles.Count) {
            $shellAll = $true
            Write-Host 'shell: a changed shell file is not on disk; the whole shell step runs'
        }
        foreach ($w in @($selection.shellWhy | Where-Object { $_ })) { Write-Host "shell all  $w" }
        if ($shellAll) { $shellFiles = @() }
    }

    # The base and its reach first, so a too-wide diff is seen before the classes it pulled in.
    if ($selection.baseLine) {
        Write-Host "$($selection.baseLine)"
    } elseif ($selection.baseFrom) {
        Write-Host "base $base8 ($($selection.baseFrom)): $($selection.baseCommits) commits, $($selection.changedFiles) changed files"
    }

    # The summary: how many classes of the map's total, and why each.
    $commit8 = "$($selection.mapCommit)"
    if ($commit8.Length -gt 8) { $commit8 = $commit8.Substring(0, 8) }
    $mapText = if ($selection.mapCommit) { "(map $commit8 from $($selection.mapDate))" } else { '(map missing)' }
    if ($selection.all) {
        Write-Host "selected all core tests $mapText"
        foreach ($w in @($selection.why)) { Write-Host "all  $w" }
    } else {
        $of = if ($selection.mapCommit) { " of $($selection.mapClasses)" } else { '' }
        Write-Host "selected $($selectedClasses.Count) classes$of $mapText"
        foreach ($c in @($selection.classes)) { Write-Host "$($c.cls)  $($c.why)" }
    }
    if ($selection.mapLine) { Write-Host "$($selection.mapLine)" }
    if ($selection.stale -and $selection.staleText) { Write-Host "$($selection.staleText)" }
    foreach ($l in @($selection.unmappedLines | Where-Object { $_ })) { Write-Host "$l" }
    foreach ($l in @($selection.narrowedLines | Where-Object { $_ })) { Write-Host "$l" }

    # The e2e step: skipped or narrowed to the changed specs, never every spec (those run only with -Only e2e
    # without -Changed, or in a full run). A selection without a known e2e mode skips it, and so does a list of specs none of which is on
    # disk; a listed spec not on disk is dropped.
    $atRelease = 'the e2e specs run only with -Only e2e or a full run'
    $e2eProp = $selection.PSObject.Properties['e2e']
    $e2eValue = if ($e2eProp) { $e2eProp.Value } else { $null }
    $e2eMode = 'skip'
    $e2eWhy = @("the selection has no e2e part; $atRelease")
    if ($e2eValue -and "$($e2eValue.mode)" -in @('skip', 'specs')) {
        $e2eMode = "$($e2eValue.mode)"
        $e2eWhy = @($e2eValue.why | Where-Object { $_ } | ForEach-Object { "$_" })
    } elseif ($e2eValue) {
        $e2eWhy = @("the selection's e2e mode '$($e2eValue.mode)' is not run under -Changed; $atRelease")
    }
    $e2eChanged = $false
    if ($e2eMode -eq 'specs') {
        $listed = @($e2eValue.specs | Where-Object { $_ } | ForEach-Object { "$_" })
        $e2eSpecs = @($listed | Where-Object { Test-Path -LiteralPath (Join-Path (Join-Path $root 'shell') $_) -PathType Leaf })
        foreach ($m in @($listed | Where-Object { $e2eSpecs -notcontains $_ })) { $e2eWhy += "a changed e2e spec is not on disk: $m" }
        if ($e2eSpecs.Count -lt $listed.Count) { $e2eChanged = $true }
        if ($e2eSpecs.Count -eq 0) {
            $e2eMode = 'skip'
            $e2eWhy += 'no changed e2e spec is on disk'
        }
    }
    if ($e2eMode -ne "$($e2eValue.mode)" -or $e2eChanged) {
        # selection.json says what ran.
        $selection | Add-Member -NotePropertyName e2e -NotePropertyValue ([pscustomobject]@{ mode = $e2eMode; specs = @($e2eSpecs); why = @($e2eWhy) }) -Force
        $selectionJson = $selection | ConvertTo-Json -Depth 8
    }
    Write-Host "e2e $e2eMode  $($e2eWhy -join '; ')"
    if ($e2eMode -eq 'specs') { foreach ($s in $e2eSpecs) { Write-Host "e2e spec  $s" } }
}

# The names first: an unknown -Only name is refused before anything runs.
try {
    $chosenNames = @(Select-TestSteps -Steps (Get-StepTable -RunDir '' -NoBuild $true) -Only $Only | ForEach-Object { $_.Name })
} catch {
    Write-Host "test.ps1: $($_.Exception.Message)"
    exit 2
}
if ($Changed -and -not $selection.all -and -not $shellAll -and $shellFiles.Count -eq 0) {
    if ($chosenNames -contains 'shell') { Write-Host 'shell: no changed shell files' }
    $chosenNames = @($chosenNames | Where-Object { $_ -ne 'shell' })
}
if ($Changed -and $e2eMode -eq 'skip') {
    if ($chosenNames -contains 'e2e') { Write-Host 'e2e: skipped under -Changed (the e2e line above says why)' }
    $chosenNames = @($chosenNames | Where-Object { $_ -ne 'e2e' })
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
if ($recordFilter) { $startArgs += @('--filter', $recordFilter) }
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
if ($runDir -and $selectionJson) {
    try {
        [IO.File]::WriteAllText((Join-Path $runDir 'selection.json'), $selectionJson, (New-Object System.Text.UTF8Encoding($false)))
    } catch {
        Write-Host "test-run: selection.json not written: $($_.Exception.Message)"
    }
}

$steps = @(Get-StepTable -RunDir $runDir -NoBuild ($chosenNames -contains 'build') -Classes $selectedClasses -ShellFiles $shellFiles -ShellBuilt ($chosenNames -contains 'shell-build') -E2eSpecs $e2eSpecs | Where-Object { $chosenNames -contains $_.Name })
$exitCode = 0
$results = @()
$labels = @()
$finished = $false
# The run-report lines (::yawble ...), unless the caller reports the run itself.
$reportLines = Test-YawbleLinesOn
if ($reportLines) { Write-Host (Format-YawbleLine 'progress' "0/$($steps.Count) steps") }
try {
    foreach ($step in $steps) {
        $label = if ($StepName) { $StepName } else { $step.Name }
        $labels += $label
        if ($reportLines) { Write-Host (Format-YawbleLine 'step' $label) }
        Write-Host ''
        Write-Host "== $label =="
        $code = 0
        foreach ($package in @($step.Needs)) {
            $stale = Get-NodeModulesStale $package
            if (-not $stale) { continue }
            Write-Host "npm ci in $package ($stale)"
            Push-Location -LiteralPath $package
            # 'Continue' for each program a step runs: when the caller redirects this script's error stream (a log),
            # Windows PowerShell 5.1 makes each stderr line of the program an error record, which 'Stop' would throw
            # as "could not start". Only a program that cannot be run lands in catch; the exit code decides the rest.
            $ErrorActionPreference = 'Continue'
            try {
                & npm ci --no-audit --no-fund
                $code = $LASTEXITCODE
            } catch {
                Write-Host "npm ci could not start: $($_.Exception.Message)"
                $code = 1
            } finally {
                $ErrorActionPreference = 'Stop'
                Pop-Location
            }
            if ($code -ne 0) {
                Write-Host "npm ci in $package failed (exit code $code); the $label step fails with it."
                break
            }
        }
        foreach ($prep in @($step.Prepare | Where-Object { $_ })) {
            if ($code -ne 0) { break }
            Write-Host "Preparing the $label step: $($prep.Command -join ' ')"
            Push-Location -LiteralPath $prep.Dir
            $ErrorActionPreference = 'Continue'
            try {
                & $prep.Command[0] @($prep.Command | Select-Object -Skip 1)
                $code = $LASTEXITCODE
            } catch {
                Write-Host "The $label preparation could not start: $($_.Exception.Message)"
                $code = 1
            } finally {
                $ErrorActionPreference = 'Stop'
                Pop-Location
            }
            if ($code -ne 0) {
                $what = if ($prep.Label -eq 'shell') { 'shell' } else { 'core' }
                $none = if ($step.Name -eq 'e2e') { 'no spec ran' } else { 'no test ran' }
                Write-Host "The $what build failed (exit code $code); the $label step fails with it, $none."
            }
        }
        if ($code -eq 0) {
            $program = $step.Command[0]
            $arguments = @($step.Command | Select-Object -Skip 1)
            Push-Location -LiteralPath $step.Dir
            $ErrorActionPreference = 'Continue'
            try {
                & node $recorder suite $label --parse (Get-RecorderParse $step.Parse) -- $program @arguments
                $code = $LASTEXITCODE
            } catch {
                Write-Host "The $label step could not start: $($_.Exception.Message)"
                $code = 1
            } finally {
                $ErrorActionPreference = 'Stop'
                Pop-Location
            }
        }
        if ($null -eq $code) { $code = 1 }
        $results += "$label $code"
        if ($code -ne 0 -and $exitCode -eq 0) { $exitCode = $code }
        if ($reportLines) {
            # The failed tests the run folder names for this step (none when its results are read by exit code only).
            if ($code -ne 0 -and $runDir) {
                $failedNames = @()
                try {
                    $failedNames = @(& node $recorder failed --suite $label | Where-Object { "$_".Trim() } | Select-Object -First 200)
                } catch {
                    $failedNames = @()
                }
                foreach ($n in $failedNames) { Write-Host (Format-YawbleLine 'failure' "$n") }
            }
            Write-Host (Format-YawbleLine 'progress' "$($labels.Count)/$($steps.Count) steps")
        }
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

# The result before the closing lines, which stay the last ones: the counts of this call's steps, when recorded.
if ($reportLines) {
    $counts = $null
    try { $counts = Get-RunStepCounts -RunDir $runDir -Suites $labels } catch { $counts = $null }
    Write-Host (Format-YawbleResult -ExitCode $exitCode -Counts $counts)
}
Write-Host ''
if ($runDir) { Write-Host "Run folder: $runDir" }
Write-Host "Steps (exit codes): $($results -join ', ')"
exit $exitCode
