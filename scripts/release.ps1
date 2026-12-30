# Cut a release from this checkout: check, test, tag v<version>, push the tag, then build the signed Windows installer
# for that version and publish it as the GitHub release v<version> (the app's updater reads it).
#
#   scripts\release.ps1 -DryRun          # checks, the suites, and the version it would use; tags and publishes nothing
#   scripts\release.ps1                  # the same, then tag, push the tag, build signed, publish the release
#   scripts\release.ps1 -TagOnly         # tag and push the tag; no installer, no GitHub release
#   scripts\release.ps1 -SkipCore "<who ran the full core suite, on which commit>"
#                                        # any of the above without the core suite: the team already ran it
#   scripts\release.ps1 -CoreProgram <name>
#                                        # skip core when the file named by -PassedRunsFile (else by YAWBLE_PASSED_RUNS; a
#                                        # JSON array of {program, commit, run, inputHash, result}) holds a passed record of
#                                        # <name>; no file, or a missing or malformed one: core runs, one line says why
#   scripts\release.ps1 -CoreProgram <name> -PassedRunsFile passed.json
#                                        # -CoreProgram defaults to the YAWBLE_CORE_PROGRAM variable when that is set (a
#                                        # release program's definition supplies it); a manual run without either is unchanged
#   scripts\release.ps1 -CoreProgram <name> -RunCore
#                                        # run core regardless (-SkipCore wins over both)
#   scripts\release.ps1 -RefreshMap      # also rebuild the coverage map after the suites, due or not
#   scripts\release.ps1 -NoMapRefresh    # never rebuild it (wins over -RefreshMap)
#                                        # Without either, the map is rebuilt after the suites when it is 14 days or 100
#                                        # commits old and core ran; the file is left uncommitted (commit it on main).
#
# The suites run through scripts/test.ps1 (build, release-functions, core, typecheck, shell) and are recorded in one
# run folder with by: release, which ends before anything is tagged.
#
# Publishing needs what packaging/build.mjs --sign needs (signtool, the Artifact Signing client tools, az login) and gh
# signed in with access to this repository. The release holds Yawble-Setup-<version>-x64.exe and SHA256SUMS.
#
# The version is yyyy.mm.dd.N (UTC date), the tag v<version>. N is 1 + the highest N among that day's release tags on
# origin. Never force-pushes; never moves an existing tag.
param(
    [switch]$DryRun,
    [switch]$TagOnly,
    # The team's word that the full core suite passed on the commit being released (who, which commit): core is not
    # run again. Without it, core runs.
    [string]$SkipCore,
    # The program name the core suite is recorded under in the passed-runs file (YAWBLE_PASSED_RUNS). Given, a passed
    # record there for it skips core. Empty: no lookup.
    [string]$CoreProgram = '',
    # Run core even when a passed record would let it be skipped (-SkipCore still wins).
    [switch]$RunCore,
    # The passed-runs file (a JSON array, see docs/development.md, "Reusing a passed core run"): wins over the YAWBLE_PASSED_RUNS variable. Needs
    # -CoreProgram to have any effect.
    [string]$PassedRunsFile = '',
    # Rebuild the coverage map after the suites even when it is not due (core/tests/coverage-map.json, about 35 minutes;
    # never committed). Also rebuilds when core was skipped.
    [switch]$RefreshMap,
    # Never rebuild the coverage map in this release. Wins over -RefreshMap.
    [switch]$NoMapRefresh
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'release-functions.ps1')
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

# Run-report lines for a host task's runner, added among the others, which are unchanged: `::yawble step <stage>` as
# each stage starts (checks, then the suites' own steps, version, tag, installer, github release), and at the end
# `::yawble summary <what was done>` and `::yawble result passed`; a release that stops prints `::yawble result
# failed` and then stops as before, with the same error.
trap {
    Write-Host (Format-YawbleLine 'result' 'failed')
    break
}
Write-Host (Format-YawbleLine 'step' 'checks')

function Invoke-Checked {
    param([string]$What, [scriptblock]$Command)
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)." }
}

# 1. Clean, and HEAD is origin/main (the tag names exactly what main holds).
$dirty = @(git status --porcelain)
if ($dirty.Count -gt 0) { throw "Refusing: the checkout has uncommitted changes:`n$($dirty -join "`n")" }
$head = (git rev-parse HEAD).Trim()
$originMain = @(git ls-remote origin refs/heads/main)
if ($LASTEXITCODE -ne 0 -or $originMain.Count -eq 0) { throw 'Could not read main from origin.' }
$originSha = ($originMain[0] -split '\s+')[0]
if ($head -ne $originSha) { throw "Refusing: HEAD is $head but origin/main is $originSha. Check out origin/main (pull or push first)." }
Write-Host "Releasing $head (origin/main)."

# 2. The suites, through scripts/test.ps1 and recorded in one run folder (by: release): the build, these scripts' own
# offline tests, the core suite, the shell's typecheck and unit tests (Invoke-ReleaseSuites in release-functions.ps1).
# Up to 3 failed core tests are rerun once alone, by name; the release goes on only if they then pass.
if (-not $CoreProgram -and $env:YAWBLE_CORE_PROGRAM) { $CoreProgram = $env:YAWBLE_CORE_PROGRAM.Trim() }
$suiteArgs = @{ Root = $root; Commit = $head }
if ($PSBoundParameters.ContainsKey('SkipCore')) { $suiteArgs.SkipCore = $SkipCore }
if ($CoreProgram) { $suiteArgs.CoreProgram = $CoreProgram }
if ($RunCore) { $suiteArgs.RunCore = $true }
if ($PassedRunsFile) { $suiteArgs.PassedRunsFile = $PassedRunsFile }
if ($RefreshMap) { $suiteArgs.RefreshMap = $true }
if ($NoMapRefresh) { $suiteArgs.NoMapRefresh = $true }
Invoke-ReleaseSuites @suiteArgs

# The live model catalog, which the build puts in the app. Unreachable or unusable does not stop a release (the committed
# copy ships), but it is said here and again at the end, where it is seen.
$catalogNote = ''
$catalog = @(& { $ErrorActionPreference = 'Continue'; node (Join-Path $root 'scripts\catalog-snapshot.mjs') --check 2>&1 }) -join ' '
if ($LASTEXITCODE -ne 0) {
    $catalogNote = "The app's model list is the committed one, not today's ($catalog)."
    Write-Warning $catalogNote
} else { Write-Host $catalog }

# 3. The next number, from origin's tags.
Write-Host (Format-YawbleLine 'step' 'version')
$lines = @(git ls-remote --tags origin 'refs/tags/v*')
if ($LASTEXITCODE -ne 0) { throw 'Could not read the tags on origin.' }
$names = @(Get-TagNames $lines)
$version = Get-NextReleaseVersion -Tags $names -Date ([datetime]::UtcNow)
$tag = "v$version"
if (Test-TagTaken -Names $names -Tag $tag) { throw "Refusing: $tag already exists; a release never moves a tag." }
if (@(git tag --list $tag).Count -gt 0) { throw "Refusing: $tag already exists in this checkout (not on origin). Delete the stray local tag or look into it first." }

if ($DryRun) {
    Write-Host ''
    Write-Host "Dry run. The suites passed. Next version: $version"
    Write-Host "Would tag      $tag (annotated, 'Release $version') on $head"
    Write-Host "Would push     refs/tags/$tag to origin (only that tag)"
    if (-not $TagOnly) { Write-Host "Would publish  the GitHub release $tag with Yawble-Setup-$version-x64.exe and SHA256SUMS, signed" }
    Write-Host "The app built from that commit shows $version (scripts/build-version.mjs)."
    Write-Host (Format-YawbleLine 'summary' "Dry run: the suites passed on $head; next version $version, nothing tagged or published. $catalogNote".Trim())
    Write-Host (Format-YawbleLine 'result' 'passed')
    return
}

# 4. Tag and push that one tag. A tag that exists is never replaced (no -f anywhere).
Write-Host (Format-YawbleLine 'step' 'tag')
Invoke-Checked 'git tag' { git tag -a $tag -m "Release $version" $head }
git push origin "refs/tags/${tag}:refs/tags/$tag"
if ($LASTEXITCODE -ne 0) {
    $code = $LASTEXITCODE
    git tag -d $tag | Out-Null
    throw "The tag push failed (exit code $code). The local tag $tag was deleted again; nothing was released. Fix the push and run this again."
}

Write-Host ''
Write-Host "Tagged $version."
Write-Host "  Tag: $tag on $head"
if ($TagOnly) {
    Write-Host (Format-YawbleLine 'summary' "Tagged $tag on $head (tag only: no installer, no GitHub release).")
    Write-Host (Format-YawbleLine 'result' 'passed')
    return
}

# 5. The signed installer for exactly this commit and version, published as the GitHub release (never a draft: the
# updater reads the newest published release).
Write-Host (Format-YawbleLine 'step' 'installer')
Write-Host '== Signed installer =='
$env:YAWBLE_BUILD_VERSION = $version
$env:YAWBLE_BUILD_COMMIT = $head
Invoke-Checked 'The signed build' { node (Join-Path $root 'packaging\build.mjs') --sign }
$out = Join-Path $root 'artifacts\installers\win-x64'
$installer = Join-Path $out "Yawble-Setup-$version-x64.exe"
$sums = Join-Path $out 'SHA256SUMS'
foreach ($f in @($installer, $sums)) { if (-not (Test-Path -LiteralPath $f)) { throw "The signed build did not write $f" } }
$signature = Get-AuthenticodeSignature -LiteralPath $installer
if ($signature.Status -ne 'Valid') { throw "The installer's signature is $($signature.Status), not Valid; nothing was published." }
Write-Host (Format-YawbleLine 'step' 'github release')
Write-Host '== GitHub release =='
Invoke-Checked 'gh release create' { gh release create $tag $installer $sums --verify-tag --title "Yawble $version" --generate-notes }
Write-Host ''
Write-Host "Released ${version}: https://github.com/djlsystems/Yawble/releases/tag/$tag"
Write-Host (Format-YawbleLine 'summary' "Released $version ($tag on $head): https://github.com/djlsystems/Yawble/releases/tag/$tag $catalogNote".Trim())
if ($catalogNote) { Write-Warning $catalogNote }
Write-Host (Format-YawbleLine 'result' 'passed')
