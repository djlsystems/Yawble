# Offline checks for scripts/test-steps.ps1 (the step table) and scripts/test.ps1 (the Windows full run).
# Nothing real runs: test.ps1 is driven with a fake step table ($env:YAWBLE_TEST_STEPS_FILE) of small `node -e`
# stand-ins in a temp folder, and its run folders go to a temp YAWBLE_TEST_RUNS.
# Run: pwsh scripts/tests/test-steps.tests.ps1   (exits non-zero on any failure; scripts/test-all.sh runs it)
$ErrorActionPreference = 'Stop'
$scripts = Split-Path -Parent $PSScriptRoot
$root = Split-Path -Parent $scripts
. (Join-Path $scripts 'test-steps.ps1')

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

function Find-Step([object[]]$Steps, [string]$Name) { return @($Steps | Where-Object { $_.Name -eq $Name })[0] }

# The step table
$expectedNames = 'build,core,bridge,codebrowser-dotnet,sandbox-gate,release-functions,script-tests,code-browser,fuses,typecheck,lint,shell-build,shell,e2e'
$steps = @(Get-TestSteps -Root $root -RunDir 'C:\runs\r1')
Check 'step names match test-all.sh order' (($steps | ForEach-Object { $_.Name }) -join ',') $expectedNames

# Every `node --test` file test-all.sh runs from the repository root is in the script-tests step; the fuses test runs
# from packaging/ and is its own step.
$allSh = Get-Content -LiteralPath (Join-Path $scripts 'test-all.sh')
$nodeFiles = @($allSh | ForEach-Object { if ($_ -match '^\s*node --test (\S+)\s*$') { $Matches[1] } } | Where-Object { $_ -ne 'tests/fuses.test.mjs' })
$scriptTests = (Find-Step $steps 'script-tests').Command
Check 'test-all.sh names node --test files' ($nodeFiles.Count -gt 5) 'True'
Check 'script-tests runs every node --test file of test-all.sh' (@($nodeFiles | Where-Object { $scriptTests -notcontains $_ }) -join ',') ''
Check 'script-tests runs the files one at a time, as test-all.sh does' ($scriptTests -contains '--test-concurrency=1') 'True'
$psFiles = @($allSh | ForEach-Object { if ($_ -match '-File (scripts/tests/\S+\.ps1)') { $Matches[1] } } | Select-Object -Unique)
$releaseFunctions = (Find-Step $steps 'release-functions').Command -join ' '
Check 'test-all.sh names the PowerShell test files' ($psFiles -join ',') 'scripts/tests/release-functions.tests.ps1,scripts/tests/test-steps.tests.ps1,scripts/tests/test-ref.tests.ps1'
Check 'release-functions runs every PowerShell test file of test-all.sh' (@($psFiles | Where-Object { -not $releaseFunctions.Contains((Join-Path $root $_)) }) -join ',') ''

$core = Find-Step $steps 'core'
Check 'core: dotnet test of the core project, detailed, TRX in the run folder, hang dump' ($core.Command -join ' ') "dotnet test --project core/tests/Yawble.Core.Tests -c Debug --no-build --output detailed --no-ansi --no-progress --report-trx --results-directory $(Join-Path 'C:\runs\r1' 'trx') --hangdump --hangdump-timeout 10m"
Check 'core: parsed as mtp' $core.Parse 'mtp'
Check 'core: runs from the root' $core.Dir $root
Check 'bridge: the same shape for its project' ((Find-Step $steps 'bridge').Command -join ' ') ($core.Command -join ' ').Replace('core/tests/Yawble.Core.Tests', 'bridge/tests/Yawble.Bridge.Tests')
Check 'codebrowser-dotnet: the same shape for its project' ((Find-Step $steps 'codebrowser-dotnet').Command -join ' ') ($core.Command -join ' ').Replace('core/tests/Yawble.Core.Tests', 'core/tests/Yawble.CodeBrowser.Tests')
Check 'build: the solution, Debug' ((Find-Step $steps 'build').Command -join ' ') 'dotnet build Yawble.slnx -c Debug'
Check 'sandbox-gate: the release gate, no build' ((Find-Step $steps 'sandbox-gate').Command -join ' ') 'dotnet run --project core/tools/Yawble.SandboxCheck --no-build'
$vitestReporter = Join-Path $root 'scripts/test-run/vitest-reporter.mjs'
$playwrightReporter = Join-Path $root 'scripts/test-run/playwright-reporter.mjs'
$codeBrowser = Find-Step $steps 'code-browser'
Check 'code-browser: vitest with the run-folder reporter' ($codeBrowser.Command -join ' ') "npx vitest run --reporter=default --reporter=$vitestReporter"
Check 'code-browser: in its package, which needs its node_modules' "$($codeBrowser.Dir) | $($codeBrowser.Needs -join ',')" "$(Join-Path $root 'code-browser') | $(Join-Path $root 'code-browser')"
Check 'shell: vitest with the run-folder reporter' ((Find-Step $steps 'shell').Command -join ' ') "npx vitest run --reporter=default --reporter=$vitestReporter"
Check 'e2e: Playwright with the list and run-folder reporters' ((Find-Step $steps 'e2e').Command -join ' ') "npx playwright test --reporter=list,$playwrightReporter"
Check 'e2e: parsed by its reporter' (Find-Step $steps 'e2e').Parse 'playwright'
$fuses = Find-Step $steps 'fuses'
Check 'fuses: in packaging, needs the shell and packaging packages' "$($fuses.Dir) | $($fuses.Needs -join ',') | $($fuses.Command -join ' ')" "$(Join-Path $root 'packaging') | $(Join-Path $root 'shell'),$(Join-Path $root 'packaging') | node --test tests/fuses.test.mjs"
Check 'typecheck, lint and shell-build: npm scripts in shell' ((@('typecheck', 'lint', 'shell-build') | ForEach-Object { (Find-Step $steps $_).Command -join ' ' }) -join ' / ') 'npm run typecheck / npm run lint / npm run build'

# Without a run folder there is nowhere for the TRX file: no TRX.
$unrecorded = Find-Step @(Get-TestSteps -Root $root) 'core'
Check 'no run folder: no TRX flags' ($unrecorded.Command -join ' ') 'dotnet test --project core/tests/Yawble.Core.Tests -c Debug --no-build --output detailed --no-ansi --no-progress --hangdump --hangdump-timeout 10m'

# A run without the build step: the .NET steps build themselves.
$selfBuilt = @(Get-TestSteps -Root $root -RunDir 'C:\runs\r1' -NoBuild $false)
Check 'no build step: no --no-build anywhere' (@($selfBuilt | Where-Object { $_.Command -contains '--no-build' }).Count) 0
Check 'no build step: core is otherwise the same' ((Find-Step $selfBuilt 'core').Command -join ' ') ($core.Command -join ' ').Replace(' --no-build', '')

# -Filter: full test names separated by |, for the core step only.
# A FullyQualifiedName never holds theory arguments, so each name is taken up to its first "(" (failed.json names
# failed tests with their arguments).
$filtered = @(Get-TestSteps -Root $root -RunDir 'C:\runs\r1' -Filter 'A.B.C|D.E.F(x: 1)')
Check 'filter: core gets a VSTest filter of full names, theory arguments dropped' ((Find-Step $filtered 'core').Command[-2..-1] -join ' ') '--filter FullyQualifiedName=A.B.C|FullyQualifiedName=D.E.F'
$theory = Find-Step @(Get-TestSteps -Root $root -Filter 'X.Y.Method(name: "a", n: 1)|X.Y.Method(name: "b", n: 2)') 'core'
Check 'filter: two rows of one theory give one filter term' $theory.Command[-1] 'FullyQualifiedName=X.Y.Method'
$piped = Find-Step @(Get-TestSteps -Root $root -Filter 'X.Y.M(line: "a|b (c")|X.Y.N') 'core'
Check 'filter: a | inside theory arguments does not split the name' $piped.Command[-1] 'FullyQualifiedName=X.Y.M|FullyQualifiedName=X.Y.N'
$odd = Find-Step @(Get-TestSteps -Root $root -Filter 'A.B!C&D=E~F\G)H') 'core'
Check 'filter: VSTest filter operators in a name are escaped' $odd.Command[-1] 'FullyQualifiedName=A.B\!C\&D\=E\~F\\G\)H'
Check 'filter: other steps are unchanged' ((Find-Step $filtered 'bridge').Command -join ' ') ((Find-Step $steps 'bridge').Command -join ' ')
Check 'filter: blanks and empty names are dropped' ((Find-Step @(Get-TestSteps -Root $root -Filter ' A.B | |C.D ') 'core').Command[-1]) 'FullyQualifiedName=A.B|FullyQualifiedName=C.D'

# -Classes: one --filter-class per class on the core command; -ShellFiles: the shell step as vitest related.
$classed = @(Get-TestSteps -Root $root -RunDir 'C:\runs\r1' -Classes @('A.B.C', 'D.E.F'))
Check '-Classes: one --filter-class per class on the core command' ((Find-Step $classed 'core').Command[-4..-1] -join ' ') '--filter-class A.B.C --filter-class D.E.F'
Check '-Classes: no --filter on core' (@((Find-Step $classed 'core').Command | Where-Object { $_ -eq '--filter' }).Count) 0
Check '-Classes: other steps are unchanged' ((@($classed | Where-Object { $_.Name -ne 'core' }) | ForEach-Object { "$($_.Name): $($_.Command -join ' ')" }) -join "`n") ((@($steps | Where-Object { $_.Name -ne 'core' }) | ForEach-Object { "$($_.Name): $($_.Command -join ' ')" }) -join "`n")
$both = ''
try { Get-TestSteps -Root $root -Filter 'A.B.C' -Classes @('D.E.F') | Out-Null } catch { $both = $_.Exception.Message }
Check '-Classes with -Filter throws' $both '-Filter and -Classes are separate: choose one.'
$related = @(Get-TestSteps -Root $root -ShellFiles @('src/a.ts', 'src/b.tsx'))
Check '-ShellFiles: the shell step is vitest related with the files and the same reporters' ((Find-Step $related 'shell').Command -join ' ') "npx vitest related --run src/a.ts src/b.tsx --reporter=default --reporter=$vitestReporter"
Check '-ShellFiles: code-browser keeps plain vitest run' ((Find-Step $related 'code-browser').Command -join ' ') "npx vitest run --reporter=default --reporter=$vitestReporter"
Check '-ShellFiles: the core step is unchanged' ((Find-Step $related 'core').Command -join ' ') ((Find-Step (Get-TestSteps -Root $root) 'core').Command -join ' ')

# -Only
Check '-Only picks steps and keeps order' ((Select-TestSteps -Steps $steps -Only @('shell', 'build', 'core') | ForEach-Object { $_.Name }) -join ',') 'build,core,shell'
Check '-Only takes comma-separated names (as -File passes them)' ((Select-TestSteps -Steps $steps -Only @('core,build') | ForEach-Object { $_.Name }) -join ',') 'build,core'
Check 'no -Only: every step' (@(Select-TestSteps -Steps $steps -Only @()).Count) $steps.Count
$refused = ''
try { Select-TestSteps -Steps $steps -Only @('core', 'nope') | Out-Null } catch { $refused = $_.Exception.Message }
Check '-Only refuses an unknown name' ($refused -like '*Unknown step: nope*') 'True'

# What test-run.mjs is told to parse
Check 'recorder parse: mtp' (Get-RecorderParse 'mtp') 'mtp'
Check 'recorder parse: vitest is its reporter' (Get-RecorderParse 'vitest') 'none'
Check 'recorder parse: playwright is its reporter' (Get-RecorderParse 'playwright') 'none'
Check 'recorder parse: none' (Get-RecorderParse 'none') 'none'

# --- test.ps1 with a fake step table -------------------------------------------------------------------------------
# The same PowerShell edition as this one (see release.ps1).
$posh = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell' }
$poshExe = Join-Path $PSHOME "$posh.exe"
if (-not (Test-Path -LiteralPath $poshExe)) { $poshExe = (Get-Command $posh -ErrorAction Stop).Source }
$testPs1 = Join-Path $scripts 'test.ps1'
$recorder = Join-Path $scripts 'test-run/test-run.mjs'

$saved = @{}
foreach ($name in 'YAWBLE_TEST_RUN_DIR', 'YAWBLE_TEST_RUN_SUITE', 'YAWBLE_TEST_RUN_BY', 'YAWBLE_TEST_RUNS', 'YAWBLE_TEST_STEPS_FILE', 'FAKE_MARK') {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $null)
}
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("yawble-test-steps-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null

# A stand-in step: appends its name to $env:FAKE_MARK, prints a line, exits with the code.
function New-FakeStep([string]$Name, [int]$Code) {
    return @{ Name = $Name; Dir = $tmp; Parse = 'none'; Command = @('node', '-e', "require('fs').appendFileSync(process.env.FAKE_MARK, '$Name,'); console.log('fake $Name'); process.exit($Code)") }
}
function Set-FakeTable([object[]]$Steps) {
    $file = Join-Path $tmp 'steps.json'
    ConvertTo-Json -InputObject @($Steps) -Depth 5 | Set-Content -LiteralPath $file -Encoding ASCII
    $env:YAWBLE_TEST_STEPS_FILE = $file
}
function Invoke-TestPs1([string[]]$Arguments) {
    $ErrorActionPreference = 'Continue'
    $mark = Join-Path $tmp ("mark-" + [guid]::NewGuid().ToString('N') + '.txt')
    $env:FAKE_MARK = $mark
    $out = @(& $poshExe -NoProfile -File $testPs1 @Arguments 2>&1 | ForEach-Object { "$_" })
    $code = $LASTEXITCODE
    $ran = if (Test-Path -LiteralPath $mark) { (Get-Content -Raw -LiteralPath $mark).TrimEnd(',') } else { '' }
    return @{ Code = $code; Out = ($out -join "`n"); Ran = $ran }
}
function Get-RunFolders([string]$RunsRoot) {
    if (-not (Test-Path -LiteralPath $RunsRoot)) { return @() }
    return @(Get-ChildItem -LiteralPath $RunsRoot -Directory | ForEach-Object { $_.FullName })
}

try {
    Set-FakeTable @((New-FakeStep 'one' 0), (New-FakeStep 'two' 3), (New-FakeStep 'three' 5), (New-FakeStep 'four' 0))

    # Every step runs; the exit code is the first failure's; the run folder records each step and the run's end.
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs-all'
    $r = Invoke-TestPs1 @()
    Check 'a fake step table runs every step' $r.Ran 'one,two,three,four'
    Check 'a fake step table returns the first failure' $r.Code 3
    $runs = @(Get-RunFolders $env:YAWBLE_TEST_RUNS)
    Check 'one run folder' $runs.Count 1
    if ($runs.Count -eq 1) {
        $run = Get-Content -Raw -LiteralPath (Join-Path $runs[0] 'run.json') | ConvertFrom-Json
        Check 'run.json: the chosen steps are its suites' ($run.suites -join ',') 'one,two,three,four'
        Check 'run.json: ended with the run exit code' $run.exitCode 3
        $ends = @(Get-Content -LiteralPath (Join-Path $runs[0] 'events.jsonl') | ConvertFrom-Json | Where-Object { $_.type -eq 'suite-end' } | ForEach-Object { "$($_.suite)=$($_.exitCode)" })
        Check 'events: each step ended with its own exit code' ($ends -join ',') 'one=0,two=3,three=5,four=0'
    }
    Check 'step output passes through' ($r.Out -match 'fake three') 'True'

    # -Only
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs-only'
    $r = Invoke-TestPs1 @('-Only', 'four,one')
    Check '-Only runs the chosen steps in table order' $r.Ran 'one,four'
    Check '-Only: all chosen passed, exit 0' $r.Code 0
    $r = Invoke-TestPs1 @('-Only', 'four,nope')
    Check '-Only with an unknown name: refused' "$($r.Code -ne 0) $($r.Ran)" 'True '
    Check '-Only with an unknown name: says which' ($r.Out -match 'Unknown step: nope') 'True'
    $r = Invoke-TestPs1 @('-Only', 'nope')
    Check '-Only with an unknown name: no run folder started' (@(Get-RunFolders $env:YAWBLE_TEST_RUNS).Count) 1
    $run = Get-Content -Raw -LiteralPath (Join-Path @(Get-RunFolders $env:YAWBLE_TEST_RUNS)[0] 'run.json') | ConvertFrom-Json
    Check 'run.json: -Only is recorded as only (table order), no -Filter as filter null' "$($run.only -join ',')|$($null -eq $run.filter)" 'one,four|True'

    # -Filter is recorded as the run's filter; the summary is the last line, after the run folder.
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs-filter'
    $r = Invoke-TestPs1 @('-Only', 'one', '-Filter', 'A.B.C|D.E.F')
    $runs = @(Get-RunFolders $env:YAWBLE_TEST_RUNS)
    $run = if ($runs.Count -eq 1) { Get-Content -Raw -LiteralPath (Join-Path $runs[0] 'run.json') | ConvertFrom-Json } else { $null }
    Check 'run.json: -Filter is recorded as filter' "$($run.filter)|$($run.only -join ',')" 'A.B.C|D.E.F|one'
    $lines = @($r.Out -split "`n" | Where-Object { $_.Trim() })
    Check 'the summary is the last line' $lines[-1] 'Steps (exit codes): one 0'
    Check 'the run folder is printed just before it' ($lines[-2] -like 'Run folder: *') 'True'
    $r = Invoke-TestPs1 @()
    $run = Get-Content -Raw -LiteralPath (Join-Path @(Get-RunFolders $env:YAWBLE_TEST_RUNS | Sort-Object)[-1] 'run.json') | ConvertFrom-Json
    Check 'run.json: every step, no filter: only and filter are null' "$($null -eq $run.only) $($null -eq $run.filter)" 'True True'

    # Started from a folder outside any git checkout: the run is still at the repository's commit.
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs-elsewhere'
    $outside = Join-Path $tmp 'outside'
    New-Item -ItemType Directory -Path $outside | Out-Null
    Push-Location -LiteralPath $outside
    try { $r = Invoke-TestPs1 @('-Only', 'one') } finally { Pop-Location }
    $runs = @(Get-RunFolders $env:YAWBLE_TEST_RUNS)
    $head = (& git -C (Split-Path -Parent $scripts) rev-parse HEAD).Trim()
    $commit = if ($runs.Count -eq 1) { (Get-Content -Raw -LiteralPath (Join-Path $runs[0] 'run.json') | ConvertFrom-Json).commit } else { "no run folder: $($r.Out)" }
    Check 'started outside the repository: recorded at its HEAD' $commit $head

    # A run a caller started (release.ps1): joined, recorded into, not ended.
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs-join'
    $callerRun = (& node $recorder start --repo desktop --suites 'caller,one,four' --commit ('a' * 40) --ref main | Select-Object -Last 1)
    $env:YAWBLE_TEST_RUN_DIR = $callerRun
    $r = Invoke-TestPs1 @('-Only', 'one,four')
    $env:YAWBLE_TEST_RUN_DIR = $null
    Check 'joined run: the steps ran' "$($r.Code) $($r.Ran)" '0 one,four'
    Check 'joined run: no second run folder' (@(Get-RunFolders $env:YAWBLE_TEST_RUNS).Count) 1
    $run = Get-Content -Raw -LiteralPath (Join-Path $callerRun 'run.json') | ConvertFrom-Json
    Check 'joined run: not ended (the caller ends it)' "$($run.endedAt)|$($run.exitCode)" '|'
    $starts = @(Get-Content -LiteralPath (Join-Path $callerRun 'events.jsonl') | ConvertFrom-Json | Where-Object { $_.type -eq 'suite-start' } | ForEach-Object { $_.suite })
    Check 'joined run: the steps are recorded in it' ($starts -join ',') 'one,four'

    # -StepName: the one chosen step is run and recorded under another name (release.ps1's "core (rerun)").
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs-named'
    $r = Invoke-TestPs1 @('-Only', 'two', '-StepName', 'two (again)')
    Check '-StepName: the step runs, with its exit code' "$($r.Code) $($r.Ran)" '3 two'
    $runs = @(Get-RunFolders $env:YAWBLE_TEST_RUNS)
    if ($runs.Count -eq 1) {
        $ends = @(Get-Content -LiteralPath (Join-Path $runs[0] 'events.jsonl') | ConvertFrom-Json | Where-Object { $_.type -eq 'suite-end' } | ForEach-Object { "$($_.suite)=$($_.exitCode)" })
        Check '-StepName: recorded under that name' ($ends -join ',') 'two (again)=3'
    } else {
        Check '-StepName: one run folder' $runs.Count 1
    }
    Check '-StepName: the step heading uses that name' ($r.Out -match '== two \(again\) ==') 'True'
    $r = Invoke-TestPs1 @('-Only', 'one,two', '-StepName', 'x')
    Check '-StepName with two steps: refused, nothing runs' "$($r.Code) $($r.Ran)" '2 '

    # The recorder cannot start a run (its root is a file): the steps still run, unrecorded, with their exit codes.
    $blocker = Join-Path $tmp 'runs-blocked'
    Set-Content -LiteralPath $blocker -Value 'not a folder'
    $env:YAWBLE_TEST_RUNS = $blocker
    $r = Invoke-TestPs1 @()
    Check 'no run folder: every step still runs' $r.Ran 'one,two,three,four'
    Check 'no run folder: the first failure is the exit code' $r.Code 3
    Check 'no run folder: the recorder says so once' ([regex]::Matches($r.Out, 'test-run: recording stopped').Count) 1
} finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
Write-Host "$passed passed, $failures failed"
if ($failures -gt 0) { exit 1 }
exit 0
