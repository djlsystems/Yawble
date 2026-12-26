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
# On Windows, with the core step chosen (-Only core, or every step), the worktree gets the sandbox's wxc-exec.exe before
# test.ps1 starts: .toolchain is not in git, and without that file every real Windows sandbox test skips. Version and
# sha256 are the ones the tested commit pins (its sandbox.lock.json). This checkout's .toolchain copy is used when both
# match; otherwise the commit's own toolchain\fetch-wxc-exec.mjs fetches it into the worktree, for 5 minutes at most.
# This checkout's .toolchain is only read. When the file cannot be had, or it is there and the sandbox still refuses to
# start (the first such skip reason in test.ps1's output), the run goes on with its exit code unchanged and one line
# says that the real Windows sandbox tests are skipped and why, repeated as `::yawble summary <text>`. No `::yawble`
# line is added here when YAWBLE_RUN_LINES_BY_CALLER is 1.
# YAWBLE_TEST_REF_NPM_CI (for scripts/tests/test-ref.tests.ps1 only): a node script that runs in place of npm ci.
# YAWBLE_TEST_REF_FETCH_SECONDS (for the same tests only): the time limit of the wxc-exec.exe fetch, in seconds.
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

# One plain line, and the same text as the run report's summary (docs/host-run-reporting.md: the last summary wins).
function Write-SandboxNotice([string]$Text) {
    $flat = ($Text -replace '\s+', ' ').Trim()
    if ($flat.Length -gt 480) { $flat = $flat.Substring(0, 477) + '...' }
    Write-Host $flat
    if ($env:YAWBLE_RUN_LINES_BY_CALLER -ne '1') { Write-Host "::yawble summary $flat" }
}

function Get-Sha256([string]$Path) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $stream = [IO.File]::OpenRead($Path)
        try { return ([BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-', '').ToLowerInvariant() } finally { $stream.Dispose() }
    } finally { $sha.Dispose() }
}

# Runs the commit's own fetch script for one platform; returns '' when it exits 0, else why not. Its output is read
# through .NET, not PowerShell: with this script's output redirected, Windows PowerShell 5.1 makes a program's stderr
# line an error record, which 'Stop' throws.
function Invoke-WxcExecFetch([string]$Tree, [string]$Rid) {
    $node = Get-Command node -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $node) { return 'it could not be fetched: node was not found' }
    $seconds = 0
    if (-not [int]::TryParse("$env:YAWBLE_TEST_REF_FETCH_SECONDS", [ref]$seconds) -or $seconds -le 0) { $seconds = 300 }
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $node.Source
    $info.Arguments = '"{0}" --platform {1}' -f (Join-Path $Tree 'toolchain\fetch-wxc-exec.mjs'), $Rid
    $info.WorkingDirectory = $Tree
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($info)
    $done = $false
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $done = $process.WaitForExit($seconds * 1000)
        if (-not $done) { return "fetching it took longer than $seconds seconds and was stopped" }
        if ($process.ExitCode -eq 0) { return '' }
        # The line that names the fault: the script's own FAILED line or node's error (not its stack), and its cause.
        $lines = @()
        foreach ($read in $stderr, $stdout) { if ($read.Wait(5000)) { $lines += @($read.Result -split '\r?\n' | Where-Object { $_.Trim() }) } }
        $why = @($lines | Where-Object { $_ -match '^FAILED\b|^\w*Error\b.*:' }) + $lines | Select-Object -First 1
        $cause = $lines | Where-Object { $_ -match '\[cause\]: ' } | Select-Object -First 1
        if ($cause) { $why = "$why ($(($cause -replace '^.*?\[cause\]: ', '').TrimEnd(' {')))" }
        if (-not $why) { $why = 'it printed nothing' }
        return "fetching it failed (exit code $($process.ExitCode)): $("$why".Trim())"
    } finally {
        if (-not $done) {
            # Also on Ctrl+C: the fetch and anything it started end before the worktree is removed.
            $ErrorActionPreference = 'Continue'
            try { & taskkill.exe /T /F /PID $process.Id 2>&1 | Out-Null } catch { }
            try { if (-not $process.HasExited) { $process.Kill() } } catch { }
            try { $process.WaitForExit(5000) | Out-Null } catch { }
        }
        $process.Dispose()
    }
}

# Puts the wxc-exec.exe the commit in $Tree pins where its core build looks for it (.toolchain\<rid>\sandbox\<version>\),
# from $Checkout's .toolchain or by fetching it. Returns '' when it is there, else why not.
function Add-WxcExec([string]$Checkout, [string]$Tree) {
    try {
        $lockFile = Join-Path $Tree 'sandbox.lock.json'
        if (-not (Test-Path -LiteralPath $lockFile -PathType Leaf)) { return 'this commit has no sandbox.lock.json' }
        try { $lock = Get-Content -Raw -LiteralPath $lockFile | ConvertFrom-Json } catch { return "this commit's sandbox.lock.json could not be read" }
        # The same platform name as Yawble.Core.csproj uses without a RuntimeIdentifier.
        $rid = 'win-' + [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
        $version = "$($lock.release.version)"
        $pin = "$($lock.wxcExec.files.$rid.sha256)"
        if ($version -notmatch '^\w[\w.+-]*$' -or -not $pin) { return "this commit's sandbox.lock.json pins no wxc-exec.exe for $rid" }
        $relative = ".toolchain\$rid\sandbox\$version\wxc-exec.exe"
        $here = Join-Path $Checkout $relative
        $there = Join-Path $Tree $relative
        $miss = "this checkout has no wxc-exec.exe $version"
        if (Test-Path -LiteralPath $here -PathType Leaf) {
            if ((Get-Sha256 $here) -eq $pin) {
                New-Item -ItemType Directory -Force -Path (Split-Path -Parent $there) | Out-Null
                Copy-Item -LiteralPath $here -Destination $there -Force
                Write-Host "wxc-exec.exe $version ($rid) copied from this checkout's .toolchain."
                return ''
            }
            $miss = "this checkout's wxc-exec.exe $version is not the pinned file (sha256 differs)"
        }
        if (-not (Test-Path -LiteralPath (Join-Path $Tree 'toolchain\fetch-wxc-exec.mjs') -PathType Leaf)) {
            return "$miss, and this commit has no toolchain\fetch-wxc-exec.mjs"
        }
        $why = Invoke-WxcExecFetch $Tree $rid
        if ($why) { return "$miss, and $why" }
        if (-not (Test-Path -LiteralPath $there -PathType Leaf)) { return "$miss, and the fetch left no file" }
        if ((Get-Sha256 $there) -ne $pin) { return "$miss, and the fetched file is not the pinned one (sha256 differs)" }
        Write-Host "wxc-exec.exe $version ($rid) fetched: $miss."
        return ''
    } catch {
        return "wxc-exec.exe could not be put in the worktree: $($_.Exception.Message)"
    }
}

# Why the sandbox cannot start, from a skipped test's reason line, or ''. Only the texts of the core tests' own probe
# (core/tests/Yawble.Core.Tests/Launch/RealSandboxHost.cs): "the sandbox cannot run here:" alone is not enough, because
# tests written for Linux only say it on Windows too.
function Get-SandboxRefusal([string]$Line) {
    $probe = 'the sandbox refused a proxy-mode request: |the proxy-mode sandbox did not finish its probe|the probe exited -?\d+ in the proxy-mode sandbox|libmxc_ffi is not loadable: '
    if ($Line -match "^\s+(?:.*\bthe sandbox cannot run here: )?((?:$probe).*)$") { return $Matches[1] }
    return ''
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
            # Watch the output for a sandbox that refuses to start only when wxc-exec.exe is in place: without it the
            # notice has already been printed.
            # Windows is asked of .NET: a caller with a reduced environment may not pass $env:OS on.
            $watch = $false
            if ([Environment]::OSVersion.Platform -eq 'Win32NT' -and ($onlyNames.Count -eq 0 -or $onlyNames -contains 'core')) {
                $missing = Add-WxcExec $root $tree
                if ($missing) { Write-SandboxNotice "The real Windows sandbox tests will be skipped: $missing." } else { $watch = $true }
            }
            $shellExe = (Get-Process -Id $PID).Path
            $afterSkip = $false
            & $shellExe -NoProfile -ExecutionPolicy Bypass -File $script @childArgs | ForEach-Object {
                $line = "$_"
                if ($watch) {
                    # A skipped test's line, then its reason. The notice goes before the reason, so it is never the last line.
                    $refusal = if ($afterSkip) { Get-SandboxRefusal $line } else { '' }
                    if ($refusal) {
                        Write-SandboxNotice "The real Windows sandbox tests were skipped, the sandbox did not start: $refusal"
                        $watch = $false
                    }
                    $afterSkip = $line -cmatch '^skipped \S|\[SKIP\]\s*$'
                }
                Write-Host $line
            }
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
