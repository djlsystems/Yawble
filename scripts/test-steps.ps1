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
function Get-TestSteps {
    param([string]$Root, [string]$RunDir, [string]$Filter, [bool]$NoBuild = $true, [string[]]$Classes, [string[]]$ShellFiles, [bool]$ShellBuilt = $true, [string[]]$E2eSpecs)
    $e2eSpecList = @($E2eSpecs | Where-Object { $_ })
    $classNames = @($Classes | Where-Object { $_ })
    $shellFileList = @($ShellFiles | Where-Object { $_ })
    if ($classNames.Count -gt 0 -and $Filter) { throw '-Filter and -Classes are separate: choose one.' }
    $noBuildFlag = if ($NoBuild) { @('--no-build') } else { @() }
    $trx = if ($RunDir) { @('--report-trx', '--results-directory', (Join-Path $RunDir 'trx')) } else { @() }
    $dotnetTest = {
        param([string]$Project)
        @('dotnet', 'test', '--project', $Project, '-c', 'Debug') + $noBuildFlag +
            @('--output', 'detailed', '--no-ansi', '--no-progress') + $trx + @('--hangdump', '--hangdump-timeout', '10m')
    }
    $coreCommand = & $dotnetTest 'core/tests/Yawble.Core.Tests'
    $names = @(Split-TestNames $Filter)
    if ($names.Count -gt 0) {
        $coreCommand += @('--filter', (ConvertTo-TestFilter $names))
    }
    foreach ($class in $classNames) { $coreCommand += @('--filter-class', $class) }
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
        @{ Name = 'build'; Dir = $Root; Parse = 'none'; Command = @('dotnet', 'build', 'Yawble.slnx', '-c', 'Debug') },
        @{ Name = 'core'; Dir = $Root; Parse = 'mtp'; Command = $coreCommand },
        @{ Name = 'bridge'; Dir = $Root; Parse = 'mtp'; Command = (& $dotnetTest 'bridge/tests/Yawble.Bridge.Tests') },
        @{ Name = 'codebrowser-dotnet'; Dir = $Root; Parse = 'mtp'; Command = (& $dotnetTest 'core/tests/Yawble.CodeBrowser.Tests') },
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
                'packaging/tests/windows-signing.test.mjs') },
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
        @{ Name = 'e2e'; Dir = $shell; Parse = 'playwright'; Needs = @($shell)
            Prepare = @(
                $(if (-not $NoBuild) { @{ Label = 'core'; Dir = $Root; Command = @('dotnet', 'build', 'core/src/Yawble.Core', '-c', 'Debug') } })
                $(if (-not $ShellBuilt) { @{ Label = 'shell'; Dir = $shell; Command = @('npm', 'run', 'build') } })
            ) | Where-Object { $_ }
            Command = @('npx', 'playwright', 'test', "--reporter=list,$(Join-Path $Root 'scripts/test-run/playwright-reporter.mjs')") + $e2eSpecList }
    )
    foreach ($s in $table) {
        if (-not $s.ContainsKey('Needs')) { $s.Needs = @() }
        if (-not $s.ContainsKey('Prepare')) { $s.Prepare = $null }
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

# What test-run.mjs suite is told to parse: vitest and Playwright steps carry their own reporter, so the recorder
# reads nothing from them.
function Get-RecorderParse {
    param([string]$Parse)
    if ($Parse -eq 'vitest' -or $Parse -eq 'playwright' -or -not $Parse) { return 'none' }
    return $Parse
}
