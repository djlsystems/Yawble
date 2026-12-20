# Builds core/tests/coverage-map.json: which core test classes cover which source files.
#
#   scripts\test-coverage-map.ps1 [-Parallel <n>] [-Classes <a,b,...>] [-Out <map.json>]
#
# Builds core/tests/Yawble.Core.Tests once (Debug), lists its test classes, runs each class alone under MTP coverage
# (Cobertura), and writes the map. A class that fails or times out alone (10 minutes) is listed in the map's alwaysRun.
# -Parallel is how many classes run at once (default 4). -Classes runs only the named classes and writes the map to
# ~/yawble-runs/coverage/<commit8>/map-partial.json unless -Out names a file. Per-class Cobertura files and lines.json
# are written under ~/yawble-runs/coverage/<commit8>/, never into the repository.
# It prints "<classes> classes, <files> files, <k> always-run, <minutes> min". Run it when the PC is otherwise idle.
param(
    [int]$Parallel = 4,
    [string[]]$Classes,
    [string]$Out
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    if ($Parallel -lt 1) { throw '-Parallel must be at least 1' }
    & dotnet build core/tests/Yawble.Core.Tests -c Debug --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed: exit $LASTEXITCODE" }

    $nodeArgs = @('scripts/test-coverage/build-map.mjs', '--parallel', "$Parallel")
    if ($PSBoundParameters.ContainsKey('Classes')) { $nodeArgs += @('--classes', ($Classes -join ',')) }
    if ($PSBoundParameters.ContainsKey('Out')) { $nodeArgs += @('--out', $Out) }
    & node @nodeArgs
    if ($LASTEXITCODE -ne 0) { throw "build-map failed: exit $LASTEXITCODE" }
}
finally {
    Pop-Location
}
