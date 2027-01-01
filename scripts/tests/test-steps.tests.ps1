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
# The table's shape outside the sandbox is checked by default; the sandbox shape is asked for with -Sandbox $true.
$savedIsSandbox = $env:IS_SANDBOX
$env:IS_SANDBOX = $null
function Check([string]$Name, $Actual, $Expected) {
    if ("$Actual" -ceq "$Expected") {
        Write-Host "ok   $Name"
        $script:passed++
    } else {
        Write-Host "FAIL $Name`n     expected: $Expected`n     actual:   $Actual"
        $script:failures++
    }
}

# What -Filter makes of one name: exact, or the name closed by a dot (a class's or namespace's tests), not inside a longer path.
function Sub([string]$Name) { $t = "FullyQualifiedName=$Name|FullyQualifiedName~.$Name"; if ($Name.Contains('.')) { $t += "|FullyQualifiedName~$Name." }; return $t }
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
Check 'build: the solution, Debug, without SourceLink (the sandbox denies ~\.gitconfig)' ((Find-Step $steps 'build').Command -join ' ') 'dotnet build Yawble.slnx -c Debug -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false'
Check 'sandbox-gate: the release gate, no build' ((Find-Step $steps 'sandbox-gate').Command -join ' ') 'dotnet run --project core/tools/Yawble.SandboxCheck --no-build'
$vitestReporter = Join-Path $root 'scripts/test-run/vitest-reporter.mjs'
$playwrightReporter = Join-Path $root 'scripts/test-run/playwright-reporter.mjs'
$codeBrowser = Find-Step $steps 'code-browser'
Check 'code-browser: vitest with the run-folder reporter' ($codeBrowser.Command -join ' ') "npx vitest run --reporter=default --reporter=$vitestReporter"
Check 'code-browser: in its package, which needs its node_modules' "$($codeBrowser.Dir) | $($codeBrowser.Needs -join ',')" "$(Join-Path $root 'code-browser') | $(Join-Path $root 'code-browser')"
Check 'shell: vitest with the run-folder reporter' ((Find-Step $steps 'shell').Command -join ' ') "npx vitest run --reporter=default --reporter=$vitestReporter"
Check 'e2e: Playwright with the run-folder reporter added to the config''s' ((Find-Step $steps 'e2e').Command -join ' ') "npx playwright test --add-reporter=$playwrightReporter"
# The config's reporters: list (the console output as before) and the JSON report at a fixed path in outputDir.
$pwConfig = Get-Content -Raw -LiteralPath (Join-Path $root 'shell/playwright.config.ts')
Check 'e2e: the config keeps the list reporter and writes the JSON report' ($pwConfig.Contains("reporter: [['list'], ['json', { outputFile: E2E_JSON_REPORT }]],") -and $pwConfig.Contains("const E2E_JSON_REPORT = 'test-results/e2e-results.json';")) 'True'
Check 'e2e: the JSON report is inside the outputDir Playwright empties at the start of a run' ($pwConfig.Contains("outputDir: 'test-results',")) 'True'
Check 'e2e: no --reporter on the command line (it would replace the config''s reporters)' (@((Find-Step $steps 'e2e').Command | Where-Object { $_ -like '--reporter*' }).Count) 0

# The run-report lines
Check 'Format-YawbleLine: kind and text' (Format-YawbleLine 'step' 'core') '::yawble step core'
Check 'Format-YawbleLine: line breaks become spaces' (Format-YawbleLine 'failure' "A.B`r`nC") '::yawble failure A.B C'
Check 'Format-YawbleLine: no text' (Format-YawbleLine 'result' '') '::yawble result'
Check 'Format-YawbleResult: passed, counts unknown' (Format-YawbleResult -ExitCode 0 -Counts $null) '::yawble result passed'
Check 'Format-YawbleResult: failed with counts' (Format-YawbleResult -ExitCode 3 -Counts @{ passed = 5; failed = 2; skipped = 1 }) '::yawble result failed 5 passed, 2 failed, 1 skipped'
$savedLinesVar = $env:YAWBLE_RUN_LINES_BY_CALLER
$env:YAWBLE_RUN_LINES_BY_CALLER = '1'
$off = Test-YawbleLinesOn
$env:YAWBLE_RUN_LINES_BY_CALLER = $null
$on = Test-YawbleLinesOn
$env:YAWBLE_RUN_LINES_BY_CALLER = $savedLinesVar
Check 'Test-YawbleLinesOn: off when the caller reports the run' "$off $on" 'False True'
$countsDir = Join-Path ([IO.Path]::GetTempPath()) ("ytc-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $countsDir | Out-Null
try {
    Check 'Get-RunStepCounts: no events file, not known' ($null -eq (Get-RunStepCounts -RunDir $countsDir -Suites @('a'))) 'True'
    Set-Content -LiteralPath (Join-Path $countsDir 'events.jsonl') -Encoding ASCII -Value @(
        '{"suite":"a","type":"suite-end","exitCode":1,"passed":9,"failed":9,"skipped":9}',
        '{"suite":"a","type":"test-end","outcome":"failed","name":"x"}',
        '{"suite":"a","type":"suite-end","exitCode":1,"passed":3,"failed":1,"skipped":0}',
        'torn {"suite-end"',
        '{"suite":"b","type":"suite-end","exitCode":0,"passed":2,"failed":0,"skipped":4}',
        '{"suite":"other","type":"suite-end","exitCode":0,"passed":50,"failed":0,"skipped":0}',
        '{"suite":"none","type":"suite-end","exitCode":0,"passed":0,"failed":0,"skipped":0}')
    $c = Get-RunStepCounts -RunDir $countsDir -Suites @('a', 'b')
    Check 'Get-RunStepCounts: each step''s last suite-end, added up, other steps left out' "$($c.passed) $($c.failed) $($c.skipped)" '5 1 4'
    Check 'Get-RunStepCounts: steps that counted no test, not known' ($null -eq (Get-RunStepCounts -RunDir $countsDir -Suites @('none'))) 'True'
    Check 'Get-RunStepCounts: no run folder, not known' ($null -eq (Get-RunStepCounts -RunDir '' -Suites @('a'))) 'True'
} finally {
    Remove-Item -LiteralPath $countsDir -Recurse -Force -ErrorAction SilentlyContinue
}
Check 'e2e: parsed by its reporter' (Find-Step $steps 'e2e').Parse 'playwright'
Check 'e2e: with the build step in the run, nothing to prepare' ([bool](Find-Step $steps 'e2e').Prepare) $false
Check 'steps other than e2e never prepare' (@($steps | Where-Object { $_.Name -ne 'e2e' -and $_.Prepare }).Count) 0
$e2eSelfBuilt = Find-Step @(Get-TestSteps -Root $root -NoBuild $false) 'e2e'
Check 'e2e without the build step: builds the core in Debug first, without SourceLink' (@($e2eSelfBuilt.Prepare).Count.ToString() + ' ' + (@($e2eSelfBuilt.Prepare)[0].Command -join ' ') + ' in ' + @($e2eSelfBuilt.Prepare)[0].Dir) "1 dotnet build core/src/Yawble.Core -c Debug -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false in $root"
$e2eNoShell = Find-Step @(Get-TestSteps -Root $root -NoBuild $true -ShellBuilt $false) 'e2e'
Check 'e2e without the shell-build step: builds the shell in shell first' (@($e2eNoShell.Prepare).Count.ToString() + ' ' + (@($e2eNoShell.Prepare)[0].Command -join ' ') + ' in ' + @($e2eNoShell.Prepare)[0].Dir) "1 npm run build in $(Join-Path $root 'shell')"
$e2eNeither = Find-Step @(Get-TestSteps -Root $root -NoBuild $false -ShellBuilt $false) 'e2e'
Check 'e2e without build and shell-build: core first, then shell' ((@($e2eNeither.Prepare) | ForEach-Object { $_.Label }) -join ',') 'core,shell'
Check 'e2e without the build step: the Playwright command is unchanged' ($e2eSelfBuilt.Command -join ' ') ((Find-Step $steps 'e2e').Command -join ' ')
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
Check 'filter: core gets a VSTest filter of full names, theory arguments dropped' ((Find-Step $filtered 'core').Command[-2..-1] -join ' ') ('--filter ' + (Sub 'A.B.C') + '|' + (Sub 'D.E.F'))
$theory = Find-Step @(Get-TestSteps -Root $root -Filter 'X.Y.Method(name: "a", n: 1)|X.Y.Method(name: "b", n: 2)') 'core'
Check 'filter: two rows of one theory give one filter term' $theory.Command[-1] (Sub 'X.Y.Method')
$piped = Find-Step @(Get-TestSteps -Root $root -Filter 'X.Y.M(line: "a|b (c")|X.Y.N') 'core'
Check 'filter: a | inside theory arguments does not split the name' $piped.Command[-1] ((Sub 'X.Y.M') + '|' + (Sub 'X.Y.N'))
$odd = Find-Step @(Get-TestSteps -Root $root -Filter 'A.B!C&D=E~F\G)H') 'core'
Check 'filter: VSTest filter operators in a name are escaped' $odd.Command[-1] (Sub 'A.B\!C\&D\=E\~F\\G\)H')
Check 'filter: other steps are unchanged' ((Find-Step $filtered 'bridge').Command -join ' ') ((Find-Step $steps 'bridge').Command -join ' ')
Check 'filter: blanks and empty names are dropped' ((Find-Step @(Get-TestSteps -Root $root -Filter ' A.B | |C.D ') 'core').Command[-1]) ((Sub 'A.B') + '|' + (Sub 'C.D'))

# A class name, a namespace and a method name all work as names. The filter is read the way the test host reads it
# (= is the whole full name, ~ is "contains", !~ is "does not contain"): which of these full test names does it pick?
function Select-ByFilter([string]$Filter, [string[]]$FullNames) {
    $terms = @([regex]::Split($Filter, '(?<!\\)\|') | ForEach-Object {
        $m = [regex]::Match($_, '^FullyQualifiedName(=|~)(.*)$')
        [pscustomobject]@{ Op = $m.Groups[1].Value; Text = ($m.Groups[2].Value -replace '\\(.)', '$1') }
    })
    return @($FullNames | Where-Object {
        $full = $_
        @($terms | Where-Object { if ($_.Op -eq '=') { $full -eq $_.Text } else { $full.Contains($_.Text) } }).Count -gt 0
    })
}
$all = @('Y.Core.Tests.Teams.AlphaTests.One', 'Y.Core.Tests.Teams.AlphaTests.Two', 'Y.Core.Tests.Teams.AlphaTestsExtra.One',
    'Y.Core.Tests.Teams.Sub.BetaTests.One', 'Y.Core.Tests.TeamsOther.GammaTests.One'
    )
function Pick([string]$Names) { return (Select-ByFilter (Find-Step @(Get-TestSteps -Root $root -Filter $Names) 'core').Command[-1] $all) -join ',' }
Check 'filter: a full class name selects its tests (not AlphaTestsExtra)' (Pick 'Y.Core.Tests.Teams.AlphaTests') 'Y.Core.Tests.Teams.AlphaTests.One,Y.Core.Tests.Teams.AlphaTests.Two'
Check 'filter: a bare class name selects its tests' (Pick 'BetaTests') 'Y.Core.Tests.Teams.Sub.BetaTests.One'
Check 'filter: a bare class name also picks a neighbour that starts with it (documented over-selection)' (Pick 'AlphaTests') 'Y.Core.Tests.Teams.AlphaTests.One,Y.Core.Tests.Teams.AlphaTests.Two,Y.Core.Tests.Teams.AlphaTestsExtra.One'
Check 'filter: a bare Class.Method selects that test' (Pick 'GammaTests.One') 'Y.Core.Tests.TeamsOther.GammaTests.One'
Check 'filter: a full Ns.Class.Method selects that test' (Pick 'Y.Core.Tests.Teams.Sub.BetaTests.One') 'Y.Core.Tests.Teams.Sub.BetaTests.One'
Check 'filter: a namespace without the root selects its classes' (Pick 'Teams.Sub') 'Y.Core.Tests.Teams.Sub.BetaTests.One'
Check 'filter: a full namespace selects its classes and sub-namespaces (not TeamsOther)' (Pick 'Y.Core.Tests.Teams') 'Y.Core.Tests.Teams.AlphaTests.One,Y.Core.Tests.Teams.AlphaTests.Two,Y.Core.Tests.Teams.AlphaTestsExtra.One,Y.Core.Tests.Teams.Sub.BetaTests.One'
Check 'filter: a half name never selects (A.B does not select A.BC.X)' (Pick 'Y.Core.Tests.Teams.Alpha') ''
Check 'filter: a bare name is a prefix match on the class (the documented over-selection: Beta picks BetaTests)' (Pick 'Beta') 'Y.Core.Tests.Teams.Sub.BetaTests.One'
Check 'filter: a mixed list (namespace, class, method, theory row)' (Pick 'Y.Core.Tests.Teams.Sub|Y.Core.Tests.TeamsOther.GammaTests|Y.Core.Tests.Teams.AlphaTests.Two(x: 1)') 'Y.Core.Tests.Teams.AlphaTests.Two,Y.Core.Tests.Teams.Sub.BetaTests.One,Y.Core.Tests.TeamsOther.GammaTests.One'

# -Classes: one --filter-class per class on the core command; -ShellFiles: the shell step as vitest related.
$classed = @(Get-TestSteps -Root $root -RunDir 'C:\runs\r1' -Classes @('A.B.C', 'D.E.F'))
Check '-Classes: one --filter-class per class on the core command' ((Find-Step $classed 'core').Command[-4..-1] -join ' ') '--filter-class A.B.C --filter-class D.E.F'
Check '-Classes: no --filter on core' (@((Find-Step $classed 'core').Command | Where-Object { $_ -eq '--filter' }).Count) 0
Check '-Classes: other steps are unchanged' ((@($classed | Where-Object { $_.Name -ne 'core' }) | ForEach-Object { "$($_.Name): $($_.Command -join ' ')" }) -join "`n") ((@($steps | Where-Object { $_.Name -ne 'core' }) | ForEach-Object { "$($_.Name): $($_.Command -join ' ')" }) -join "`n")
$both = ''
try { Get-TestSteps -Root $root -Filter 'A.B.C' -Classes @('D.E.F') | Out-Null } catch { $both = $_.Exception.Message }
Check '-Classes with -Filter throws' $both '-Filter and -Classes are separate: choose one.'
# The selector (scripts/test-coverage/select.mjs) runs every core class once the classes need more than
# CLASS_ARGS_BUDGET characters; the rest of the core step's command line (the recorder call included, under a long run
# folder) must fit in what is left of Windows' 32,767.
$budgetMatch = [regex]::Match((Get-Content -Raw -LiteralPath (Join-Path $root 'scripts/test-coverage/select.mjs')), 'CLASS_ARGS_BUDGET = (\d+)')
$longRunDir = Join-Path $root ('runs\' + ('r' * 120))
$coreNoClasses = (Find-Step @(Get-TestSteps -Root $root -RunDir $longRunDir -NoBuild $false) 'core').Command
$coreLine = (@('node', (Join-Path $root 'scripts/test-run/test-run.mjs'), 'suite', 'core', '--parse', 'mtp', '--') + $coreNoClasses) -join ' '
Check '-Classes: the core step without classes fits beside the selector budget' ($budgetMatch.Success -and ($coreLine.Length + [int]$budgetMatch.Groups[1].Value) -lt 32767) 'True'
$related = @(Get-TestSteps -Root $root -ShellFiles @('src/a.ts', 'src/b.tsx'))
Check '-ShellFiles: the shell step is vitest related with the files and the same reporters' ((Find-Step $related 'shell').Command -join ' ') "npx vitest related --run src/a.ts src/b.tsx --reporter=default --reporter=$vitestReporter"
Check '-ShellFiles: code-browser keeps plain vitest run' ((Find-Step $related 'code-browser').Command -join ' ') "npx vitest run --reporter=default --reporter=$vitestReporter"
Check '-ShellFiles: the core step is unchanged' ((Find-Step $related 'core').Command -join ' ') ((Find-Step (Get-TestSteps -Root $root) 'core').Command -join ' ')

# The sandbox (-Sandbox $true, the default when IS_SANDBOX is 1): `dotnet test` cannot reach its test host there, so the
# .NET test steps run the built dll with xunit's own runner, read by exit code.
$sb = @(Get-TestSteps -Root $root -RunDir 'C:\runs\r1' -Sandbox $true)
$sbCore = Find-Step $sb 'core'
Check 'sandbox: core runs its dll with xunit, TRX in the run folder' ($sbCore.Command -join ' ') "dotnet exec core/tests/Yawble.Core.Tests/bin/Debug/net10.0/Yawble.Core.Tests.dll -noColor -noLogo -result-trx $(Join-Path 'C:\runs\r1\trx' 'Yawble.Core.Tests.trx')"
Check 'sandbox: bridge and codebrowser-dotnet run their own dlls' (((Find-Step $sb 'bridge').Command[2]) + ' ' + ((Find-Step $sb 'codebrowser-dotnet').Command[2])) 'bridge/tests/Yawble.Bridge.Tests/bin/Debug/net10.0/Yawble.Bridge.Tests.dll core/tests/Yawble.CodeBrowser.Tests/bin/Debug/net10.0/Yawble.CodeBrowser.Tests.dll'
Check 'sandbox: the .NET test steps are read by exit code' ((@('core', 'bridge', 'codebrowser-dotnet') | ForEach-Object { (Find-Step $sb $_).Parse }) -join ',') 'none,none,none'
Check 'sandbox: no dotnet test anywhere' (@($sb | Where-Object { ($_.Command -join ' ') -like 'dotnet test*' }).Count) 0
Check 'sandbox: the build step is the same, without SourceLink' ((Find-Step $sb 'build').Command -join ' ') ((Find-Step $steps 'build').Command -join ' ')
Check 'sandbox, with the build step: nothing to prepare' (@($sb | Where-Object { $_.Name -ne 'e2e' -and $_.Prepare }).Count) 0
Check 'sandbox, no run folder: no TRX' ((Find-Step @(Get-TestSteps -Root $root -Sandbox $true) 'core').Command -join ' ') 'dotnet exec core/tests/Yawble.Core.Tests/bin/Debug/net10.0/Yawble.Core.Tests.dll -noColor -noLogo'
$sbSelf = @(Get-TestSteps -Root $root -Sandbox $true -NoBuild $false)
Check 'sandbox, no build step: each .NET test step builds its project first, without SourceLink' ((@('core', 'bridge', 'codebrowser-dotnet') | ForEach-Object { @((Find-Step $sbSelf $_).Prepare)[0].Command -join ' ' }) -join ' / ') ((@('core/tests/Yawble.Core.Tests', 'bridge/tests/Yawble.Bridge.Tests', 'core/tests/Yawble.CodeBrowser.Tests') | ForEach-Object { "dotnet build $_ -c Debug -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false" }) -join ' / ')
Check 'sandbox, no build step: the test command is the same' ((Find-Step $sbSelf 'core').Command -join ' ') 'dotnet exec core/tests/Yawble.Core.Tests/bin/Debug/net10.0/Yawble.Core.Tests.dll -noColor -noLogo'
Check 'sandbox: -Classes give one -class each' ((Find-Step @(Get-TestSteps -Root $root -Sandbox $true -Classes @('A.B.C', 'D.E.F')) 'core').Command[-4..-1] -join ' ') '-class A.B.C -class D.E.F'
Check 'sandbox: IS_SANDBOX=1 picks the sandbox shape' $(try { $env:IS_SANDBOX = '1'; (Find-Step @(Get-TestSteps -Root $root) 'core').Command[1] } finally { $env:IS_SANDBOX = $null }) 'exec'
# -Filter in the sandbox: -method patterns (xunit matches the full method name, * at either end, patterns or-ed) reach
# exactly what the VSTest filter reaches.
function Select-ByMethodPatterns([string[]]$Command, [string[]]$FullNames) {
    $patterns = @(for ($i = 0; $i -lt $Command.Count - 1; $i++) { if ($Command[$i] -eq '-method') { $Command[$i + 1] } })
    return @($FullNames | Where-Object { $full = $_; @($patterns | Where-Object { $full -like $_ }).Count -gt 0 })
}
$sbAlpha = (Select-ByMethodPatterns (Find-Step @(Get-TestSteps -Root $root -Sandbox $true -Filter 'AlphaTests') 'core').Command $all) -join ','
Check 'sandbox filter: a bare class name does not over-select its neighbour (xunit patterns end at a dot)' $sbAlpha 'Y.Core.Tests.Teams.AlphaTests.One,Y.Core.Tests.Teams.AlphaTests.Two'
foreach ($names in @('Y.Core.Tests.Teams.AlphaTests', 'BetaTests', 'GammaTests.One', 'Y.Core.Tests.Teams.Sub.BetaTests.One', 'Teams.Sub',
        'Y.Core.Tests.Teams', 'Y.Core.Tests.Teams.Alpha', 'Y.Core.Tests.Teams.Sub|Y.Core.Tests.TeamsOther.GammaTests|Y.Core.Tests.Teams.AlphaTests.Two(x: 1)')) {
    $viaXunit = (Select-ByMethodPatterns (Find-Step @(Get-TestSteps -Root $root -Sandbox $true -Filter $names) 'core').Command $all) -join ','
    $viaVstest = (Select-ByFilter (Find-Step @(Get-TestSteps -Root $root -Filter $names) 'core').Command[-1] $all) -join ','
    Check "sandbox filter: $names selects what the VSTest filter selects" $viaXunit $viaVstest
}
Check 'sandbox filter: a name gives N, *.N, *.N.* and, dotted, N.*' ((ConvertTo-XunitMethodFilters @('A.B(x: 1)', 'C')) -join ' ') 'A.B *.A.B *.A.B.* A.B.* C *.C *.C.*'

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
foreach ($name in 'YAWBLE_TEST_RUN_DIR', 'YAWBLE_TEST_RUN_SUITE', 'YAWBLE_TEST_RUN_BY', 'YAWBLE_TEST_RUNS', 'YAWBLE_TEST_STEPS_FILE', 'YAWBLE_TEST_SELECTION_FILE', 'FAKE_MARK', 'YAWBLE_RUN_LINES_BY_CALLER') {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $null)
}
# A short name: Windows PowerShell 5.1 cannot open a path over 259 characters, and under a deep temp folder (an app's
# sandbox) a long name here puts a run folder's files past that.
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("yts-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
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
# -Redirected: test.ps1 is called inside PowerShell with its error stream redirected (`2>&1`, as a log is captured), so
# Windows PowerShell 5.1 turns each stderr line of a program it runs into an error record.
function Invoke-TestPs1([string[]]$Arguments, [switch]$Redirected) {
    $ErrorActionPreference = 'Continue'
    $mark = Join-Path $tmp ("mark-" + [guid]::NewGuid().ToString('N') + '.txt')
    $env:FAKE_MARK = $mark
    if ($Redirected) {
        $quoted = @($Arguments | ForEach-Object { "'" + ($_ -replace "'", "''") + "'" }) -join ' '
        $call = "& '" + ($testPs1 -replace "'", "''") + "' $quoted 2>&1 | ForEach-Object { `"`$_`" }; exit `$LASTEXITCODE"
        $out = @(& $poshExe -NoProfile -Command $call 2>&1 | ForEach-Object { "$_" })
    } else {
        $out = @(& $poshExe -NoProfile -File $testPs1 @Arguments 2>&1 | ForEach-Object { "$_" })
    }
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

    # The run-report lines: progress, a step line per step, the result; the old lines stay as they were, in place.
    $outLines = @($r.Out -split "`n")
    Check 'run-report lines: progress, steps and the result, in order' (@($outLines | Where-Object { $_ -like '::yawble *' }) -join ' / ') ('::yawble progress 0/4 steps / ::yawble step one / ::yawble progress 1/4 steps / ::yawble step two / ::yawble progress 2/4 steps / ' +
        '::yawble step three / ::yawble progress 3/4 steps / ::yawble step four / ::yawble progress 4/4 steps / ::yawble result failed')
    $headingAt = [array]::IndexOf($outLines, '== two ==')
    Check 'run-report lines: the blank line and the heading stay together, after the step line' "$($outLines[$headingAt - 1] -eq '') $($outLines[$headingAt - 2])" 'True ::yawble step two'
    $nonEmpty = @($outLines | Where-Object { $_.Trim() })
    Check 'run-report lines: the exit codes stay the last line, the run folder before it' "$($nonEmpty[-1]) | $($nonEmpty[-2] -like 'Run folder: *') | $($nonEmpty[-3])" 'Steps (exit codes): one 0, two 3, three 5, four 0 | True | ::yawble result failed'
    Check 'run-report lines: the old lines without them are as before' (@($outLines | Where-Object { $_ -like '== * ==' -or $_ -like 'fake *' }) -join ',') '== one ==,fake one,== two ==,fake two,== three ==,fake three,== four ==,fake four'

    # A failing step whose results name tests: a failure line each, and the counts on the result line.
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs-report'
    $testsStep = { param([string]$Name, [int]$Code)
        @{ Name = $Name; Dir = $tmp; Parse = 'none'; Command = @('node', '-e', ("const fs=require('fs'),p=require('path');const s=process.env.YAWBLE_TEST_RUN_SUITE;" +
            "const w=(o,n)=>fs.appendFileSync(p.join(process.env.YAWBLE_TEST_RUN_DIR,'events.jsonl'),JSON.stringify({t:new Date().toISOString(),suite:s,type:'test-end',class:'Y.C',name:n,outcome:o,ms:1})+'\n');" +
            "w('passed','Y.C.Ok');w('failed','Y.C.Bad1');w('failed','Y.C.Bad2');w('skipped','Y.C.Skip');fs.appendFileSync(process.env.FAKE_MARK,'$Name,');process.exit($Code)")) } }
    Set-FakeTable @((& $testsStep 'unit' 1), (New-FakeStep 'lint' 0))
    $r = Invoke-TestPs1 @()
    Check 'run-report lines: failures and counts' (@($r.Out -split "`n" | Where-Object { $_ -like '::yawble *' }) -join ' / ') ('::yawble progress 0/2 steps / ::yawble step unit / ::yawble failure Y.C.Bad1 / ::yawble failure Y.C.Bad2 / ::yawble progress 1/2 steps / ' +
        '::yawble step lint / ::yawble progress 2/2 steps / ::yawble result failed 1 passed, 2 failed, 1 skipped')
    $env:YAWBLE_RUN_LINES_BY_CALLER = '1'
    $r = Invoke-TestPs1 @()
    $env:YAWBLE_RUN_LINES_BY_CALLER = $null
    Check 'run-report lines: none when the caller reports the run' "$(@($r.Out -split "`n" | Where-Object { $_ -like '::yawble*' }).Count) $($r.Ran)" '0 unit,lint'
    # A core-style step (Parse mtp) whose output is the Microsoft Testing Platform's detailed result lines, 3 failures
    # among them: the recorder reads the lines from the output itself, so each failed test gets a failure line and the
    # result line carries the counts.
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs-mtp'
    $mtpText = "passed Y.Core.Tests.A.Ok1 (5ms)`n  from x.dll (net10.0|x64)`nfailed Y.Core.Tests.A.Bad1 (7s 119ms)`n  from x.dll (net10.0|x64)`n  Assert failed`n" +
        "passed Y.Core.Tests.B.Ok2 (1ms)`nfailed Y.Core.Tests.B.Bad2 (3s 611ms)`n  boom`nskipped Y.Core.Tests.B.Skip1`n  not here`n" +
        "failed Y.Core.Tests.C.Bad3 (2s 525ms)`n  boom`nTest run summary: Failed!`n  total: 6`n"
    $mtpFile = Join-Path $tmp 'mtp-output.txt'
    [IO.File]::WriteAllText($mtpFile, $mtpText)
    $mtpStep = @{ Name = 'core'; Dir = $tmp; Parse = 'mtp'; Command = @('node', '-e', "process.stdout.write(require('fs').readFileSync(process.argv[1],'utf8')); process.exit(2)", $mtpFile) }
    Set-FakeTable @($mtpStep)
    $r = Invoke-TestPs1 @()
    Check 'core mtp output, 3 failures: exit code' $r.Code 2
    Check 'core mtp output, 3 failures: a failure line each, and the counts' (@($r.Out -split "`n" | Where-Object { $_ -like '::yawble *' }) -join ' / ') ('::yawble progress 0/1 steps / ::yawble step core / ' +
        '::yawble failure Y.Core.Tests.A.Bad1 / ::yawble failure Y.Core.Tests.B.Bad2 / ::yawble failure Y.Core.Tests.C.Bad3 / ::yawble progress 1/1 steps / ::yawble result failed 2 passed, 3 failed, 1 skipped')
    # A step that writes to stderr (a test's log line, a Vite warning) is judged by its exit code alone, never "could
    # not start"; so are a preparation and a package install that write to stderr.
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs-stderr'
    $stderrStep = { param([string]$Name, [int]$Code)
        @{ Name = $Name; Dir = $tmp; Parse = 'none'; Command = @('node', '-e', "require('fs').appendFileSync(process.env.FAKE_MARK, '$Name,'); console.error('warn from $Name'); console.log('fake $Name'); process.exit($Code)") } }
    Set-FakeTable @((& $stderrStep 'noisy-ok' 0), (& $stderrStep 'noisy-bad' 4), (New-FakeStep 'after' 0))
    $r = Invoke-TestPs1 @() -Redirected
    Check 'stderr step: never "could not start"' ($r.Out -match 'could not start') 'False'
    Check 'stderr step: every step runs, the exit code is the failing one''s' "$($r.Code) $($r.Ran)" '4 noisy-ok,noisy-bad,after'
    Check 'stderr step: the stderr line and the output pass through' ($r.Out -match 'warn from noisy-ok' -and $r.Out -match 'fake noisy-ok' -and $r.Out -match 'fake noisy-bad') 'True'
    Check 'stderr step: the summary has each step''s own exit code' @($r.Out -split "`r?`n" | Where-Object { $_.Trim() })[-1] 'Steps (exit codes): noisy-ok 0, noisy-bad 4, after 0'
    $runs = @(Get-RunFolders $env:YAWBLE_TEST_RUNS)
    if ($runs.Count -eq 1) {
        $ends = @(Get-Content -LiteralPath (Join-Path $runs[0] 'events.jsonl') | ConvertFrom-Json | Where-Object { $_.type -eq 'suite-end' } | ForEach-Object { "$($_.suite)=$($_.exitCode)" })
        Check 'stderr step: recorded passed (0) and failed (4)' ($ends -join ',') 'noisy-ok=0,noisy-bad=4,after=0'
    } else {
        Check 'stderr step: one run folder' $runs.Count 1
    }
    $noisyPrep = { param([int]$Code) @{ Label = 'core'; Dir = $tmp; Command = @('node', '-e', "console.error('prep warning'); process.exit($Code)") } }
    $prepped = { param([string]$Name, [int]$PrepCode) $s = New-FakeStep $Name 0; $s.Prepare = @(& $noisyPrep $PrepCode); $s }
    Set-FakeTable @((& $prepped 'prep-ok' 0), (& $prepped 'prep-bad' 6))
    $r = Invoke-TestPs1 @() -Redirected
    Check 'stderr preparation: exit 0 runs the step, exit 6 fails it with that code' "$($r.Code) $($r.Ran) $($r.Out -match 'could not start')" '6 prep-ok False'
    Check 'stderr preparation: the build-failed line names the code' ($r.Out -match 'The core build failed \(exit code 6\); the prep-bad step fails with it') 'True'
    Set-FakeTable @((New-FakeStep 'one' 0), (New-FakeStep 'two' 3), (New-FakeStep 'three' 5), (New-FakeStep 'four' 0))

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

    # -Changed: the selection (a fake one in $env:YAWBLE_TEST_SELECTION_FILE) picks the classes and the shell files.
    # The fake core step prints its arguments; the fake shell step is named shell and prints its own.
    function New-ArgStep([string]$Name) {
        return @{ Name = $Name; Dir = $tmp; Parse = 'none'; Command = @('node', '-e', "require('fs').appendFileSync(process.env.FAKE_MARK, '$Name,'); console.log('args ${Name}:' + process.argv.slice(1).join(' ')); process.exit(0)", '--') }
    }
    function Set-FakeSelection($Selection) {
        $file = Join-Path $tmp 'selection.json'
        ConvertTo-Json -InputObject $Selection -Depth 6 | Set-Content -LiteralPath $file -Encoding ASCII
        $env:YAWBLE_TEST_SELECTION_FILE = $file
    }
    Set-FakeTable @((New-ArgStep 'core'), (New-ArgStep 'shell'), (New-FakeStep 'lint' 0))
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs-changed'
    $r = Invoke-TestPs1 @('-Changed', '-Filter', 'A.B')
    Check '-Changed with -Filter: exit 2, nothing runs' "$($r.Code) [$($r.Ran)]" '2 []'
    Check '-Changed with -Filter: says why' ($r.Out -match [regex]::Escape('test.ps1: -Changed and -Filter are separate: choose one.')) 'True'
    Check '-Changed with -Filter: no run folder' (@(Get-RunFolders $env:YAWBLE_TEST_RUNS).Count) 0

    $sel = @{ base = 'abcdef0123456789'; mapCommit = '1234567890abcdef'; mapClasses = 700; mapDate = '2026-12-01'; all = $false
        why = @(); classes = @(@{ cls = 'Y.A.OneTests'; why = 'Src/One.cs' }, @{ cls = 'Y.A.TwoTests'; why = 'always' })
        stale = $true; staleText = 'The map is old: rebuild it.'; unknown = @(); shellFiles = @('package.json') }
    Set-FakeSelection $sel
    $r = Invoke-TestPs1 @('-Changed')
    Check '-Changed: the core step gets the classes, the shell step the existing files' ($r.Out -match 'args core:--filter-class Y.A.OneTests --filter-class Y.A.TwoTests' -and $r.Out -match 'args shell:related package.json') 'True'
    Check '-Changed: every other step still runs' $r.Ran 'core,shell,lint'
    Check '-Changed: the summary line and each why' ($r.Out -match 'selected 2 classes of 700 \(map 12345678 from 2026-12-01\)' -and $r.Out -match 'Y.A.OneTests  Src/One.cs') 'True'
    Check '-Changed: a stale map prints its staleText' ($r.Out -match 'The map is old: rebuild it\.') 'True'
    $runs = @(Get-RunFolders $env:YAWBLE_TEST_RUNS)
    Check '-Changed: one run folder' $runs.Count 1
    if ($runs.Count -eq 1) {
        $run = Get-Content -Raw -LiteralPath (Join-Path $runs[0] 'run.json') | ConvertFrom-Json
        Check '-Changed: run.json filter is changed:<base8>' $run.filter 'changed:abcdef01'
        $written = Get-Content -Raw -LiteralPath (Join-Path $runs[0] 'selection.json') | ConvertFrom-Json
        Check '-Changed: selection.json is in the run folder' "$($written.base)|$(@($written.classes).Count)" 'abcdef0123456789|2'
    }

    # The base line prints before the class list: from the CLI's baseLine, or built from its fields.
    $withBase = $sel.Clone()
    $withBase.baseFrom = 'bundle main'; $withBase.baseCommits = 4; $withBase.changedFiles = 9
    $withBase.baseLine = 'base abcdef01 (bundle main): 4 commits, 9 changed files'
    Set-FakeSelection $withBase
    $r = Invoke-TestPs1 @('-Changed', '-Only', 'core')
    $outLines = @($r.Out -split "`r?`n")
    $baseAt = [array]::IndexOf($outLines, 'base abcdef01 (bundle main): 4 commits, 9 changed files')
    $selectedAt = [array]::IndexOf($outLines, @($outLines | Where-Object { $_ -like 'selected 2 classes*' })[0])
    Check '-Changed: the base line prints, before the class list' ($baseAt -ge 0 -and $baseAt -lt $selectedAt) 'True'
    $withBase.Remove('baseLine')
    Set-FakeSelection $withBase
    $r = Invoke-TestPs1 @('-Changed', '-Only', 'core')
    Check '-Changed: without baseLine the line is built from its fields' ($r.Out -match 'base abcdef01 \(bundle main\): 4 commits, 9 changed files') 'True'
    Set-FakeSelection $sel

    # -Changed -Only applies the selection to the chosen steps.
    $r = Invoke-TestPs1 @('-Changed', '-Only', 'core')
    Check '-Changed with -Only: only that step runs, with the classes' "$($r.Ran) $($r.Out -match 'args core:--filter-class Y.A.OneTests')" 'core True'

    # No changed shell files: the shell step is left out and the summary says so.
    $sel.shellFiles = @()
    Set-FakeSelection $sel
    $r = Invoke-TestPs1 @('-Changed')
    Check 'no changed shell files: the shell step is left out' $r.Ran 'core,lint'
    Check 'no changed shell files: the summary says so' ($r.Out -match 'shell: no changed shell files') 'True'

    # A listed shell file that is not on disk: the whole shell step runs (vitest related cannot follow it).
    $sel.shellFiles = @('src/deleted-file.ts')
    Set-FakeSelection $sel
    $r = Invoke-TestPs1 @('-Changed')
    Check 'a listed shell file not on disk: the whole shell step runs' ($r.Ran -eq 'core,shell,lint' -and $r.Out -match 'args shell:\s*\r?\n') 'True'
    Check 'a listed shell file not on disk: says so' ($r.Out -match 'shell: a changed shell file is not on disk; the whole shell step runs') 'True'

    # shellAll (a shell configuration change): the whole shell step runs and the reason prints.
    $sel.shellFiles = @()
    $sel.shellAll = $true
    $sel.shellWhy = @('shell configuration changed: shell/vite.config.mts')
    Set-FakeSelection $sel
    $r = Invoke-TestPs1 @('-Changed')
    Check 'shellAll: the whole shell step runs' ($r.Ran -eq 'core,shell,lint' -and $r.Out -match 'args shell:\s*\r?\n' -and $r.Out -notmatch 'args shell:related') 'True'
    Check 'shellAll: the reason prints' ($r.Out -match 'shell all  shell configuration changed: shell/vite\.config\.mts') 'True'
    $sel.shellAll = $false
    $sel.shellWhy = @()

    # all: true runs every step unfiltered and records (all).
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs-changed-all'
    Set-FakeSelection @{ base = 'abcdef0123456789'; mapCommit = $null; all = $true; why = @('map missing'); classes = @(); stale = $false; staleText = ''; unknown = @(); shellFiles = @() }
    $r = Invoke-TestPs1 @('-Changed')
    Check 'all: every step runs, none filtered' ($r.Ran -eq 'core,shell,lint' -and $r.Out -match 'args core:\s' -and $r.Out -match 'args shell:\s') 'True'
    Check 'all: the why lines print' ($r.Out -match 'all  map missing') 'True'
    $runs = @(Get-RunFolders $env:YAWBLE_TEST_RUNS)
    $run = if ($runs.Count -eq 1) { Get-Content -Raw -LiteralPath (Join-Path $runs[0] 'run.json') | ConvertFrom-Json } else { $null }
    Check 'all: run.json filter records (all)' $run.filter 'changed:abcdef01 (all)'
    Check 'all, no map: the summary says map missing' ($r.Out -match 'selected all core tests \(map missing\)') 'True'
    Set-FakeSelection @{ base = 'abcdef0123456789'; mapCommit = $null; all = $false; why = @(); classes = @(@{ cls = 'Y.A.OneTests'; why = 'x' }); stale = $false; staleText = ''; unknown = @(); shellFiles = @() }
    $r = Invoke-TestPs1 @('-Changed', '-Only', 'core')
    Check 'no map: the summary is "selected N classes (map missing)"' ($r.Out -match 'selected 1 classes \(map missing\)') 'True'

    # The e2e step under -Changed: the selection's e2e part skips it, narrows it to the changed specs, or leaves it whole.
    Set-FakeTable @((New-ArgStep 'core'), (New-ArgStep 'e2e'), (New-FakeStep 'lint' 0))
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs-e2e'
    $e2eBase = @{ base = 'abcdef0123456789'; mapCommit = $null; all = $false; why = @(); classes = @(@{ cls = 'Y.A.OneTests'; why = 'x' }); stale = $false; staleText = ''; unknown = @(); shellFiles = @() }
    function Get-LastSelectionJson { $f = @(Get-RunFolders $env:YAWBLE_TEST_RUNS | Sort-Object { (Get-Item $_).CreationTime })[-1]; Get-Content -Raw -LiteralPath (Join-Path $f 'selection.json') | ConvertFrom-Json }

    Set-FakeSelection ($e2eBase + @{ e2e = @{ mode = 'skip'; specs = @(); why = @('no changed file the e2e specs depend on') } })
    $r = Invoke-TestPs1 @('-Changed')
    Check 'e2e skip: the step is left out' $r.Ran 'core,lint'
    Check 'e2e skip: the log says why' ($r.Out -match 'e2e skip  no changed file the e2e specs depend on' -and $r.Out -match 'e2e: skipped') 'True'
    Check 'e2e skip: selection.json carries the reason' (Get-LastSelectionJson).e2e.why[0] 'no changed file the e2e specs depend on'
    $r = Invoke-TestPs1 @('-Changed', '-Only', 'e2e')
    Check 'e2e skip with -Only e2e: nothing runs' "$($r.Code) [$($r.Ran)]" '0 []'

    Set-FakeSelection ($e2eBase + @{ e2e = @{ mode = 'specs'; specs = @('package.json', 'package-lock.json'); why = @('only e2e spec files changed: 2 spec(s)') } })
    $r = Invoke-TestPs1 @('-Changed')
    Check 'e2e specs: the step runs with just those specs' ($r.Ran -eq 'core,e2e,lint' -and $r.Out -match 'args e2e:package.json package-lock.json') 'True'
    Check 'e2e specs: the log says what and why' ($r.Out -match 'e2e specs  only e2e spec files changed' -and $r.Out -match 'e2e spec  package.json') 'True'

    # Under -Changed e2e never runs every spec: that is for release (or -Only e2e without -Changed).
    Set-FakeSelection ($e2eBase + @{ e2e = @{ mode = 'specs'; specs = @('tests/e2e/not-on-disk.spec.ts'); why = @('only e2e spec files changed: 1 spec(s)') } })
    $r = Invoke-TestPs1 @('-Changed')
    Check 'e2e spec not on disk: the step is skipped, not run whole' ($r.Ran -eq 'core,lint' -and $r.Out -match 'e2e skip  .*a changed e2e spec is not on disk: tests/e2e/not-on-disk\.spec\.ts') 'True'
    Check 'e2e spec not on disk: selection.json says skip' (Get-LastSelectionJson).e2e.mode 'skip'
    Set-FakeSelection ($e2eBase + @{ e2e = @{ mode = 'specs'; specs = @('package.json', 'tests/e2e/not-on-disk.spec.ts'); why = @('only e2e spec files changed: 2 spec(s)') } })
    $r = Invoke-TestPs1 @('-Changed')
    Check 'e2e specs, one not on disk: the others run' ($r.Ran -eq 'core,e2e,lint' -and $r.Out -match 'args e2e:package.json\s*\r?\n' -and $r.Out -match 'a changed e2e spec is not on disk: tests/e2e/not-on-disk\.spec\.ts') 'True'
    Check 'e2e specs, one not on disk: selection.json lists what ran' (@((Get-LastSelectionJson).e2e.specs) -join ',') 'package.json'

    Set-FakeSelection ($e2eBase + @{ e2e = @{ mode = 'skip'; specs = @(); why = @('shell app code changed: shell/src/a.ts; the e2e specs run only with -Only e2e or a full run') } })
    $r = Invoke-TestPs1 @('-Changed')
    Check 'e2e skip for shell app code: skipped, the reason says the specs run only with -Only e2e or a full run' ($r.Ran -eq 'core,lint' -and $r.Out -match 'e2e skip  shell app code changed: shell/src/a\.ts; the e2e specs run only with -Only e2e or a full run' -and $r.Out -match 'e2e: skipped') 'True'

    Set-FakeSelection ($e2eBase + @{ e2e = @{ mode = 'all'; specs = @(); why = @('shell app code changed: shell/src/a.ts') } })
    $r = Invoke-TestPs1 @('-Changed')
    Check "an old selection's e2e all: skipped under -Changed" ($r.Ran -eq 'core,lint' -and $r.Out -match "e2e skip  the selection's e2e mode 'all' is not run under -Changed; the e2e specs run only with -Only e2e or a full run") 'True'

    Set-FakeSelection $e2eBase
    $r = Invoke-TestPs1 @('-Changed')
    Check 'no e2e part in the selection: skipped, the specs run only with -Only e2e or a full run' ($r.Ran -eq 'core,lint' -and $r.Out -match 'e2e skip  the selection has no e2e part; the e2e specs run only with -Only e2e or a full run') 'True'
    Set-FakeSelection ($e2eBase + @{ e2e = @{ mode = 'maybe'; specs = @('package.json'); why = @() } })
    $r = Invoke-TestPs1 @('-Changed')
    Check 'an unknown e2e mode: skipped' ($r.Ran -eq 'core,lint' -and $r.Out -notmatch 'args e2e:') 'True'

    # Without -Changed the e2e step is untouched, whatever a selection file holds.
    $r = Invoke-TestPs1 @('-Only', 'e2e')
    Check 'no -Changed, -Only e2e: the step runs whole' ($r.Ran -eq 'e2e' -and $r.Out -match 'args e2e:\s*\r?\n') 'True'
    $env:YAWBLE_TEST_SELECTION_FILE = $null
    Set-FakeTable @((New-ArgStep 'core'), (New-ArgStep 'e2e'), (New-FakeStep 'lint' 0))
    $r = Invoke-TestPs1 @()
    Check 'a full run: e2e runs whole' ($r.Ran -eq 'core,e2e,lint' -and $r.Out -match 'args e2e:\s*\r?\n') 'True'
    Set-FakeTable @((New-ArgStep 'core'), (New-ArgStep 'shell'), (New-FakeStep 'lint' 0))

    # The CLI fails (git exit 3): a fake result stands in for it; exit 2, nothing runs.
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs-changed-fail'
    Set-FakeSelection @{ exitCode = 3; stdout = "git failed: fatal: bad revision`n" }
    $r = Invoke-TestPs1 @('-Changed', '-Base', 'no-such-ref-for-test')
    Check 'a CLI failure: exit 2 and nothing runs' "$($r.Code) [$($r.Ran)]" '2 []'
    Check 'a CLI failure: the message is printed' ($r.Out -match 'test\.ps1: git failed: fatal: bad revision') 'True'
    $env:YAWBLE_TEST_SELECTION_FILE = $null
    Check 'a CLI failure: no run folder' (@(Get-RunFolders $env:YAWBLE_TEST_RUNS).Count) 0
    Set-FakeTable @((New-FakeStep 'one' 0), (New-FakeStep 'two' 3), (New-FakeStep 'three' 5), (New-FakeStep 'four' 0))

    # The recorder cannot start a run (its root is a file): the steps still run, unrecorded, with their exit codes.
    $blocker = Join-Path $tmp 'runs-blocked'
    Set-Content -LiteralPath $blocker -Value 'not a folder'
    $env:YAWBLE_TEST_RUNS = $blocker
    $r = Invoke-TestPs1 @()
    Check 'no run folder: every step still runs' $r.Ran 'one,two,three,four'
    Check 'no run folder: the first failure is the exit code' $r.Code 3
    Check 'no run folder: the recorder says so once' ([regex]::Matches($r.Out, 'test-run: recording stopped').Count) 1

    # A step's Needs: npm ci runs when node_modules is missing, has no .package-lock.json, or differs from the lock; not when current.
    # A fake npm.cmd first on PATH records its calls, so nothing touches the network.
    $fakeBin = Join-Path $tmp 'fakebin'
    New-Item -ItemType Directory -Path $fakeBin | Out-Null
    Set-Content -LiteralPath (Join-Path $fakeBin 'npm.cmd') -Encoding ASCII -Value '@echo npm %* >> "%FAKE_NPM_LOG%"'
    $savedPath = $env:PATH
    $env:PATH = "$fakeBin;$env:PATH"
    $pkg = Join-Path $tmp 'pkg'
    function Set-FakeLocks([string]$LockVersion, [string]$InstalledVersion, [switch]$NoHidden, [switch]$NoModules) {
        Remove-Item -LiteralPath $pkg -Recurse -Force -ErrorAction SilentlyContinue
        New-Item -ItemType Directory -Path $pkg | Out-Null
        $lockJson = '{"lockfileVersion":3,"packages":{"":{"name":"p"},"node_modules/a":{"version":"' + $LockVersion + '"},"node_modules/fsevents":{"version":"1.0.0","optional":true,"os":["darwin"]}}}'
        Set-Content -LiteralPath (Join-Path $pkg 'package-lock.json') -Encoding ASCII -Value $lockJson
        if ($NoModules) { return }
        New-Item -ItemType Directory -Path (Join-Path $pkg 'node_modules') | Out-Null
        if (-not $NoHidden) {
            Set-Content -LiteralPath (Join-Path $pkg 'node_modules/.package-lock.json') -Encoding ASCII -Value ('{"packages":{"node_modules/a":{"version":"' + $InstalledVersion + '"}}}')
        }
    }
    function Get-NpmCalls() { $log = Join-Path $tmp 'npm.log'; if (Test-Path -LiteralPath $log) { return (Get-Content -LiteralPath $log) -join '|' }; return '' }
    $needStep = New-FakeStep 'needy' 0
    $needStep.Needs = @($pkg)
    Set-FakeTable @($needStep)
    $env:YAWBLE_TEST_RUNS = Join-Path $tmp 'runs-needs'
    $env:FAKE_NPM_LOG = Join-Path $tmp 'npm.log'
    foreach ($case in @(
            @{ Name = 'node_modules missing'; Lock = @('1.0.0', '1.0.0', $false, $true); Ci = $true; Why = 'node_modules is missing' },
            @{ Name = 'node_modules current'; Lock = @('1.0.0', '1.0.0', $false, $false); Ci = $false; Why = '' },
            @{ Name = 'lock names another version'; Lock = @('2.0.0', '1.0.0', $false, $false); Ci = $true; Why = 'node_modules/a is 1.0.0, the lock has 2.0.0' },
            @{ Name = 'no .package-lock.json'; Lock = @('1.0.0', '1.0.0', $true, $false); Ci = $true; Why = 'it has no .package-lock.json' }
        )) {
        Remove-Item -LiteralPath $env:FAKE_NPM_LOG -ErrorAction SilentlyContinue
        Set-FakeLocks -LockVersion $case.Lock[0] -InstalledVersion $case.Lock[1] -NoHidden:$case.Lock[2] -NoModules:$case.Lock[3]
        $r = Invoke-TestPs1 @()
        $expectCalls = if ($case.Ci) { 'npm ci --no-audit --no-fund ' } else { '' }
        Check "needs, $($case.Name): npm ci or not" ((Get-NpmCalls).Trim()) $expectCalls.Trim()
        Check "needs, $($case.Name): the log says why" ($r.Out -match ('npm ci in ' + [regex]::Escape($pkg) + ' \(.*' + [regex]::Escape($case.Why))) "$($case.Ci)"
        Check "needs, $($case.Name): the step runs" $r.Ran 'needy'
    }
    $env:PATH = $savedPath
    $env:FAKE_NPM_LOG = $null
} finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

$env:IS_SANDBOX = $savedIsSandbox
Write-Host ''
Write-Host "$passed passed, $failures failed"
if ($failures -gt 0) { exit 1 }
exit 0
