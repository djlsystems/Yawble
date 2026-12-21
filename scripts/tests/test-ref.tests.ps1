# Offline checks for scripts/test-ref.ps1 (the desktop suites at any commit, in a temporary worktree).
# Nothing real runs: each case builds a throwaway git repository under the temp folder whose scripts/test.ps1 is a
# fake (it prints its arguments and environment and exits with $env:FAKE_EXIT), and `npm ci` is replaced by a small
# node stand-in through YAWBLE_TEST_REF_NPM_CI (for this test file only). Run folders go to a temp YAWBLE_TEST_RUNS.
# Run: pwsh scripts/tests/test-ref.tests.ps1   (exits non-zero on any failure; scripts/test-all.sh runs it)
$ErrorActionPreference = 'Stop'
$scripts = Split-Path -Parent $PSScriptRoot
$testRefSource = Join-Path $scripts 'test-ref.ps1'
$recorderSource = Join-Path $scripts 'test-run'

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

# The same PowerShell edition as this one.
$posh = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell' }
$poshExe = Join-Path $PSHOME "$posh.exe"
if (-not (Test-Path -LiteralPath $poshExe)) { $poshExe = (Get-Command $posh -ErrorAction Stop).Source }

$names = 'YAWBLE_HOST_TASK', 'YAWBLE_TEAM', 'YAWBLE_TEST_RUN_BY', 'YAWBLE_TEST_RUN_DIR', 'YAWBLE_TEST_RUNS',
    'YAWBLE_TEST_REF_NPM_CI', 'FAKE_EXIT', 'FAKE_CI_EXIT', 'FAKE_CI_MARK', 'FAKE_LOCK_MARK', 'FAKE_E2E_JSON', 'YAWBLE_RUN_LINES_BY_CALLER'
$saved = @{}
foreach ($name in $names) {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $null)
}
# A short name: git finds a worktree's git folder (<repo>\.git\worktrees\ytr-<8 hex>) before it reads core.longpaths,
# so under a deep temp folder (an app's sandbox) a long name here puts it past 260 characters and test-ref.ps1 fails.
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("ytt-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $tmp | Out-Null

$fakeTestPs1 = @'
param([string[]]$Only, [string]$Filter, [string]$StepName)
if ($env:FAKE_LOCK_MARK) {
    # Names the worktree to the test's file locker, then waits until it holds a file there.
    $treeRoot = Split-Path -Parent $PSScriptRoot
    Set-Content -LiteralPath "$($env:FAKE_LOCK_MARK).tmp" -Value $treeRoot -Encoding ASCII
    Move-Item -LiteralPath "$($env:FAKE_LOCK_MARK).tmp" -Destination $env:FAKE_LOCK_MARK
    $deadline = (Get-Date).AddSeconds(30)
    while (-not (Test-Path -LiteralPath "$($env:FAKE_LOCK_MARK).locked") -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 50 }
}
if ($env:FAKE_E2E_JSON) {
    # Stands in for the e2e step's Playwright JSON report, in the worktree.
    $report = Join-Path (Split-Path -Parent $PSScriptRoot) 'shell\test-results'
    New-Item -ItemType Directory -Force -Path $report | Out-Null
    Set-Content -LiteralPath (Join-Path $report 'e2e-results.json') -Value $env:FAKE_E2E_JSON -Encoding ASCII
}
Write-Host "FAKE only=[$($Only -join ',')] filter=[$Filter]"
Write-Host "FAKE tree=$PSScriptRoot"
Write-Host "FAKE by=[$env:YAWBLE_TEST_RUN_BY] dir=[$env:YAWBLE_TEST_RUN_DIR]"
Write-Host "FAKE summary line"
exit ([int]$env:FAKE_EXIT)
'@

function Invoke-Git([string]$Repo, [string[]]$GitArgs) {
    $ErrorActionPreference = 'Continue'
    $out = & git -c core.longpaths=true -C $Repo @GitArgs 2>&1
    if ($LASTEXITCODE -ne 0) { throw "git $($GitArgs -join ' ') failed: $out" }
    return $out
}

# A throwaway repository: commit 1 has no test.ps1; commit 2 adds the fake test.ps1, a shell folder, test-ref.ps1
# itself and, with -Recorder, the real recorder. Returns the folder and both commits.
function New-FakeRepo([string]$Name, [bool]$Recorder) {
    $repo = Join-Path $tmp $Name
    New-Item -ItemType Directory -Path (Join-Path $repo 'scripts') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $repo 'shell') -Force | Out-Null
    Invoke-Git $repo @('init', '--quiet') | Out-Null
    Invoke-Git $repo @('config', 'user.name', 'test') | Out-Null
    Invoke-Git $repo @('config', 'user.email', 'test@example.invalid') | Out-Null
    Invoke-Git $repo @('config', 'commit.gpgsign', 'false') | Out-Null
    Set-Content -LiteralPath (Join-Path $repo 'readme.txt') -Value 'old' -Encoding ASCII
    Invoke-Git $repo @('add', '-A') | Out-Null
    Invoke-Git $repo @('commit', '--quiet', '-m', 'old') | Out-Null
    $old = (Invoke-Git $repo @('rev-parse', 'HEAD') | Select-Object -First 1).Trim()
    Set-Content -LiteralPath (Join-Path $repo 'scripts/test.ps1') -Value $fakeTestPs1 -Encoding ASCII
    Set-Content -LiteralPath (Join-Path $repo 'shell/keep.txt') -Value 'x' -Encoding ASCII
    Copy-Item -LiteralPath $testRefSource -Destination (Join-Path $repo 'scripts/test-ref.ps1')
    if ($Recorder) { Copy-Item -LiteralPath $recorderSource -Destination (Join-Path $repo 'scripts/test-run') -Recurse }
    Invoke-Git $repo @('add', '-A') | Out-Null
    Invoke-Git $repo @('commit', '--quiet', '-m', 'new') | Out-Null
    $new = (Invoke-Git $repo @('rev-parse', 'HEAD') | Select-Object -First 1).Trim()
    return @{ Path = $repo; Old = $old; New = $new }
}

function Invoke-TestRef($Repo, [string[]]$Arguments) {
    $ErrorActionPreference = 'Continue'
    $out = @(& $poshExe -NoProfile -File (Join-Path $Repo.Path 'scripts/test-ref.ps1') @Arguments 2>&1 | ForEach-Object { "$_" })
    $code = $LASTEXITCODE
    $tree = ''
    foreach ($line in $out) { if ($line -match '^Testing .* in (.+)$') { $tree = $Matches[1] } }
    $worktrees = @(Invoke-Git $Repo.Path @('worktree', 'list')).Count
    return @{ Out = ($out -join "`n"); Lines = $out; Code = $code; Tree = $tree; Worktrees = $worktrees }
}

try {
    $ciStandIn = Join-Path $tmp 'npm-ci-standin.mjs'
    Set-Content -LiteralPath $ciStandIn -Encoding ASCII -Value @'
import { appendFileSync } from 'node:fs';
appendFileSync(process.env.FAKE_CI_MARK, 'ci,');
console.log('fake npm ci in ' + process.cwd());
process.exit(Number(process.env.FAKE_CI_EXIT || 0));
'@
    $env:YAWBLE_TEST_REF_NPM_CI = $ciStandIn
    $mark = Join-Path $tmp 'ci-mark.txt'
    $env:FAKE_CI_MARK = $mark
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs'

    # --- the commit's own test.ps1, in a temporary worktree that is removed ---------------------------------------
    $plain = New-FakeRepo 'plain' $false
    $r = Invoke-TestRef $plain @('-Ref', $plain.New)
    Check 'runs the commit''s own test.ps1' ($r.Out -match 'FAKE summary line') 'True'
    Check 'the worktree is under the temp folder as ytr-<8 hex>' ($r.Tree -match '\\ytr-[0-9a-f]{8}$' -and $r.Tree.StartsWith([IO.Path]::GetTempPath().TrimEnd('\'))) 'True'
    Check 'the worktree is removed afterwards' ($r.Tree -ne '' -and (Test-Path -LiteralPath $r.Tree)) 'False'
    Check 'no worktree is left registered' $r.Worktrees 1
    Check 'exit code 0 passes through' $r.Code 0
    Check 'the last line is the test summary' $r.Lines[-1] 'FAKE summary line'
    Check 'no -Only: test.ps1 gets none' ($r.Out -match 'FAKE only=\[\] filter=\[\]') 'True'

    # --- -Only and -Filter pass through ---------------------------------------------------------------------------
    $r = Invoke-TestRef $plain @('-Ref', $plain.New, '-Only', 'build,core', '-Filter', 'A.B.C|D.E.F')
    Check 'passes -Only and -Filter through' ($r.Out -match [regex]::Escape('FAKE only=[build,core] filter=[A.B.C|D.E.F]')) 'True'

    # --- YAWBLE_TEST_RUN_BY from the host task ----------------------------------------------------------------------
    $r = Invoke-TestRef $plain @('-Ref', $plain.New)
    Check 'not a host task: by is left alone' ($r.Out -match 'FAKE by=\[\]') 'True'
    $env:YAWBLE_HOST_TASK = 'desktop-test-ref'
    $r = Invoke-TestRef $plain @('-Ref', $plain.New)
    Check 'host task without a team: host-task:<task>' ($r.Out -match [regex]::Escape('FAKE by=[host-task:desktop-test-ref]')) 'True'
    $env:YAWBLE_TEAM = 'Some Team'
    $r = Invoke-TestRef $plain @('-Ref', $plain.New)
    Check 'host task with a team: host-task:<task> (<team>)' ($r.Out -match [regex]::Escape('FAKE by=[host-task:desktop-test-ref (Some Team)]')) 'True'
    $env:YAWBLE_HOST_TASK = $null
    $env:YAWBLE_TEAM = $null

    # --- an older commit without test.ps1 ---------------------------------------------------------------------------
    $r = Invoke-TestRef $plain @('-Ref', $plain.Old)
    Check 'older commit without test.ps1: exit 2' $r.Code 2
    Check 'older commit without test.ps1: one line' $r.Lines.Count 1
    Check 'older commit without test.ps1: says so' ($r.Out -match 'no scripts.test\.ps1') 'True'
    Check 'older commit without test.ps1: worktree removed' $r.Worktrees 1

    # --- the child fails --------------------------------------------------------------------------------------------
    $env:FAKE_EXIT = '3'
    $r = Invoke-TestRef $plain @('-Ref', $plain.New)
    Check 'exit code is the child''s' $r.Code 3
    Check 'the worktree is removed when the child fails' "$(Test-Path -LiteralPath $r.Tree) $($r.Worktrees)" 'False 1'
    $env:FAKE_EXIT = $null

    # --- a deep temp folder (an app's sandbox): the worktree's files go past 260 characters -------------------------
    # TEMP is 200 characters (git itself refuses a worktree much deeper) and the commit holds a 60-character file name,
    # so its path in the worktree is about 286. The file is added to the index only, never written in this checkout.
    $deep = New-FakeRepo 'lp' $false
    $blob = (Invoke-Git $deep.Path @('rev-parse', 'HEAD:readme.txt') | Select-Object -First 1).Trim()
    Invoke-Git $deep.Path @('update-index', '--add', '--cacheinfo', "100644,$blob,scripts/$('f' * 60).txt") | Out-Null
    Invoke-Git $deep.Path @('commit', '--quiet', '-m', 'long name') | Out-Null
    $deepHead = (Invoke-Git $deep.Path @('rev-parse', 'HEAD') | Select-Object -First 1).Trim()
    $deepTemp = Join-Path $tmp ('d' * [Math]::Max(1, 200 - $tmp.Length - 1))
    New-Item -ItemType Directory -Path $deepTemp -Force | Out-Null
    $savedTemp = $env:TEMP
    $env:TEMP = $deepTemp
    try { $r = Invoke-TestRef $deep @('-Ref', $deepHead, '-Only', 'core') } finally { $env:TEMP = $savedTemp }
    Check 'deep temp folder: test.ps1 runs in the worktree' "$($r.Code) $($r.Out -match 'FAKE summary line')" '0 True'
    Check 'deep temp folder: the worktree was under that temp folder' ($r.Tree -ne '' -and $r.Tree.StartsWith($deepTemp)) 'True'
    Check 'deep temp folder: no worktree is left registered' $r.Worktrees 1
    $env:FAKE_EXIT = '5'
    $env:TEMP = $deepTemp
    try { $r = Invoke-TestRef $deep @('-Ref', $deepHead, '-Only', 'core') } finally { $env:TEMP = $savedTemp; $env:FAKE_EXIT = $null }
    Check 'deep temp folder: a failing test.ps1 still fails with its exit code' $r.Code 5

    # --- npm ci only for steps that need node_modules (older commit: no recorder, so unrecorded) ----------------------
    function Get-CiRuns { if (Test-Path -LiteralPath $mark) { (Get-Content -Raw -LiteralPath $mark).TrimEnd(',') } else { '' } }
    Remove-Item -LiteralPath $mark -ErrorAction SilentlyContinue
    $r = Invoke-TestRef $plain @('-Ref', $plain.New, '-Only', 'build,core')
    Check 'core steps only: no npm ci' (Get-CiRuns) ''
    $r = Invoke-TestRef $plain @('-Ref', $plain.New, '-Only', 'typecheck,shell')
    Check 'shell steps: npm ci runs once' (Get-CiRuns) 'ci'
    Check 'no recorder in the commit: says the run is not recorded' ($r.Out -match 'not recorded') 'True'
    Check 'npm ci runs in the worktree''s shell folder' ($r.Out -match 'fake npm ci in .*\\ytr-[0-9a-f]{8}\\shell') 'True'
    Remove-Item -LiteralPath $mark -ErrorAction SilentlyContinue
    $r = Invoke-TestRef $plain @('-Ref', $plain.New)
    Check 'all steps: npm ci runs' (Get-CiRuns) 'ci'
    Remove-Item -LiteralPath $mark -ErrorAction SilentlyContinue
    $r = Invoke-TestRef $plain @('-Ref', $plain.New, '-Only', 'e2e')
    Check 'e2e: npm ci runs' (Get-CiRuns) 'ci'
    Remove-Item -LiteralPath $mark -ErrorAction SilentlyContinue
    $env:FAKE_CI_EXIT = '7'
    $r = Invoke-TestRef $plain @('-Ref', $plain.New, '-Only', 'shell')
    Check 'npm ci fails: its exit code, test.ps1 does not run' "$($r.Code) $($r.Out -match 'FAKE summary line')" '7 False'
    Check 'npm ci fails: the worktree is removed' "$(Test-Path -LiteralPath $r.Tree) $($r.Worktrees)" 'False 1'
    $env:FAKE_CI_EXIT = $null

    # --- the e2e JSON report outlives the worktree; the npm ci step has its run-report line ----------------------
    $reportOut = Join-Path $plain.Path 'shell\test-results\e2e-results.json'
    $writeStale = { New-Item -ItemType Directory -Force -Path (Split-Path -Parent $reportOut) | Out-Null; Set-Content -LiteralPath $reportOut -Value 'stale' -Encoding ASCII }
    & $writeStale
    $env:FAKE_E2E_JSON = '{"suites":[]}'
    $r = Invoke-TestRef $plain @('-Ref', $plain.New, '-Only', 'e2e')
    $env:FAKE_E2E_JSON = $null
    Check 'e2e report: copied from the worktree to the same path in the checkout' ((Get-Content -Raw -LiteralPath $reportOut).Trim()) '{"suites":[]}'
    Check 'e2e report: the worktree is still removed' "$(Test-Path -LiteralPath $r.Tree) $($r.Worktrees)" 'False 1'
    Check 'e2e report: the npm ci step line comes just before its old line' (@($r.Lines)[[array]::IndexOf(@($r.Lines), (@($r.Lines) | Where-Object { $_ -like 'npm ci in *' } | Select-Object -First 1)) - 1]) '::yawble step npm ci'
    Check 'e2e report: the last line is still the test summary' $r.Lines[-1] 'FAKE summary line'
    & $writeStale
    $r = Invoke-TestRef $plain @('-Ref', $plain.New, '-Only', 'e2e')
    Check 'e2e report: none written this run, so an older one is gone' (Test-Path -LiteralPath $reportOut) 'False'
    & $writeStale
    $r = Invoke-TestRef $plain @('-Ref', $plain.New, '-Only', 'core')
    Check 'e2e report: left alone when e2e is not chosen' ((Get-Content -Raw -LiteralPath $reportOut).Trim()) 'stale'
    Remove-Item -LiteralPath (Split-Path -Parent $reportOut) -Recurse -Force
    $env:YAWBLE_RUN_LINES_BY_CALLER = '1'
    $r = Invoke-TestRef $plain @('-Ref', $plain.New, '-Only', 'shell')
    $env:YAWBLE_RUN_LINES_BY_CALLER = $null
    Check 'npm ci step line: none when the caller reports the run' (@($r.Lines | Where-Object { $_ -like '::yawble*' }).Count) 0
    Remove-Item -LiteralPath $mark -ErrorAction SilentlyContinue

    # --- recorded: npm ci is its own step in the same run ---------------------------------------------------------
    $rec = New-FakeRepo 'recorded' $true
    Remove-Item -LiteralPath $mark -ErrorAction SilentlyContinue
    $env:FAKE_EXIT = '4'
    $r = Invoke-TestRef $rec @('-Ref', $rec.New, '-Only', 'shell')
    $env:FAKE_EXIT = $null
    Check 'recorded: exit code is the child''s' $r.Code 4
    $runDir = ''
    foreach ($line in $r.Lines) { if ($line -match '^FAKE by=\[.*\] dir=\[(.+)\]$') { $runDir = $Matches[1] } }
    Check 'recorded: test.ps1 joins a run folder' ($runDir -ne '' -and (Test-Path -LiteralPath (Join-Path $runDir 'run.json'))) 'True'
    $run = Get-Content -Raw -LiteralPath (Join-Path $runDir 'run.json') | ConvertFrom-Json
    Check 'recorded: the run is for the desktop repo at the commit' "$($run.repo) $($run.commit)" "desktop $($rec.New)"
    Check 'recorded: the run lists npm ci and the chosen step' ($run.suites -join ',') 'npm ci,shell'
    Check 'recorded: the run ended with the child''s exit code' "$($null -ne $run.endedAt) $($run.exitCode)" 'True 4'
    $summary = Get-Content -Raw -LiteralPath (Join-Path $runDir 'summary.json') | ConvertFrom-Json
    Check 'recorded: npm ci is a suite of the run with its exit code' $summary.suites.'npm ci'.exitCode 0
    Check 'recorded: the stand-in ran once' (Get-CiRuns) 'ci'
    Check 'recorded: the worktree is removed' "$(Test-Path -LiteralPath $r.Tree) $($r.Worktrees)" 'False 1'
    $env:YAWBLE_TEST_RUN_DIR = $null

    # --- recorded run, a core-only choice: no npm ci suite ----------------------------------------------------------
    $r = Invoke-TestRef $rec @('-Ref', $rec.New, '-Only', 'core')
    foreach ($line in $r.Lines) { if ($line -match '^FAKE by=\[.*\] dir=\[(.+)\]$') { $runDir = $Matches[1] } }
    $run = Get-Content -Raw -LiteralPath (Join-Path $runDir 'run.json') | ConvertFrom-Json
    Check 'recorded core-only: the run lists only core' ($run.suites -join ',') 'core'
    Check 'recorded core-only: the run ended' ($null -ne $run.endedAt) 'True'
    Check 'recorded core-only: no filter, only core' "$($null -eq $run.filter) $($run.only -join ',')" 'True core'
    $env:YAWBLE_TEST_RUN_DIR = $null

    # --- recorded with -Filter: the run test-ref.ps1 starts carries it ---------------------------------------------
    $r = Invoke-TestRef $rec @('-Ref', $rec.New, '-Only', 'core', '-Filter', 'A.B.C|D.E.F')
    foreach ($line in $r.Lines) { if ($line -match '^FAKE by=\[.*\] dir=\[(.+)\]$') { $runDir = $Matches[1] } }
    $run = Get-Content -Raw -LiteralPath (Join-Path $runDir 'run.json') | ConvertFrom-Json
    Check 'recorded with -Filter: run.json carries the filter and the chosen steps' "$($run.filter) $($run.only -join ',')" 'A.B.C|D.E.F core'
    $env:YAWBLE_TEST_RUN_DIR = $null

    # --- a file in the worktree is held open when git removes it: the folder is removed on a retry ------------------
    # This test process holds shell\keep.txt open with no sharing (as a virus scanner or an editor would) from the
    # moment the fake test.ps1 names its worktree until 3 s later, so git worktree remove fails while the retries
    # (every 2 s) outlast the lock.
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Threading;
public static class TreeLocker {
    public static void Start(string mark, int holdMs) {
        Thread t = new Thread(delegate () {
            DateTime deadline = DateTime.UtcNow.AddSeconds(120);
            while (!File.Exists(mark) && DateTime.UtcNow < deadline) Thread.Sleep(50);
            if (!File.Exists(mark)) return;
            string tree = File.ReadAllText(mark).Trim();
            using (FileStream fs = new FileStream(Path.Combine(Path.Combine(tree, "shell"), "keep.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                File.WriteAllText(mark + ".locked", "x");
                Thread.Sleep(holdMs);
            }
        });
        t.IsBackground = true;
        t.Start();
    }
}
'@
    $lockMark = Join-Path $tmp 'lock-mark.txt'
    $env:FAKE_LOCK_MARK = $lockMark
    [TreeLocker]::Start($lockMark, 3000)
    $r = Invoke-TestRef $plain @('-Ref', $plain.New, '-Only', 'core')
    $env:FAKE_LOCK_MARK = $null
    Check 'locked file: the file was held while test.ps1 ran' (Test-Path -LiteralPath "$lockMark.locked") 'True'
    Check 'locked file: the worktree is removed on a retry' "$($r.Tree -ne '') $(Test-Path -LiteralPath $r.Tree) $($r.Worktrees)" 'True False 1'
    Check 'locked file: no warning' ($r.Out -match 'Could not remove') 'False'
    Check 'locked file: exit code 0 passes through' $r.Code 0
    if ($r.Tree -and (Test-Path -LiteralPath $r.Tree)) { Start-Sleep -Seconds 3; Remove-Item -LiteralPath $r.Tree -Recurse -Force -ErrorAction SilentlyContinue }
} finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
Write-Host "$passed passed, $failures failed"
if ($failures -gt 0) { exit 1 }
exit 0
