# Shared by release.ps1. Dot-source it. Every function here but Invoke-ReleaseSuites touches nothing outside its
# arguments (no git, no network), so scripts/tests/release-functions.tests.ps1 checks them offline with tags and git
# output passed in; it checks Invoke-ReleaseSuites with stand-in steps (YAWBLE_TEST_STEPS_FILE).
# Written for Windows PowerShell 5.1 as well as PowerShell 7.
# The run-report lines (Format-YawbleLine) come from test-steps.ps1.
. (Join-Path $PSScriptRoot 'test-steps.ps1')

# The next release version for a date, given the tags already on origin. A release tag is v<yyyy>.<mm>.<dd>.<N>;
# N counts that date's releases from 1. The date is taken in UTC. Accepts bare tag names or the ref names
# `git ls-remote --tags` prints, including peeled `^{}` lines. Anything else is ignored.
function Get-NextReleaseVersion {
    param([string[]]$Tags, [datetime]$Date)
    $utc = if ($Date.Kind -eq [DateTimeKind]::Local) { $Date.ToUniversalTime() } else { $Date }
    $day = $utc.ToString('yyyy.MM.dd', [Globalization.CultureInfo]::InvariantCulture)
    $highest = 0
    foreach ($tag in @($Tags)) {
        if (-not $tag) { continue }
        $name = $tag.Trim() -replace '^refs/tags/', '' -replace '\^\{\}$', ''
        $m = [regex]::Match($name, '^v(\d{4}\.\d{2}\.\d{2})\.(\d+)$')
        if ($m.Success -and $m.Groups[1].Value -eq $day) {
            $n = [int]$m.Groups[2].Value
            if ($n -gt $highest) { $highest = $n }
        }
    }
    return "$day.$($highest + 1)"
}

# The tag names among `git ls-remote --tags <remote>` lines ("<sha>`trefs/tags/<name>"), peeled lines folded in.
function Get-TagNames {
    param([string[]]$Lines)
    $names = foreach ($line in @($Lines)) {
        if (-not $line) { continue }
        $ref = ($line.Trim() -split '\s+')[-1]
        $ref -replace '^refs/tags/', '' -replace '\^\{\}$', ''
    }
    return @($names | Where-Object { $_ } | Select-Object -Unique)
}

# What a build shows, from `git describe --tags --match "v2*" --long` (empty: no release tag before HEAD), the commit
# and whether the tree has uncommitted changes. The same rule as scripts/build-version.mjs (buildVersion):
#   2026.11.12.1                   the release's own commit, clean
#   2026.11.12.1+dev.ee55691       a later commit (the last release, + the short commit)
#   0.0.0+dev.ee55691              before the first release
#   ...+dev.ee55691.dirty          uncommitted changes
#   0.0.0+dev.unknown              no commit (no git)
function Get-BuildVersion {
    param([string]$Describe, [string]$Sha, [bool]$Dirty)
    $commit = "$Sha".Trim()
    if ($commit -notmatch '^[0-9a-f]{7,40}$') { return '0.0.0+dev.unknown' }
    $short = $commit.Substring(0, 7)
    $m = [regex]::Match("$Describe".Trim(), '^v(\d{4}\.\d{2}\.\d{2}\.\d+)(?:-(\d+)-g[0-9a-f]+)?$')
    $release = if ($m.Success) { $m.Groups[1].Value } else { '0.0.0' }
    $distance = if (-not $m.Success) { -1 } elseif ($m.Groups[2].Success) { [int]$m.Groups[2].Value } else { 0 }
    if ($m.Success -and $distance -eq 0 -and -not $Dirty) { return $release }
    return "$release+dev.$short$(if ($Dirty) { '.dirty' } else { '' })"
}

# Whether a tag already exists among the names (a release never moves a tag).
function Test-TagTaken {
    param([string[]]$Names, [string]$Tag)
    return @($Names) -contains $Tag
}

# The fully qualified names of the tests a `dotnet test` (Microsoft Testing Platform) run reports as failed, from its
# output lines ("failed Namespace.Class.Method(args) (1s 035ms)"). Theory arguments are dropped, so a rerun by name
# covers every case of that method; names are unique and in report order.
function Get-FailedTestNames {
    param([string[]]$Lines)
    $names = [System.Collections.Generic.List[string]]::new()
    foreach ($line in @($Lines)) {
        if (-not $line) { continue }
        $plain = $line -replace "`e\[[0-9;]*m", ''
        $m = [regex]::Match($plain, '^\s*failed\s+([A-Za-z_][\w.]*)')
        if ($m.Success -and -not $names.Contains($m.Groups[1].Value)) { $names.Add($m.Groups[1].Value) }
    }
    return $names.ToArray()
}

# The release's suites, through scripts/test.ps1, in one run folder (by: release) that this function starts and ends:
# the build, these scripts' own tests, the core suite, the shell's typecheck and its unit tests, in that order. Each is
# its own test.ps1 call that joins the run, so the first failure stops there and throws "<What> failed (exit code N).".
# A few core tests are timing-sensitive under full load: when 1 to 3 core tests fail, they are rerun ONCE on their own,
# by name, as the step "core (rerun)" of the same run; the release goes on only if every one of them then passes, with
# a warning naming them. The failed names come from the run folder (test-run.mjs failed), else from the core output
# (the recorder could not start a run, or named none). Without a run folder the suites still run, unrecorded.
# Prints the markers the release window reads: == Release functions ==, == Core suite ==, == Shell suite ==.
# Also prints the run-report lines, each just before the marker it goes with (the markers are unchanged): `::yawble
# step build`, `release-functions`, `core`, `core (rerun)`, `shell` and `coverage map`, and `::yawble failure <test>`
# for the core tests that stop the release. Its test.ps1 calls print none of their own (YAWBLE_RUN_LINES_BY_CALLER).
# Looks in the passed-runs file (a UTF-8 JSON array of {program, commit, run, inputHash, result}) for a passed record of
# the program. Returns @{ Reason; Note }: Reason is the skip text when one matches, else empty with a Note saying why
# core runs (no file, unreadable, malformed). A record that did not pass, or of another program, is ignored.
function Find-ReusableCoreRun {
    param([string]$Program, [string]$File)
    if (-not $File) { return @{ Reason = ''; Note = 'core suite runs: no passed-runs file given (-PassedRunsFile or YAWBLE_PASSED_RUNS).' } }
    if (-not (Test-Path -LiteralPath $File -PathType Leaf)) { return @{ Reason = ''; Note = "core suite runs: the passed-runs file $File does not exist." } }
    try {
        $records = @(Get-Content -Raw -Encoding UTF8 -LiteralPath $File | ConvertFrom-Json)
    } catch {
        return @{ Reason = ''; Note = "core suite runs: the passed-runs file $File is not valid JSON." }
    }
    foreach ($r in $records) {
        if ($r -isnot [pscustomobject]) { return @{ Reason = ''; Note = "core suite runs: the passed-runs file $File is malformed." } }
    }
    $showRun = { param($v) $s = "$v"; if ($s -match '^\d+$') { $s = "T$s" }; $s }
    $hit = @($records | Where-Object { $_.program -eq $Program -and $_.result -eq 'passed' -and $_.commit -and "$($_.run)" } | Select-Object -First 1)
    if ($hit.Count -gt 0) {
        return @{ Reason = "passed in run $(& $showRun $hit[0].run) on $($hit[0].commit), inputs identical"; Note = '' }
    }
    # No pass: a "none" entry of the program says which run came last and why it does not count. An unknown result, or a
    # missing last or why, gives the plain line.
    $last = 'none, no run recorded'
    $none = @($records | Where-Object { $_.program -eq $Program -and $_.result -eq 'none' } | Select-Object -First 1)
    if ($none.Count -gt 0) {
        $l = $none[0].last
        if ($l -is [pscustomobject] -and "$($l.run)" -and "$($l.commit)") {
            $why = if ("$($none[0].why)".Trim()) { "$($none[0].why)".Trim() } else { 'no passed run' }
            $last = "$(& $showRun $l.run) on $($l.commit), $why"
        }
    }
    return @{ Reason = ''; Note = "core suite runs: no passed run on identical inputs (last: $last)" }
}
# The coverage-map step that follows the suites (it never commits). Prints one "Coverage map: ..." line saying what
# happened. -NoMapRefresh wins over everything. Core skipped (by -SkipCore or by a passed run) leaves the map as it is,
# unless -Force (-RefreshMap) asks for the rebuild. Otherwise the map is rebuilt when -Force or when it is due: 14 days
# or 100 commits old, whichever comes first (scripts/test-coverage/map.mjs, mapDue). -IsDue returns the due check's
# object (due, reason, text); -Rebuild runs the rebuild and returns its exit code. Both are scriptblocks so a test passes
# stand-ins. A rebuild that fails is a warning: the release goes on with the map as it was. Prints that line and returns nothing.
function Invoke-MapRefreshStep {
    param([bool]$CoreSkipped, [bool]$Force, [bool]$Skip, [scriptblock]$IsDue, [scriptblock]$Rebuild)
    if ($Skip) { Write-Host 'Coverage map: skipped by -NoMapRefresh; the map stays as it is.'; return }
    if ($CoreSkipped -and -not $Force) { Write-Host 'Coverage map: skipped because the core suite was skipped; the map stays as it is.'; return }
    $why = 'forced by -RefreshMap'
    if (-not $Force) {
        $d = & $IsDue
        if (-not $d.due) { Write-Host "Coverage map: not due ($($d.text); due at 14 days or 100 commits)."; return }
        $why = "due: $($d.text)"
    }
    Write-Host "== Coverage map ($why) =="
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $code = & $Rebuild
    $watch.Stop()
    $minutes = '{0:N1}' -f $watch.Elapsed.TotalMinutes
    if ($code -ne 0) {
        Write-Warning "Coverage map: the rebuild failed (exit code $code) after $minutes min; the map stays as it was and the release goes on."
        return
    }
    Write-Host "Coverage map: refreshed in $minutes min (core/tests/coverage-map.json written, not committed): commit it on main right after the release."
}

function Invoke-ReleaseSuites {
    # -SkipCore <reason>: the team's word that the full core suite already passed on this commit (who, which commit);
    # core is then not run, and the log says why. Given with no reason, it is refused before anything runs.
    # -CoreProgram <name> with -RunCore not given: the file named by -PassedRunsFile (else by YAWBLE_PASSED_RUNS) is
    # searched for a passed run of that program with identical inputs; one found skips core. -RunCore forces core.
    # -SkipCore wins over both.
    # -RefreshMap / -NoMapRefresh: the coverage-map step after the suites (Invoke-MapRefreshStep); -NoMapRefresh wins.
    # -MapDue / -MapRebuild are stand-ins for the due check and the rebuild, for the offline tests only.
    param([string]$Root, [string]$Commit, [string]$SkipCore, [string]$CoreProgram, [switch]$RunCore, [string]$PassedRunsFile,
          [switch]$RefreshMap, [switch]$NoMapRefresh, [scriptblock]$MapDue, [scriptblock]$MapRebuild)
    $skip = $PSBoundParameters.ContainsKey('SkipCore')
    if ($skip -and -not "$SkipCore".Trim()) { throw '-SkipCore needs the reason: who ran the full core suite, on which commit.' }
    $coreNote = ''
    $skipLine = ''
    if ($skip) {
        $skipLine = "Core suite skipped: $("$SkipCore".Trim())"
    } elseif ($RunCore) {
        # core runs, no lookup
    } elseif (-not "$CoreProgram".Trim()) {
        if ("$PassedRunsFile".Trim()) { $coreNote = 'core suite runs: -PassedRunsFile needs -CoreProgram; there is no lookup without it.' }
    } else {
        $file = if ("$PassedRunsFile".Trim()) { "$PassedRunsFile".Trim() } else { $env:YAWBLE_PASSED_RUNS }
        $found = Find-ReusableCoreRun -Program "$CoreProgram".Trim() -File $file
        if ($found.Reason) { $skipLine = "core suite skipped: $($found.Reason)" }
        $coreNote = $found.Note
        $skip = [bool]$skipLine
    }
    $suiteList = if ($skip) { 'build,release-functions,typecheck,shell' } else { 'build,release-functions,core,typecheck,shell' }
    $testPs1 = Join-Path $Root 'scripts/test.ps1'
    $recorder = Join-Path $Root 'scripts/test-run/test-run.mjs'
    # The same PowerShell edition as this one, found by name: the current process may be a host that embeds PowerShell
    # (e.g. dotnet.exe), which is not a shell that takes -File.
    $posh = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell' }
    $poshExe = Join-Path $PSHOME "$posh.exe"
    if (-not (Test-Path -LiteralPath $poshExe)) { $poshExe = (Get-Command $posh -ErrorAction Stop).Source }
    # One test.ps1 call; its output streams to the console and is kept in $lines. Returns its exit code.
    $lines = New-Object System.Collections.Generic.List[string]
    $runSteps = {
        param([string]$Only, [string]$Filter, [string]$StepName)
        $arguments = @('-NoProfile', '-File', $testPs1, '-Only', $Only)
        if ($Filter) { $arguments += @('-Filter', $Filter) }
        if ($StepName) { $arguments += @('-StepName', $StepName) }
        $lines.Clear()
        & $poshExe @arguments | ForEach-Object {
            $line = "$_"
            $lines.Add($line)
            Write-Host $line
        }
        return [int]$LASTEXITCODE
    }

    # The failed core tests as run-report lines (at most 200).
    $writeFailures = {
        param([string[]]$Names)
        foreach ($n in @($Names | Where-Object { "$_".Trim() } | Select-Object -First 200)) { Write-Host (Format-YawbleLine 'failure' "$n") }
    }

    $savedDir = $env:YAWBLE_TEST_RUN_DIR
    $savedBy = $env:YAWBLE_TEST_RUN_BY
    $savedLines = $env:YAWBLE_RUN_LINES_BY_CALLER
    $env:YAWBLE_TEST_RUN_DIR = $null
    $env:YAWBLE_TEST_RUN_BY = 'release'
    $env:YAWBLE_RUN_LINES_BY_CALLER = '1'
    $runDir = $null
    $exitCode = 1
    try {
        $start = @('start', '--repo', 'desktop', '--suites', $suiteList, '--ref', 'main', '--pid', "$PID")
        if ($Commit) { $start += @('--commit', $Commit) }
        try {
            $runDir = @(& node $recorder @start | Where-Object { "$_".Trim() }) | Select-Object -Last 1
        } catch {
            Write-Host "test-run: recording stopped: $($_.Exception.Message)"
        }
        if ($runDir) {
            $runDir = "$runDir".Trim()
            $env:YAWBLE_TEST_RUN_DIR = $runDir
            Write-Host "Run folder: $runDir"
        }

        Write-Host (Format-YawbleLine 'step' 'build')
        $code = & $runSteps 'build'
        if ($code -ne 0) { $exitCode = $code; throw "The build failed (exit code $code)." }
        Write-Host (Format-YawbleLine 'step' 'release-functions')
        Write-Host '== Release functions =='
        $code = & $runSteps 'release-functions'
        if ($code -ne 0) { $exitCode = $code; throw "The release-function tests failed (exit code $code)." }

        Write-Host (Format-YawbleLine 'step' 'core')
        Write-Host '== Core suite =='
        if ($coreNote) { Write-Host $coreNote }
        $code = 0
        if ($skip) { Write-Host $skipLine } else { $code = & $runSteps 'core' }
        if ($code -ne 0) {
            $exitCode = $code
            # From the run folder; when it names none (unrecorded, or the recorder stopped part way), from the output.
            $found = @()
            if ($runDir) { $found = @(& node $recorder failed --suite core | Where-Object { "$_".Trim() }) }
            if ($found.Count -eq 0) { $found = @(Get-FailedTestNames -Lines $lines.ToArray()) }
            # A theory's rows are one test by name (a rerun by name runs every row).
            $failed = @($found | ForEach-Object { ("$_" -split '\(', 2)[0].Trim() } | Where-Object { $_ } | Select-Object -Unique)
            if ($failed.Count -eq 0 -or $failed.Count -gt 3) {
                & $writeFailures $failed
                throw "The core suite failed (exit code $code) with $($failed.Count) failing test(s) named; not retrying."
            }
            Write-Host (Format-YawbleLine 'step' 'core (rerun)')
            Write-Host "Rerunning alone, once: $($failed -join ', ')"
            $code = & $runSteps 'core' ($failed -join '|') 'core (rerun)'
            if ($code -ne 0) {
                $exitCode = $code
                # The rerun's own failures; when the run folder names none, the tests that were rerun.
                $again = @()
                if ($runDir) { $again = @(& node $recorder failed --suite 'core (rerun)' | Where-Object { "$_".Trim() }) }
                if ($again.Count -eq 0) { $again = @(Get-FailedTestNames -Lines $lines.ToArray()) }
                if ($again.Count -eq 0) { $again = $failed }
                & $writeFailures $again
                throw "The core tests rerun alone failed (exit code $code)."
            }
            Write-Warning "Passed when rerun alone (timing under full load): $($failed -join ', ')"
        }

        Write-Host (Format-YawbleLine 'step' 'shell')
        Write-Host '== Shell suite =='
        $code = & $runSteps 'typecheck'
        if ($code -ne 0) { $exitCode = $code; throw "The shell typecheck failed (exit code $code)." }
        $code = & $runSteps 'shell'
        if ($code -ne 0) { $exitCode = $code; throw "The shell unit tests failed (exit code $code)." }
        $exitCode = 0
    } finally {
        if ($runDir) {
            try {
                & node $recorder end --exit $exitCode
            } catch {
                Write-Host "test-run: recording stopped: $($_.Exception.Message)"
            }
        }
        $env:YAWBLE_TEST_RUN_DIR = $savedDir
        $env:YAWBLE_TEST_RUN_BY = $savedBy
        $env:YAWBLE_RUN_LINES_BY_CALLER = $savedLines
    }

    # Every suite passed (a failure threw above). The run folder is closed; the map step has its own time line.
    if (-not $MapDue) {
        $MapDue = { (@(& node (Join-Path $Root 'scripts/test-coverage/cli.mjs') due) -join '') | ConvertFrom-Json }.GetNewClosure()
    }
    if (-not $MapRebuild) {
        $MapRebuild = {
            & $poshExe -NoProfile -File (Join-Path $Root 'scripts/test-coverage-map.ps1') | ForEach-Object { Write-Host "$_" }
            return [int]$LASTEXITCODE
        }.GetNewClosure()
    }
    Write-Host (Format-YawbleLine 'step' 'coverage map')
    Invoke-MapRefreshStep -CoreSkipped $skip -Force ([bool]$RefreshMap) -Skip ([bool]$NoMapRefresh) -IsDue $MapDue -Rebuild $MapRebuild
}
