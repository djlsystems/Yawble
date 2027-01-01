# The steps of the desktop repository's full test run, for scripts/test.ps1. Dot-source it. Nothing here runs a step;
# scripts/tests/test-steps.tests.ps1 checks the table offline. The steps and their order follow scripts/test-all.sh
# (the Mac and Linux run); a test there keeps the two in step.
# Written for Windows PowerShell 5.1 as well as PowerShell 7.
#
# A step: Name; Dir (where it runs); Parse (how its results are read: mtp = dotnet test --output detailed lines,
# vitest / playwright = the run-folder reporter on its command line, none = only its exit code); Command (program and
# arguments); Needs (package folders whose node_modules must exist first).

# The steps, in run order. -RunDir: the run folder (the .NET test steps write TRX files to <RunDir>\trx; without one
# they write none). -NoBuild $false: the build step is not in the run, so the .NET steps build for themselves.
# -Filter: test names separated by |, for the core step only: full test names, class names or namespaces.
# -ShellBuilt $false: the shell-build step is not in the run, so the e2e step builds the shell first.
# -Classes: full class names; the core step runs those classes (one --filter-class each); not with -Filter.
# -ShellFiles: paths relative to shell/; the shell step runs the tests related to them (vitest related --run).
# -E2eSpecs: spec paths relative to shell/; the e2e step runs only those (playwright test <paths>).
# -Sandbox (default: $env:IS_SANDBOX is 1, an agent's sandbox): `dotnet test` cannot reach its test host there (the
# Microsoft.Testing.Platform handshake fails: "Zero tests ran", exit 5), so the .NET test steps run the built test dll
# with xunit's own runner (dotnet exec <dll>: -class per class, -method for -Filter, -result-trx in the run folder) and
# are read by exit code only (Parse none). Without the build step they build their project first (Prepare).
# Every build here passes $SandboxBuildFlags: SourceLink reads ~\.gitconfig, which the sandbox denies.
$SandboxBuildFlags = @('-p:EnableSourceControlManagerQueries=false', '-p:EnableSourceLink=false')
function Get-TestSteps {
    param([string]$Root, [string]$RunDir, [string]$Filter, [bool]$NoBuild = $true, [string[]]$Classes, [string[]]$ShellFiles, [bool]$ShellBuilt = $true, [string[]]$E2eSpecs,
        [bool]$Sandbox = ($env:IS_SANDBOX -eq '1'))
    $e2eSpecList = @($E2eSpecs | Where-Object { $_ })
    $classNames = @($Classes | Where-Object { $_ })
    $shellFileList = @($ShellFiles | Where-Object { $_ })
    if ($classNames.Count -gt 0 -and $Filter) { throw '-Filter and -Classes are separate: choose one.' }
    $noBuildFlag = if ($NoBuild) { @('--no-build') } else { @() }
    $trx = if ($RunDir) { @('--report-trx', '--results-directory', (Join-Path $RunDir 'trx')) } else { @() }
    $names = @(Split-TestNames $Filter)
    $dotnetTest = {
        param([string]$Project, [string[]]$Selection)
        if ($Sandbox) {
            $leaf = Split-Path -Leaf $Project
            $exec = @('dotnet', 'exec', "$Project/bin/Debug/net10.0/$leaf.dll", '-noColor', '-noLogo') + $Selection
            if ($RunDir) { $exec += @('-result-trx', (Join-Path (Join-Path $RunDir 'trx') "$leaf.trx")) }
            return $exec
        }
        @('dotnet', 'test', '--project', $Project, '-c', 'Debug') + $noBuildFlag +
            @('--output', 'detailed', '--no-ansi', '--no-progress') + $trx + @('--hangdump', '--hangdump-timeout', '10m') + $Selection
    }
    $coreSelection = @()
    if ($Sandbox) {
        if ($names.Count -gt 0) { foreach ($m in @(ConvertTo-XunitMethodFilters $names)) { $coreSelection += @('-method', $m) } }
        foreach ($class in $classNames) { $coreSelection += @('-class', $class) }
    } else {
        if ($names.Count -gt 0) { $coreSelection += @('--filter', (ConvertTo-TestFilter $names)) }
        foreach ($class in $classNames) { $coreSelection += @('--filter-class', $class) }
    }
    $coreCommand = & $dotnetTest 'core/tests/Yawble.Core.Tests' $coreSelection
    $dotnetParse = if ($Sandbox) { 'none' } else { 'mtp' }
    # Sandbox, no build step: the test dll is built first (dotnet exec does not build).
    $buildFirst = {
        param([string]$Project)
        if ($Sandbox -and -not $NoBuild) { @(@{ Label = 'core'; Dir = $Root; Command = @('dotnet', 'build', $Project, '-c', 'Debug') + $SandboxBuildFlags }) } else { $null }
    }
    $gate = @('dotnet', 'run', '--project', 'core/tools/Yawble.SandboxCheck') + $noBuildFlag
    if ($env:YAWBLE_GATE_ARGS) { $gate += @('--') + @($env:YAWBLE_GATE_ARGS.Trim() -split '\s+') }

    # The PowerShell test files run in the same PowerShell edition as the caller.
    $posh = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell' }
    $poshExe = Join-Path $PSHOME "$posh.exe"
    if (-not (Test-Path -LiteralPath $poshExe)) { $poshExe = $posh }
    $psTests = @('release-functions.tests.ps1', 'test-steps.tests.ps1', 'test-ref.tests.ps1') | ForEach-Object {
        "`$global:LASTEXITCODE = 0; & '$((Join-Path $Root "scripts/tests/$_").Replace("'", "''"))'; if (`$LASTEXITCODE -ne 0) { `$failed = `$LASTEXITCODE }"
    }
    $psCommand = (@('$failed = 0') + $psTests + @('exit $failed')) -join '; '

    $vitest = @('npx', 'vitest', 'run', '--reporter=default', "--reporter=$(Join-Path $Root 'scripts/test-run/vitest-reporter.mjs')")
    $shellVitest = if ($shellFileList.Count -gt 0) {
        @('npx', 'vitest', 'related', '--run') + $shellFileList + $vitest[3..($vitest.Count - 1)]
    } else { $vitest }
    $shell = Join-Path $Root 'shell'
    $codeBrowser = Join-Path $Root 'code-browser'
    $packaging = Join-Path $Root 'packaging'

    $table = @(
        @{ Name = 'build'; Dir = $Root; Parse = 'none'; Command = @('dotnet', 'build', 'Yawble.slnx', '-c', 'Debug') + $SandboxBuildFlags },
        @{ Name = 'core'; Dir = $Root; Parse = $dotnetParse; Command = $coreCommand; Prepare = (& $buildFirst 'core/tests/Yawble.Core.Tests') },
        @{ Name = 'bridge'; Dir = $Root; Parse = $dotnetParse; Command = (& $dotnetTest 'bridge/tests/Yawble.Bridge.Tests' @()); Prepare = (& $buildFirst 'bridge/tests/Yawble.Bridge.Tests') },
        @{ Name = 'codebrowser-dotnet'; Dir = $Root; Parse = $dotnetParse; Command = (& $dotnetTest 'core/tests/Yawble.CodeBrowser.Tests' @()); Prepare = (& $buildFirst 'core/tests/Yawble.CodeBrowser.Tests') },
        @{ Name = 'sandbox-gate'; Dir = $Root; Parse = 'none'; Command = $gate },
        @{ Name = 'release-functions'; Dir = $Root; Parse = 'none'; Command = @($poshExe, '-NoProfile', '-Command', $psCommand) },
        @{ Name = 'script-tests'; Dir = $Root; Parse = 'none'; Command = @('node', '--test', '--test-concurrency=1',
                'scripts/tests/build-version-stamp.test.mjs',
                'scripts/tests/release-platform.test.mjs',
                'scripts/tests/catalog-snapshot.test.mjs',
                'scripts/tests/agent-checksums-sign.test.mjs',
                'scripts/tests/test-run-folder.test.mjs',
                'scripts/tests/test-run-parse.test.mjs',
                'scripts/tests/test-run-cli.test.mjs',
                'scripts/tests/test-coverage-map.test.mjs',
                'scripts/tests/test-coverage-select.test.mjs',
                'scripts/tests/test-coverage-cli.test.mjs',
                'scripts/tests/test-run-reporters.test.mjs',
                'packaging/tests/nsis-include.test.mjs',
                'packaging/tests/windows-signing.test.mjs',
                'packaging/tests/dotnet-runtime.test.mjs',
                'packaging/tests/mac-signatures.test.mjs',
                'packaging/tests/devtools-port.test.mjs') },
        @{ Name = 'code-browser'; Dir = $codeBrowser; Parse = 'vitest'; Command = $vitest; Needs = @($codeBrowser) },
        # Copies Electron from shell/node_modules and needs packaging's own packages (@electron/asar).
        @{ Name = 'fuses'; Dir = $packaging; Parse = 'none'; Command = @('node', '--test', 'tests/fuses.test.mjs'); Needs = @($shell, $packaging) },
        @{ Name = 'typecheck'; Dir = $shell; Parse = 'none'; Command = @('npm', 'run', 'typecheck'); Needs = @($shell) },
        @{ Name = 'lint'; Dir = $shell; Parse = 'none'; Command = @('npm', 'run', 'lint'); Needs = @($shell) },
        @{ Name = 'shell-build'; Dir = $shell; Parse = 'none'; Command = @('npm', 'run', 'build'); Needs = @($shell) },
        @{ Name = 'shell'; Dir = $shell; Parse = 'vitest'; Command = $shellVitest; Needs = @($shell) },
        # The specs start the core from core/src/Yawble.Core/bin/Debug. A run without the build step (a fresh worktree
        # of test-ref.ps1 -Only e2e) has none, so the step builds it first (Prepare); with the build step it is built.
        # The real app starts from shell/out (package.json "main"), which only the shell-build step makes: without it
        # the step runs npm run build in shell. Prepare: a list of @{ Label; Dir; Command }, run in order.
        # The run-folder reporter is added on top of the config's reporters (list, and the JSON report
        # shell/test-results/e2e-results.json), so the config's reporters keep their options.
        @{ Name = 'e2e'; Dir = $shell; Parse = 'playwright'; Needs = @($shell)
            Prepare = @(
                $(if (-not $NoBuild) { @{ Label = 'core'; Dir = $Root; Command = @('dotnet', 'build', 'core/src/Yawble.Core', '-c', 'Debug') + $SandboxBuildFlags } })
                $(if (-not $ShellBuilt) { @{ Label = 'shell'; Dir = $shell; Command = @('npm', 'run', 'build') } })
            ) | Where-Object { $_ }
            Command = @('npx', 'playwright', 'test', "--add-reporter=$(Join-Path $Root 'scripts/test-run/playwright-reporter.mjs')") + $e2eSpecList }
    )
    foreach ($s in $table) {
        if (-not $s.ContainsKey('Needs')) { $s.Needs = @() }
        if (-not $s.ContainsKey('Prepare') -or -not $s.Prepare) { $s.Prepare = $null }
        [pscustomobject]$s
    }
}

# Full test names from "a|b|c": trimmed, empty ones dropped. A | inside a name's theory arguments (within its
# parentheses or a quoted string) does not split it.
function Split-TestNames {
    param([string]$Filter)
    if (-not $Filter) { return @() }
    $names = New-Object System.Collections.Generic.List[string]
    $current = New-Object System.Text.StringBuilder
    $depth = 0
    $quoted = $false
    for ($i = 0; $i -lt $Filter.Length; $i++) {
        $c = $Filter[$i]
        if ($quoted) {
            if ($c -eq '\' -and $i + 1 -lt $Filter.Length) { [void]$current.Append($c); $i++; $c = $Filter[$i] }
            elseif ($c -eq '"') { $quoted = $false }
        } elseif ($c -eq '"') { $quoted = $true }
        elseif ($c -eq '(') { $depth++ }
        elseif ($c -eq ')' -and $depth -gt 0) { $depth-- }
        elseif ($c -eq '|' -and $depth -eq 0) {
            $names.Add($current.ToString())
            [void]$current.Clear()
            continue
        }
        [void]$current.Append($c)
    }
    $names.Add($current.ToString())
    return @($names | ForEach-Object { $_.Trim() } | Where-Object { $_ })
}

# The VSTest filter (xunit's MTP runner takes one) for test names (full test, class or namespace).
# A FullyQualifiedName holds no theory arguments, so each name is taken up to its first "(" and rows of one theory
# give one term. Characters the filter syntax reads as operators are escaped with a backslash.
#
# A name also selects everything under it, written bare or with its namespace: a class (HostTaskNamesTests or
# Ns.HostTaskNamesTests), a namespace, a method (Class.Method or Ns.Class.Method). The filter has only = (whole name),
# ~ (contains) and !~, no starts-with or ends-with, so each name N gives these terms joined by |:
#   FullyQualifiedName=N      the full test name itself
#   FullyQualifiedName~.N     N after a dot: a bare name (Class, Class.Method), or the tail of a full name
#   FullyQualifiedName~N.     only when N holds a dot: N at the start of the full name, with its children after it
# Never under-selects, and a name never matches in the middle of a segment's start (A.B does not select A.BC.X, since
# a segment must follow a dot or start the name). Over-selection that cannot be avoided: ~.N has no closing dot (a
# closing dot would miss a method, which ends the full name), so FooTests also selects FooTestsExtra's tests, and a
# dotted N may also match inside a longer segment (XA.B.Y for A.B.).
function ConvertTo-TestFilter {
    param([string[]]$Names)
    $methods = @($Names | ForEach-Object { ($_ -split '\(', 2)[0].Trim() } | Where-Object { $_ } | Select-Object -Unique)
    $terms = $methods | ForEach-Object {
        $n = $_ -replace '([()&|!=\\~])', '\$1'
        $t = "FullyQualifiedName=$n|FullyQualifiedName~.$n"
        if ($_.Contains('.')) { $t += "|FullyQualifiedName~$n." }
        $t
    }
    return ($terms -join '|')
}

# The same names as xunit -method patterns (the sandbox runner, where `dotnet test` cannot run). A -method pattern is
# matched against the full method name (Ns.Class.Method) with * at its start and/or end, and the patterns are or-ed, so
# each name N gives the same reach as ConvertTo-TestFilter: N (the method itself), *.N (a bare or tail name: Class,
# Class.Method), *.N.* (a class or namespace inside the name) and, when N holds a dot, N.* (N at the start).
function ConvertTo-XunitMethodFilters {
    param([string[]]$Names)
    $methods = @($Names | ForEach-Object { ($_ -split '\(', 2)[0].Trim() } | Where-Object { $_ } | Select-Object -Unique)
    $patterns = foreach ($n in $methods) {
        $n
        "*.$n"
        "*.$n.*"
        if ($n.Contains('.')) { "$n.*" }
    }
    return @($patterns)
}

# The steps named in -Only (names may come comma-separated in one string), in table order; every step when -Only is
# empty. An unknown name throws before anything runs.
function Select-TestSteps {
    param([object[]]$Steps, [string[]]$Only)
    $names = @($Only | ForEach-Object { "$_" -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    if ($names.Count -eq 0) { return @($Steps) }
    $known = @($Steps | ForEach-Object { $_.Name })
    $unknown = @($names | Where-Object { $known -notcontains $_ })
    if ($unknown.Count -gt 0) { throw "Unknown step: $($unknown -join ', '). The steps: $($known -join ', ')." }
    return @($Steps | Where-Object { $names -contains $_.Name })
}

# The run-report lines a host task's runner reads from the output: `::yawble <kind> <text>` (step, progress, summary,
# result, failure), one line each, added next to the output that was already there, which stays as it was. Line
# breaks in the text become spaces, so one event is always one line.
function Format-YawbleLine {
    param([string]$Kind, [string]$Text)
    $flat = ("$Text" -replace '[\r\n]+', ' ').Trim()
    if ($flat) { return "::yawble $Kind $flat" }
    return "::yawble $Kind"
}

# Whether this script prints the run-report lines: not when its caller reports the run itself (release.ps1 sets
# YAWBLE_RUN_LINES_BY_CALLER to 1 around its own test.ps1 calls, so one run report has one set of steps and results).
function Test-YawbleLinesOn {
    return $env:YAWBLE_RUN_LINES_BY_CALLER -ne '1'
}

# The result line: `::yawble result passed|failed`, with `<p> passed, <f> failed, <s> skipped` when counts are known
# ($Counts: a hashtable of passed, failed, skipped, or $null).
function Format-YawbleResult {
    param([int]$ExitCode, [object]$Counts)
    $outcome = if ($ExitCode -eq 0) { 'passed' } else { 'failed' }
    if ($null -eq $Counts) { return Format-YawbleLine 'result' $outcome }
    return Format-YawbleLine 'result' "$outcome $($Counts.passed) passed, $($Counts.failed) failed, $($Counts.skipped) skipped"
}

# The test counts of the named steps in a run folder: each step's last suite-end event (events.jsonl), added up.
# $null when there is no run folder, no events file, or no step counted a test (the counts are not known then, e.g.
# a step read by exit code only).
function Get-RunStepCounts {
    param([string]$RunDir, [string[]]$Suites)
    if (-not $RunDir) { return $null }
    $file = Join-Path $RunDir 'events.jsonl'
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { return $null }
    $last = @{}
    foreach ($line in [IO.File]::ReadAllLines($file)) {
        if ($line.IndexOf('"suite-end"') -lt 0) { continue }
        try { $e = $line | ConvertFrom-Json } catch { continue }
        if ($e.type -ne 'suite-end' -or @($Suites) -notcontains "$($e.suite)") { continue }
        $last["$($e.suite)"] = $e
    }
    $counts = @{ passed = 0; failed = 0; skipped = 0 }
    foreach ($e in $last.Values) {
        foreach ($k in 'passed', 'failed', 'skipped') {
            $n = 0
            if ([int]::TryParse("$($e.$k)", [ref]$n) -and $n -gt 0) { $counts[$k] += $n }
        }
    }
    if ($counts.passed + $counts.failed + $counts.skipped -eq 0) { return $null }
    return $counts
}

# What test-run.mjs suite is told to parse: vitest and Playwright steps carry their own reporter, so the recorder
# reads nothing from them.
function Get-RecorderParse {
    param([string]$Parse)
    if ($Parse -eq 'vitest' -or $Parse -eq 'playwright' -or -not $Parse) { return 'none' }
    return $Parse
}
