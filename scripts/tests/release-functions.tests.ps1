# Offline checks for scripts/release-functions.ps1. No network, no git, no remote: tags and git output are passed in.
# Invoke-ReleaseSuites runs scripts/test.ps1 with a fake step table ($env:YAWBLE_TEST_STEPS_FILE) of small `node`
# stand-ins in a temp folder, its run folders in a temp YAWBLE_TEST_RUNS; no real suite runs.
# Run: pwsh scripts/tests/release-functions.tests.ps1   (exits non-zero on any failure; scripts/test-all.sh runs it)
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path -Parent $PSScriptRoot) 'release-functions.ps1')

$failures = 0
$passed = 0
function Check([string]$Name, $Actual, $Expected) {
    if ("$Actual" -ceq "$Expected") {
        Write-Host "ok   $Name"
        $script:passed++
    } else {
        Write-Host "FAIL $Name`n     expected: $Expected`n     actual:   $Actual"
        $script:failures++
    }
}

$day = [datetime]'2026-11-12'

# Next version (one repository's tags, then the two-repository and UTC cases)
Check 'no tags at all starts at .1' (Get-NextReleaseVersion -Tags @() -Date $day) '2026.11.12.1'
Check 'null tag list starts at .1' (Get-NextReleaseVersion -Tags $null -Date $day) '2026.11.12.1'
Check 'first release of the day, then the second' (Get-NextReleaseVersion -Tags @('v2026.11.12.1') -Date $day) '2026.11.12.2'
Check 'counts past the highest, not the count' (Get-NextReleaseVersion -Tags @('v2026.11.12.1', 'v2026.11.12.3') -Date $day) '2026.11.12.4'
Check 'N is numeric, .10 beats .9' (Get-NextReleaseVersion -Tags @('v2026.11.12.9', 'v2026.11.12.10') -Date $day) '2026.11.12.11'
Check 'other days do not count' (Get-NextReleaseVersion -Tags @('v2026.11.11.5', 'v2026.11.13.1') -Date $day) '2026.11.12.1'
Check 'ls-remote ref names and peeled refs are read' (Get-NextReleaseVersion -Tags @('refs/tags/v2026.11.12.1', 'refs/tags/v2026.11.12.1^{}', 'refs/tags/v2026.11.12.2') -Date $day) '2026.11.12.3'
Check 'tags that are not releases are ignored' (Get-NextReleaseVersion -Tags @('v1.2.3', '2026.11.12.7', 'v2026.11.2.4', 'v2026.11.12.1-rc', 'v2026.11.12') -Date $day) '2026.11.12.1'
Check 'month and day are zero-padded' (Get-NextReleaseVersion -Tags @() -Date ([datetime]'2027-01-05')) '2027.01.05.1'
Check 'a tag listed twice counts once' (Get-NextReleaseVersion -Tags @('refs/tags/v2026.11.12.1', 'refs/tags/v2026.11.12.1') -Date $day) '2026.11.12.2'
$lateUtc = [datetime]::SpecifyKind([datetime]'2026-11-12T23:30:00', [DateTimeKind]::Utc)
Check 'a UTC date is used as it is' (Get-NextReleaseVersion -Tags @() -Date $lateUtc) '2026.11.12.1'
$local = $lateUtc.ToLocalTime()
Check 'a local time is turned into its UTC date' (Get-NextReleaseVersion -Tags @() -Date $local) '2026.11.12.1'

# The same day, twice: the first run's tag is on origin when the second run looks.
$tags = @()
$first = Get-NextReleaseVersion -Tags $tags -Date $day
$tags += "refs/tags/v$first"
$second = Get-NextReleaseVersion -Tags $tags -Date $day
Check 'run twice on one day: first' $first '2026.11.12.1'
Check 'run twice on one day: second' $second '2026.11.12.2'

# Tag names from ls-remote output
$lines = @("abc`trefs/tags/v2026.11.12.1", "def`trefs/tags/v2026.11.12.1^{}", "123`trefs/tags/other", '')
Check 'ls-remote lines give unique tag names' ((Get-TagNames $lines) -join ',') 'v2026.11.12.1,other'
Check 'no ls-remote lines give none' (@(Get-TagNames @()).Count) 0
Check 'a taken tag is seen' (Test-TagTaken -Names @('v2026.11.12.1') -Tag 'v2026.11.12.1') 'True'
Check 'a free tag is free' (Test-TagTaken -Names @('v2026.11.12.1') -Tag 'v2026.11.12.2') 'False'

# Build versions: the same cases scripts/build-version.mjs is tested with (shell/tests/unit/build-version.test.ts).
$cases = Get-Content -Raw (Join-Path $PSScriptRoot 'build-version-cases.json') | ConvertFrom-Json
foreach ($c in $cases) {
    Check "build version: $($c.name)" (Get-BuildVersion -Describe $c.describe -Sha $c.sha -Dirty ([bool]$c.dirty)) $c.version
}

# Failed test names from dotnet test output (the release reruns them alone, once)
$out = @(
    '  passed Yawble.Core.Tests.A.B.Ok (12ms)',
    'failed Yawble.Core.Tests.Scheduling.TeamsUnderOneLimitTests.TwoTeams_Oldest (5s 792ms)',
    "`e[31mfailed`e[0m Yawble.Core.Tests.Teams.TeamFlowTests.Flow(realBridgeProcess: True) (1s 2ms)",
    'failed Yawble.Core.Tests.Teams.TeamFlowTests.Flow(realBridgeProcess: False) (1s 2ms)',
    '  failed: 3',
    '  total: 1977'
)
Check 'failed names: plain, coloured, theory args dropped, unique' ((Get-FailedTestNames -Lines $out) -join ',') 'Yawble.Core.Tests.Scheduling.TeamsUnderOneLimitTests.TwoTeams_Oldest,Yawble.Core.Tests.Teams.TeamFlowTests.Flow'
Check 'failed names: two names stay two names when wrapped in @()' (@(Get-FailedTestNames -Lines @('failed A.B.C (1s)', 'failed D.E.F (2s)')).Count) '2'
Check 'failed names: none in a passing run' ((Get-FailedTestNames -Lines @('  failed: 0', '  total: 10')).Count) '0'

# --- Invoke-ReleaseSuites with a fake step table -------------------------------------------------------------------
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$saved = @{}
foreach ($name in 'YAWBLE_TEST_RUN_DIR', 'YAWBLE_TEST_RUN_SUITE', 'YAWBLE_TEST_RUN_BY', 'YAWBLE_TEST_RUNS', 'YAWBLE_TEST_STEPS_FILE', 'FAKE_MARK', 'YAWBLE_RUN_LINES_BY_CALLER') {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $null)
}
# A short name: Windows PowerShell 5.1 cannot open a path over 259 characters, and under a deep temp folder (an app's
# sandbox) a long name here puts a run folder's files past that.
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("yrs-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $tmp | Out-Null
# A stand-in step: node fake.js <code> <rerun code> [failed names...]. It appends the suite name test-run.mjs gives it
# to $env:FAKE_MARK, prints a `failed <name> (1s)` result line per name when it fails (indented, which the recorder
# does not read as a result line, for a name given as "indent:<name>"), and exits with the code (the
# rerun code when it runs as the step "core (rerun)").
$fake = Join-Path $tmp 'fake.js'
Set-Content -LiteralPath $fake -Encoding ASCII -Value @(
    "const fs = require('fs');",
    "const [code, rerunCode, ...names] = process.argv.slice(2);",
    "const suite = process.env.YAWBLE_TEST_RUN_SUITE;",
    "fs.appendFileSync(process.env.FAKE_MARK, suite + ';');",
    "const exit = Number(suite === 'core (rerun)' ? rerunCode : code);",
    "console.log('fake ' + suite);",
    "if (exit !== 0) for (const n of names) console.log(n.startsWith('indent:') ? '  failed ' + n.slice(7) + ' (1s)' : 'failed ' + n + ' (1s)');",
    "process.exit(exit);"
)
function Set-ReleaseTable([hashtable]$Codes, [string[]]$CoreFailed = @(), [int]$RerunCode = 0) {
    $steps = foreach ($n in 'build', 'release-functions', 'core', 'typecheck', 'shell') {
        $code = if ($Codes.ContainsKey($n)) { $Codes[$n] } else { 0 }
        $command = @('node', $fake, "$code", "$RerunCode")
        if ($n -eq 'core') { $command += $CoreFailed }
        @{ Name = $n; Dir = $tmp; Parse = $(if ($n -eq 'core') { 'mtp' } else { 'none' }); Command = $command }
    }
    $file = Join-Path $tmp 'steps.json'
    ConvertTo-Json -InputObject @($steps) -Depth 5 | Set-Content -LiteralPath $file -Encoding ASCII
    $env:YAWBLE_TEST_STEPS_FILE = $file
}
function Invoke-Suites([string]$Runs, [object]$SkipCore = $null, [hashtable]$Extra = @{}, [string]$PassedFile = $null) {
    if (-not $env:YAWBLE_TEST_STEPS_FILE) { throw 'No fake step table: refusing to run the real suites.' }
    $env:YAWBLE_TEST_RUNS = $Runs
    $env:FAKE_MARK = Join-Path $tmp ("mark-" + [guid]::NewGuid().ToString('N') + '.txt')
    $lines = New-Object System.Collections.Generic.List[string]
    $thrown = ''
    $savedPassed = $env:YAWBLE_PASSED_RUNS
    try {
        $more = @{}
        if ($null -ne $SkipCore) { $more.SkipCore = $SkipCore }
        # The coverage-map step never reaches the real due check or rebuild: stand-ins that say "not due" and refuse a rebuild.
        $more.MapDue = { [pscustomobject]@{ due = $false; reason = ''; text = 'built on 11111111, 1 day old, 1 commit behind' } }
        $more.MapRebuild = { throw 'a real map rebuild: refused in the tests' }
        foreach ($k in $Extra.Keys) { $more[$k] = $Extra[$k] }
        $env:YAWBLE_PASSED_RUNS = $PassedFile
        Invoke-ReleaseSuites -Root $root -Commit ('b' * 40) @more 3>&1 6>&1 | ForEach-Object { [void]$lines.Add("$_") }
    } catch {
        $thrown = $_.Exception.Message
    } finally {
        $env:YAWBLE_PASSED_RUNS = $savedPassed
    }
    $ran = if (Test-Path -LiteralPath $env:FAKE_MARK) { (Get-Content -Raw -LiteralPath $env:FAKE_MARK).TrimEnd(';') } else { '' }
    $folders = @(if (Test-Path -LiteralPath $Runs -PathType Container) { Get-ChildItem -LiteralPath $Runs -Directory | ForEach-Object { $_.FullName } })
    $run = $null
    $suites = @()
    if ($folders.Count -eq 1) {
        $run = Get-Content -Raw -LiteralPath (Join-Path $folders[0] 'run.json') | ConvertFrom-Json
        $suites = @(Get-Content -LiteralPath (Join-Path $folders[0] 'events.jsonl') | ConvertFrom-Json | Where-Object { $_.type -eq 'suite-end' } | ForEach-Object { "$($_.suite)=$($_.exitCode)" })
    }
    return @{ Out = $lines.ToArray(); Thrown = $thrown; Ran = $ran; Folders = $folders.Count; Run = $run; Suites = ($suites -join ',') }
}
$markers = '^(== Release functions ==|== Core suite ==|== Shell suite ==|Core suite skipped: .*|Rerunning alone, once: .*|Passed when rerun alone .*)$'

try {
    # Every suite passes: one run folder by the release, ended with 0, the markers in order.
    Set-ReleaseTable @{}
    $r = Invoke-Suites (Join-Path $tmp 'runs-pass')
    Check 'suites pass: nothing thrown' $r.Thrown ''
    Check 'suites pass: the steps in order' $r.Ran 'build;release-functions;core;typecheck;shell'
    Check 'suites pass: the markers in order' (@($r.Out | Where-Object { $_ -match $markers }) -join ' / ') '== Release functions == / == Core suite == / == Shell suite =='
    Check 'suites pass: each marker comes before its step' ([array]::IndexOf($r.Out, '== Core suite ==') -lt [array]::IndexOf($r.Out, 'fake core')) 'True'
    Check 'suites pass: one run folder' $r.Folders 1
    Check 'suites pass: run.json by release, its suites, ended with 0' "$($r.Run.by) | $($r.Run.suites -join ',') | $($r.Run.exitCode) | $($null -ne $r.Run.endedAt)" 'release | build,release-functions,core,typecheck,shell | 0 | True'
    Check 'suites pass: the run names the commit' $r.Run.commit ('b' * 40)
    Check 'suites pass: every step recorded in that run' $r.Suites 'build=0,release-functions=0,core=0,typecheck=0,shell=0'
    Check 'suites pass: the environment is put back' "[$env:YAWBLE_TEST_RUN_DIR][$env:YAWBLE_TEST_RUN_BY][$env:YAWBLE_RUN_LINES_BY_CALLER]" '[][][]'
    Check 'run-report lines: one step line per stage, in order' (@($r.Out | Where-Object { $_ -like '::yawble *' }) -join ' / ') '::yawble step build / ::yawble step release-functions / ::yawble step core / ::yawble step shell / ::yawble step coverage map'
    $stepBefore = { param($out, $step, $marker) $i = [array]::IndexOf($out, $marker); ($i -gt 0) -and ($out[$i - 1] -ceq "::yawble step $step") }
    Check 'run-report lines: each step line just before its unchanged marker' "$(& $stepBefore $r.Out 'release-functions' '== Release functions ==') $(& $stepBefore $r.Out 'core' '== Core suite ==') $(& $stepBefore $r.Out 'shell' '== Shell suite ==')" 'True True True'
    Check 'run-report lines: the test.ps1 calls print none of their own' (@($r.Out | Where-Object { $_ -like '::yawble progress*' -or $_ -like '::yawble result*' }).Count) 0
    Check 'run-report lines: each test.ps1 call still ends with its exit-code line' (@($r.Out | Where-Object { $_ -like 'Steps (exit codes): *' }) -join ' / ') 'Steps (exit codes): build 0 / Steps (exit codes): release-functions 0 / Steps (exit codes): core 0 / Steps (exit codes): typecheck 0 / Steps (exit codes): shell 0'
    Check 'run-report lines: each step heading unchanged' (@($r.Out | Where-Object { $_ -like '== * ==' -and $_ -cnotmatch '^== (Release functions|Core suite|Shell suite) ==$' }) -join ' / ') '== build == / == release-functions == / == core == / == typecheck == / == shell =='

    # Core fails with two tests (one a theory with two rows); they pass when rerun alone: warned, and the release goes on.
    Set-ReleaseTable @{ core = 1 } -CoreFailed @('Y.A.T(x: 1)', 'Y.A.T(x: 2)', 'Y.B.U') -RerunCode 0
    $r = Invoke-Suites (Join-Path $tmp 'runs-rerun')
    Check 'rerun passes: nothing thrown' $r.Thrown ''
    Check 'rerun passes: the rerun is its own step, then the shell' $r.Ran 'build;release-functions;core;core (rerun);typecheck;shell'
    Check 'rerun passes: the markers and the warning in order' (@($r.Out | Where-Object { $_ -match $markers }) -join ' / ') '== Release functions == / == Core suite == / Rerunning alone, once: Y.A.T, Y.B.U / Passed when rerun alone (timing under full load): Y.A.T, Y.B.U / == Shell suite =='
    Check 'rerun passes: one run folder, by release, ended with 0' "$($r.Folders) $($r.Run.by) $($r.Run.exitCode)" '1 release 0'
    Check 'rerun passes: the run records core and core (rerun)' $r.Suites 'build=0,release-functions=0,core=1,core (rerun)=0,typecheck=0,shell=0'
    Check 'rerun passes: a step line for the rerun, no failure lines' (@($r.Out | Where-Object { $_ -like '::yawble *' }) -join ' / ') '::yawble step build / ::yawble step release-functions / ::yawble step core / ::yawble step core (rerun) / ::yawble step shell / ::yawble step coverage map'

    # -SkipCore with the team's word: core does not run (not even a failing one), the marker says why, the rest runs.
    Set-ReleaseTable @{ core = 1 } -CoreFailed @('Y.A.T')
    $r = Invoke-Suites (Join-Path $tmp 'runs-skip') 'TesterWren: full suite passed on abc1234 (card 2700)'
    Check 'skip core: nothing thrown' $r.Thrown ''
    Check 'skip core: core never runs' $r.Ran 'build;release-functions;typecheck;shell'
    Check 'skip core: the markers say why' (@($r.Out | Where-Object { $_ -match $markers }) -join ' / ') '== Release functions == / == Core suite == / Core suite skipped: TesterWren: full suite passed on abc1234 (card 2700) / == Shell suite =='
    Check 'skip core: the run lists no core suite' "$($r.Run.suites -join ',') | $($r.Run.exitCode)" 'build,release-functions,typecheck,shell | 0'

    # The passed-runs file: a matching passed entry skips core and says which run; the rest runs core.
    function New-PassedFile([string]$Name, [string]$Json) {
        $p = Join-Path $tmp "passed-$Name.json"
        [IO.File]::WriteAllText($p, $Json, (New-Object Text.UTF8Encoding($false)))
        return $p
    }
    $coreMarkers = '^(Core suite skipped: .*|Core suite runs: .*)$'
    $hit = '{"program":"core","commit":"' + ('c' * 40) + '","run":57,"inputHash":"ab12","result":"passed"}'
    $reuseLine = 'core suite skipped: passed in run T57 on ' + ('c' * 40) + ', inputs identical'
    Set-ReleaseTable @{ core = 1 } -CoreFailed @('Y.A.T')
    $r = Invoke-Suites (Join-Path $tmp 'runs-reuse') $null @{ CoreProgram = 'core' } (New-PassedFile 'hit' "[$hit]")
    Check 'reuse: a passed entry skips core' "$($r.Thrown)|$($r.Ran)" '|build;release-functions;typecheck;shell'
    Check 'reuse: the reason names the commit and run' (@($r.Out | Where-Object { $_ -match $coreMarkers }) -join ' / ') $reuseLine

    foreach ($case in @(@('team', '"ENG-T31"', 'ENG-T31'), @('bare T', '"T31"', 'T31'), @('number', '31', 'T31'))) {
        Set-ReleaseTable @{ core = 1 } -CoreFailed @('Y.A.T')
        $caseHit = $hit.Replace('"run":57', '"run":' + $case[1])
        $r = Invoke-Suites (Join-Path $tmp ('runs-shown-' + $case[0].Replace(' ', ''))) $null @{ CoreProgram = 'core' } (New-PassedFile ('shown' + $case[0].Replace(' ', '')) "[$caseHit]")
        Check ('reuse: run ' + $case[0] + ' prints as given') (@($r.Out | Where-Object { $_ -match $coreMarkers }) -join ' / ') ('core suite skipped: passed in run ' + $case[2] + ' on ' + ('c' * 40) + ', inputs identical')
    }
    Set-ReleaseTable @{}
    $r = Invoke-Suites (Join-Path $tmp 'runs-other') $null @{ CoreProgram = 'core' } (New-PassedFile 'other' ('[' + $hit.Replace('"core"', '"shell"') + ']'))
    Check 'reuse: another program''s entry is ignored, core runs' $r.Ran 'build;release-functions;core;typecheck;shell'
    $r = Invoke-Suites (Join-Path $tmp 'runs-failed') $null @{ CoreProgram = 'core' } (New-PassedFile 'failed' ('[' + $hit.Replace('"passed"', '"failed"') + ']'))
    Check 'reuse: a failed entry is ignored, core runs' $r.Ran 'build;release-functions;core;typecheck;shell'
    Check 'reuse: no match says why' (@($r.Out | Where-Object { $_ -match $coreMarkers }) -join ' / ') 'core suite runs: no passed run on identical inputs (last: none, no run recorded)'
    $r = Invoke-Suites (Join-Path $tmp 'runs-bad') $null @{ CoreProgram = 'core' } (New-PassedFile 'bad' '{not json')
    Check 'reuse: a malformed file runs core' $r.Ran 'build;release-functions;core;typecheck;shell'
    Check 'reuse: a malformed file says why' ((@($r.Out | Where-Object { $_ -match $coreMarkers }) -join ' / ') -like 'core suite runs: the passed-runs file * is not valid JSON.') 'True'
    $r = Invoke-Suites (Join-Path $tmp 'runs-notarray') $null @{ CoreProgram = 'core' } (New-PassedFile 'notarray' '[1, 2]')
    Check 'reuse: entries that are not objects run core' $r.Ran 'build;release-functions;core;typecheck;shell'
    $r = Invoke-Suites (Join-Path $tmp 'runs-missing') $null @{ CoreProgram = 'core' } (Join-Path $tmp 'no-such-file.json')
    Check 'reuse: a missing file runs core' $r.Ran 'build;release-functions;core;typecheck;shell'
    $r = Invoke-Suites (Join-Path $tmp 'runs-novar') $null @{ CoreProgram = 'core' }
    Check 'reuse: no variable runs core, one line says why' "$($r.Ran) | $((@($r.Out | Where-Object { $_ -match $coreMarkers }) -join ' / '))" 'build;release-functions;core;typecheck;shell | core suite runs: no passed-runs file given (-PassedRunsFile or YAWBLE_PASSED_RUNS).'
    $r = Invoke-Suites (Join-Path $tmp 'runs-noprog') $null @{} (New-PassedFile 'hit2' "[$hit]")
    Check 'reuse: no -CoreProgram means no lookup' "$($r.Ran) | $(@($r.Out | Where-Object { $_ -match $coreMarkers }).Count)" 'build;release-functions;core;typecheck;shell | 0'

    # -PassedRunsFile: a match skips core, a "none" entry says the last run, it wins over the variable.
    $runsLine = { param($r) (@($r.Out | Where-Object { $_ -match $coreMarkers }) -join ' / ') }
    Set-ReleaseTable @{ core = 1 } -CoreFailed @('Y.A.T')
    $r = Invoke-Suites (Join-Path $tmp 'runs-pf-hit') $null @{ CoreProgram = 'core'; PassedRunsFile = (New-PassedFile 'pfhit' "[$hit]") }
    Check '-PassedRunsFile match: core skipped, T and commit in the line' "$($r.Thrown)|$($r.Ran)|$(& $runsLine $r)" ('|build;release-functions;typecheck;shell|' + $reuseLine)
    Set-ReleaseTable @{}
    $noneHash = '"inputHash":"ab12","result":"none","why":"last run failed"'
    $noneLast = '{"program":"core","commit":"' + ('d' * 40) + '",' + $noneHash + ',"last":{"run":"T9","commit":"' + ('e' * 40) + '","inputHash":"zz","result":"failed"}}'
    $r = Invoke-Suites (Join-Path $tmp 'runs-pf-none') $null @{ CoreProgram = 'core'; PassedRunsFile = (New-PassedFile 'pfnone' "[$noneLast]") }
    Check '-PassedRunsFile none with last: core runs, line has last T, commit, why' "$($r.Ran) | $(& $runsLine $r)" ('build;release-functions;core;typecheck;shell | core suite runs: no passed run on identical inputs (last: T9 on ' + ('e' * 40) + ', last run failed)')
    $noneNull = '{"program":"core","commit":"' + ('d' * 40) + '","inputHash":"ab12","result":"none","why":"no run recorded","last":null}'
    $r = Invoke-Suites (Join-Path $tmp 'runs-pf-nonenull') $null @{ CoreProgram = 'core'; PassedRunsFile = (New-PassedFile 'pfnonenull' "[$noneNull]") }
    Check '-PassedRunsFile none with last null: last: none' (& $runsLine $r) 'core suite runs: no passed run on identical inputs (last: none, no run recorded)'
    $noneNoLast = '{"program":"core","commit":"' + ('d' * 40) + '","inputHash":"ab12","result":"none","why":"inputs differ"}'
    $r = Invoke-Suites (Join-Path $tmp 'runs-pf-nonenolast') $null @{ CoreProgram = 'core'; PassedRunsFile = (New-PassedFile 'pfnonenolast' "[$noneNoLast]") }
    Check '-PassedRunsFile none without last: no crash, plain line' "$($r.Thrown)|$(& $runsLine $r)" '|core suite runs: no passed run on identical inputs (last: none, no run recorded)'
    $r = Invoke-Suites (Join-Path $tmp 'runs-pf-unknown') $null @{ CoreProgram = 'core'; PassedRunsFile = (New-PassedFile 'pfunknown' ('[' + $hit.Replace('"passed"', '"weird"') + ']')) }
    Check '-PassedRunsFile unknown result: no crash, core runs, plain line' "$($r.Thrown)|$($r.Ran)|$(& $runsLine $r)" '|build;release-functions;core;typecheck;shell|core suite runs: no passed run on identical inputs (last: none, no run recorded)'
    $r = Invoke-Suites (Join-Path $tmp 'runs-pf-other') $null @{ CoreProgram = 'core'; PassedRunsFile = (New-PassedFile 'pfother' ('[' + $noneLast.Replace('"core"', '"shell"') + ',' + $hit.Replace('"core"', '"shell"') + ']')) }
    Check '-PassedRunsFile entries of another program: ignored' "$($r.Ran) | $(& $runsLine $r)" 'build;release-functions;core;typecheck;shell | core suite runs: no passed run on identical inputs (last: none, no run recorded)'
    $r = Invoke-Suites (Join-Path $tmp 'runs-pf-bad') $null @{ CoreProgram = 'core'; PassedRunsFile = (New-PassedFile 'pfbad' '{not json') }
    Check '-PassedRunsFile malformed: core runs, one line' "$($r.Ran) | $((& $runsLine $r) -like 'core suite runs: the passed-runs file * is not valid JSON.')" 'build;release-functions;core;typecheck;shell | True'
    $r = Invoke-Suites (Join-Path $tmp 'runs-pf-missing') $null @{ CoreProgram = 'core'; PassedRunsFile = (Join-Path $tmp 'nope.json') }
    Check '-PassedRunsFile missing: core runs, one line' "$($r.Ran) | $((& $runsLine $r) -like 'core suite runs: the passed-runs file * does not exist.')" 'build;release-functions;core;typecheck;shell | True'
    $r = Invoke-Suites (Join-Path $tmp 'runs-pf-noprog') $null @{ PassedRunsFile = (New-PassedFile 'pfnoprog' "[$hit]") }
    Check '-PassedRunsFile without -CoreProgram: no lookup, one line says so' "$($r.Ran) | $(& $runsLine $r)" 'build;release-functions;core;typecheck;shell | core suite runs: -PassedRunsFile needs -CoreProgram; there is no lookup without it.'
    # The file wins over the variable: variable holds a pass, the file none (core runs); and the other way round.
    $r = Invoke-Suites (Join-Path $tmp 'runs-pf-wins1') $null @{ CoreProgram = 'core'; PassedRunsFile = (New-PassedFile 'pfw1' "[$noneNull]") } (New-PassedFile 'varw1' "[$hit]")
    Check '-PassedRunsFile wins over the variable (file none, variable pass): core runs' $r.Ran 'build;release-functions;core;typecheck;shell'
    Set-ReleaseTable @{ core = 1 } -CoreFailed @('Y.A.T')
    $r = Invoke-Suites (Join-Path $tmp 'runs-pf-wins2') $null @{ CoreProgram = 'core'; PassedRunsFile = (New-PassedFile 'pfw2' "[$hit]") } (New-PassedFile 'varw2' "[$noneNull]")
    Check '-PassedRunsFile wins over the variable (file pass, variable none): core skipped' "$($r.Thrown)|$($r.Ran)" '|build;release-functions;typecheck;shell'
    $r = Invoke-Suites (Join-Path $tmp 'runs-pf-runcore') $null @{ CoreProgram = 'core'; RunCore = $true; PassedRunsFile = (New-PassedFile 'pfrc' "[$hit]") }
    Check '-RunCore wins over a -PassedRunsFile match' "$($r.Thrown)|$($r.Ran)" '|build;release-functions;core;core (rerun);typecheck;shell'
    $r = Invoke-Suites (Join-Path $tmp 'runs-pf-skipwins') 'the team ran it' @{ CoreProgram = 'core'; RunCore = $true; PassedRunsFile = (New-PassedFile 'pfsw' "[$hit]") }
    Check '-SkipCore wins over -RunCore and a -PassedRunsFile match' "$($r.Ran) | $(& $runsLine $r)" 'build;release-functions;typecheck;shell | Core suite skipped: the team ran it'

    Set-ReleaseTable @{ core = 1 } -CoreFailed @('Y.A.T')
    $r = Invoke-Suites (Join-Path $tmp 'runs-skipwins') 'the team ran it' @{ CoreProgram = 'core'; RunCore = $true } (New-PassedFile 'hit3' "[$hit]")
    Check '-SkipCore wins over -RunCore and a match' "$($r.Ran) | $(@($r.Out | Where-Object { $_ -match $coreMarkers }) -join ' / ')" 'build;release-functions;typecheck;shell | Core suite skipped: the team ran it'
    Set-ReleaseTable @{}
    $r = Invoke-Suites (Join-Path $tmp 'runs-runcore') $null @{ CoreProgram = 'core'; RunCore = $true } (New-PassedFile 'hit4' "[$hit]")
    Check '-RunCore wins over a match' "$($r.Ran) | $(@($r.Out | Where-Object { $_ -match $coreMarkers }).Count)" 'build;release-functions;core;typecheck;shell | 0'

    # -SkipCore with no reason: refused before anything runs.
    Set-ReleaseTable @{}
    $r = Invoke-Suites (Join-Path $tmp 'runs-skip-blank') '  '
    Check 'skip core without a reason: refused' $r.Thrown '-SkipCore needs the reason: who ran the full core suite, on which commit.'
    Check 'skip core without a reason: nothing ran' $r.Ran ''

    # More than three failures: refused, no rerun, nothing after core.
    Set-ReleaseTable @{ core = 1 } -CoreFailed @('Y.A.A', 'Y.A.B', 'Y.A.C', 'Y.A.D')
    $r = Invoke-Suites (Join-Path $tmp 'runs-many')
    Check 'four failures: refused, not retried' $r.Thrown 'The core suite failed (exit code 1) with 4 failing test(s) named; not retrying.'
    Check 'four failures: no rerun, no shell' $r.Ran 'build;release-functions;core'
    Check 'four failures: the run ended with the failure' "$($r.Folders) $($r.Run.exitCode)" '1 1'
    Check 'four failures: a failure line each' (@($r.Out | Where-Object { $_ -like '::yawble failure *' }) -join ' / ') '::yawble failure Y.A.A / ::yawble failure Y.A.B / ::yawble failure Y.A.C / ::yawble failure Y.A.D'
    Check 'four failures: the environment is put back' "[$env:YAWBLE_RUN_LINES_BY_CALLER]" '[]'

    # A failed core run that names no test: refused.
    Set-ReleaseTable @{ core = 4 }
    $r = Invoke-Suites (Join-Path $tmp 'runs-none')
    Check 'no names: refused, not retried' $r.Thrown 'The core suite failed (exit code 4) with 0 failing test(s) named; not retrying.'

    # The rerun fails too: refused.
    Set-ReleaseTable @{ core = 1 } -CoreFailed @('Y.A.T') -RerunCode 2
    $r = Invoke-Suites (Join-Path $tmp 'runs-rerun-fails')
    Check 'rerun fails: refused' $r.Thrown 'The core tests rerun alone failed (exit code 2).'
    Check 'rerun fails: nothing after the rerun' $r.Ran 'build;release-functions;core;core (rerun)'
    Check 'rerun fails: the run ended with the failure' "$($r.Folders) $($r.Run.exitCode)" '1 2'
    Check 'rerun fails: the rerun test as a failure line' (@($r.Out | Where-Object { $_ -like '::yawble failure *' }) -join ' / ') '::yawble failure Y.A.T'

    # Any other step failing stops the release there.
    Set-ReleaseTable @{ shell = 7 }
    $r = Invoke-Suites (Join-Path $tmp 'runs-shell')
    Check 'shell fails: refused' $r.Thrown 'The shell unit tests failed (exit code 7).'
    Check 'shell fails: the run ended with the failure' "$($r.Folders) $($r.Run.exitCode)" '1 7'
    Set-ReleaseTable @{ typecheck = 3 }
    $r = Invoke-Suites (Join-Path $tmp 'runs-typecheck')
    Check 'typecheck fails: refused before the unit tests' "$($r.Thrown) | $($r.Ran)" 'The shell typecheck failed (exit code 3). | build;release-functions;core;typecheck'
    Set-ReleaseTable @{ 'release-functions' = 1 }
    $r = Invoke-Suites (Join-Path $tmp 'runs-functions')
    Check 'release functions fail: refused before core' "$($r.Thrown) | $($r.Ran)" 'The release-function tests failed (exit code 1). | build;release-functions'
    Set-ReleaseTable @{ build = 1 }
    $r = Invoke-Suites (Join-Path $tmp 'runs-build')
    Check 'build fails: refused first' "$($r.Thrown) | $($r.Ran)" 'The build failed (exit code 1). | build'

    # Recorded, but the recorder saw no failed test (here: indented result lines it does not read): the names come from
    # the core output, and the rerun still happens.
    Set-ReleaseTable @{ core = 1 } -CoreFailed @('indent:Y.D.W', 'indent:Y.D.X') -RerunCode 0
    $r = Invoke-Suites (Join-Path $tmp 'runs-unparsed')
    Check 'recorder names none: nothing thrown' $r.Thrown ''
    Check 'recorder names none: the names come from the output' (@($r.Out | Where-Object { $_ -like 'Rerunning alone*' }) -join '') 'Rerunning alone, once: Y.D.W, Y.D.X'
    Check 'recorder names none: the rerun is recorded in the run' "$($r.Folders) $($r.Run.exitCode) | $($r.Suites)" '1 0 | build=0,release-functions=0,core=1,core (rerun)=0,typecheck=0,shell=0'

    # The coverage-map step after the suites: stand-ins for the due check and the rebuild (no real coverage run).
    $mapLines = { param($r) (@($r.Out | Where-Object { $_ -like 'Coverage map: *' -or $_ -like '== Coverage map*' }) -join ' / ') }
    $script:rebuilds = 0
    $script:rebuildCode = 0
    $rebuild = { $script:rebuilds++; return $script:rebuildCode }
    $dueNow = { [pscustomobject]@{ due = $true; reason = '14 days or more'; text = 'built on 22222222, 15 days old, 40 commits behind' } }
    $notDue = { [pscustomobject]@{ due = $false; reason = ''; text = 'built on 22222222, 3 days old, 7 commits behind' } }
    $script:dueChecks = 0
    $countedDue = { $script:dueChecks++; & $dueNow }
    Set-ReleaseTable @{}

    $script:rebuilds = 0
    $r = Invoke-Suites (Join-Path $tmp 'runs-map-due') $null @{ MapDue = $dueNow; MapRebuild = $rebuild }
    Check 'map due: rebuilt once, nothing thrown' "$($r.Thrown)|$($script:rebuilds)" '|1'
    Check 'map due: the header and the refreshed line (time, reminder to commit)' (& $mapLines $r) ('== Coverage map (due: built on 22222222, 15 days old, 40 commits behind) == / ' + 'Coverage map: refreshed in 0.0 min (core/tests/coverage-map.json written, not committed): commit it on main right after the release.')
    $mapAt = @($r.Out | ForEach-Object { $_ }).IndexOf(($r.Out | Where-Object { $_ -like '== Coverage map*' } | Select-Object -First 1))
    Check 'map due: the step comes after the shell suite, and the run folder is already ended' "$($mapAt -gt [array]::IndexOf($r.Out, '== Shell suite ==')) $($r.Run.exitCode) $($null -ne $r.Run.endedAt)" 'True 0 True'
    Check 'map due: the suites ran as before' $r.Ran 'build;release-functions;core;typecheck;shell'

    $script:rebuilds = 0
    $r = Invoke-Suites (Join-Path $tmp 'runs-map-notdue') $null @{ MapDue = $notDue; MapRebuild = $rebuild }
    Check 'map not due: no rebuild' "$($r.Thrown)|$($script:rebuilds)" '|0'
    Check 'map not due: one line with the age and the commits' (& $mapLines $r) 'Coverage map: not due (built on 22222222, 3 days old, 7 commits behind; due at 14 days or 100 commits).'

    $script:rebuilds = 0; $script:dueChecks = 0
    $r = Invoke-Suites (Join-Path $tmp 'runs-map-reuse') $null @{ CoreProgram = 'core'; MapDue = $countedDue; MapRebuild = $rebuild } (New-PassedFile 'maphit' "[$hit]")
    Check 'map skipped by reuse: core skipped, no check, no rebuild' "$($r.Ran) | $($script:dueChecks) | $($script:rebuilds)" 'build;release-functions;typecheck;shell | 0 | 0'
    Check 'map skipped by reuse: one line says why' (& $mapLines $r) 'Coverage map: skipped because the core suite was skipped; the map stays as it is.'
    $script:rebuilds = 0
    $r = Invoke-Suites (Join-Path $tmp 'runs-map-skipcore') 'TesterWren: full suite passed on abc1234' @{ MapDue = $dueNow; MapRebuild = $rebuild }
    Check 'map skipped by -SkipCore: due, but no rebuild' "$($script:rebuilds) | $(& $mapLines $r)" '0 | Coverage map: skipped because the core suite was skipped; the map stays as it is.'

    $script:rebuilds = 0; $script:dueChecks = 0
    $r = Invoke-Suites (Join-Path $tmp 'runs-map-force') $null @{ RefreshMap = $true; MapDue = $countedDue; MapRebuild = $rebuild }
    Check 'map -RefreshMap: rebuilt without asking if it is due' "$($script:rebuilds) | $($script:dueChecks)" '1 | 0'
    Check 'map -RefreshMap: the header says forced' ((& $mapLines $r) -like '== Coverage map (forced by -RefreshMap) == / Coverage map: refreshed in *') 'True'
    $script:rebuilds = 0
    $r = Invoke-Suites (Join-Path $tmp 'runs-map-force-reuse') $null @{ CoreProgram = 'core'; RefreshMap = $true; MapDue = $notDue; MapRebuild = $rebuild } (New-PassedFile 'maphit2' "[$hit]")
    Check 'map -RefreshMap: also rebuilds when core was skipped by reuse' "$($r.Ran) | $($script:rebuilds)" 'build;release-functions;typecheck;shell | 1'

    $script:rebuilds = 0; $script:dueChecks = 0
    $r = Invoke-Suites (Join-Path $tmp 'runs-map-no') $null @{ NoMapRefresh = $true; MapDue = $countedDue; MapRebuild = $rebuild }
    Check 'map -NoMapRefresh: due, but nothing runs' "$($script:rebuilds) | $($script:dueChecks)" '0 | 0'
    Check 'map -NoMapRefresh: one line says so' (& $mapLines $r) 'Coverage map: skipped by -NoMapRefresh; the map stays as it is.'
    $script:rebuilds = 0
    $r = Invoke-Suites (Join-Path $tmp 'runs-map-no-force') $null @{ NoMapRefresh = $true; RefreshMap = $true; MapDue = $dueNow; MapRebuild = $rebuild }
    Check 'map -NoMapRefresh wins over -RefreshMap' "$($script:rebuilds) | $(& $mapLines $r)" '0 | Coverage map: skipped by -NoMapRefresh; the map stays as it is.'

    $script:rebuilds = 0; $script:rebuildCode = 5
    $r = Invoke-Suites (Join-Path $tmp 'runs-map-fail') $null @{ MapDue = $dueNow; MapRebuild = $rebuild }
    $script:rebuildCode = 0
    Check 'map rebuild fails: a warning, the release goes on' "$($r.Thrown)|$($script:rebuilds)|$(@($r.Out | Where-Object { $_ -like '*the rebuild failed (exit code 5)*' }).Count)" '|1|1'

    $script:rebuilds = 0
    Set-ReleaseTable @{ shell = 7 }
    $r = Invoke-Suites (Join-Path $tmp 'runs-map-suitefail') $null @{ MapDue = $dueNow; MapRebuild = $rebuild }
    Check 'a failed suite: no map step' "$($r.Thrown)|$($script:rebuilds)" 'The shell unit tests failed (exit code 7).|0'
    Set-ReleaseTable @{}

    # No run folder (the recorder cannot start one: its root is a file): the suites still run, and the failed names
    # come from the core output.
    $blocker = Join-Path $tmp 'runs-blocked'
    Set-Content -LiteralPath $blocker -Value 'not a folder'
    Set-ReleaseTable @{ core = 1 } -CoreFailed @('Y.C.V(n: 1)') -RerunCode 0
    $r = Invoke-Suites $blocker
    Check 'unrecorded: nothing thrown' $r.Thrown ''
    Check 'unrecorded: the names come from the output' (@($r.Out | Where-Object { $_ -like 'Rerunning alone*' }) -join '') 'Rerunning alone, once: Y.C.V'
    Check 'unrecorded: every step ran' $r.Ran 'build;release-functions;core;core (rerun);typecheck;shell'
} finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
Write-Host "$passed passed, $failures failed"
if ($failures -gt 0) { exit 1 }
exit 0
