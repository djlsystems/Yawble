#!/usr/bin/env bash
# The repository's full test command (Linux, macOS, or Git Bash on Windows).
# .NET build + tests, the offline sandbox release gate, the release-function and packaging tests, the code browser's
# unit tests, and the shell's typecheck, lint, build, unit and window tests.
# On Linux without a display the window test runs under xvfb-run; set YAWBLE_E2E_NO_SANDBOX=1 where Chromium's
# sandbox cannot start (containers, Ubuntu 24.04 AppArmor).
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"

dotnet build Yawble.slnx -c Debug
dotnet test --solution Yawble.slnx -c Debug --no-build
dotnet run --project core/tools/Yawble.SandboxCheck --no-build -- ${YAWBLE_GATE_ARGS:-}
# The release script's offline functions (version numbers; tags passed in, no network).
if command -v pwsh >/dev/null 2>&1; then pwsh -NoProfile -File scripts/tests/release-functions.tests.ps1
elif command -v powershell.exe >/dev/null 2>&1; then powershell.exe -NoProfile -File scripts/tests/release-functions.tests.ps1
else echo "skipped scripts/tests/release-functions.tests.ps1: no PowerShell on PATH"; fi
# The Windows full run's step table and runner (scripts/test.ps1), with a fake table of stand-in node commands.
if command -v pwsh >/dev/null 2>&1; then pwsh -NoProfile -File scripts/tests/test-steps.tests.ps1
elif command -v powershell.exe >/dev/null 2>&1; then powershell.exe -NoProfile -File scripts/tests/test-steps.tests.ps1
else echo "skipped scripts/tests/test-steps.tests.ps1: no PowerShell on PATH"; fi
# test-ref.ps1 (the desktop suites of a commit in a temporary worktree), against throwaway repositories with a fake test.ps1.
if command -v pwsh >/dev/null 2>&1; then pwsh -NoProfile -File scripts/tests/test-ref.tests.ps1
elif command -v powershell.exe >/dev/null 2>&1; then powershell.exe -NoProfile -File scripts/tests/test-ref.tests.ps1
else echo "skipped scripts/tests/test-ref.tests.ps1: no PowerShell on PATH"; fi
# The version packaging/build.mjs stamps into installed files (pure; no installer is built).
node --test scripts/tests/build-version-stamp.test.mjs
# One platform's release (scripts/release-platform.mjs) against a fake gh, git and build (nothing real runs).
node --test scripts/tests/release-platform.test.mjs
node --test scripts/tests/catalog-snapshot.test.mjs
node --test scripts/tests/agent-checksums-sign.test.mjs
# The test-run recorder: run folder, result-line parser and the recorder command (stand-in node scripts only).
node --test scripts/tests/test-run-folder.test.mjs
node --test scripts/tests/test-run-parse.test.mjs
node --test scripts/tests/test-run-cli.test.mjs
node --test scripts/tests/test-run-reporters.test.mjs
# The Windows installer's NSIS hooks (the uninstaller removes the data), in a fake NSIS (no makensis, no installer).
node --test packaging/tests/nsis-include.test.mjs
# Where the Windows signing hook finds its tools (empty files in a temp folder stand in for them; nothing is signed).
node --test packaging/tests/windows-signing.test.mjs
# The .NET runtime floor: the core's runtimeconfig and the Native AOT programs' record, with fake version files.
node --test packaging/tests/dotnet-runtime.test.mjs
# The Mac build's signatures: removed under core and bin, then checked file by file (a fake codesign stands in; nothing is signed).
node --test packaging/tests/mac-signatures.test.mjs
# The installed-app check's wait for the app's debugging port file (a temp folder and a fake child; no app starts).
node --test packaging/tests/devtools-port.test.mjs

# The code browser's unit tests (vitest).
(
  cd code-browser
  [ -d node_modules ] || npm ci
  npm test
)

cd shell
[ -d node_modules ] || npm ci
# The packaged app's Electron fuses and archive integrity record, on a copy of the Electron binary (written and read, never
# started). It copies Electron from shell/node_modules, so it runs after the shell's npm ci, and needs packaging's own
# packages (@electron/asar).
(
  cd "$root/packaging"
  [ -d node_modules ] || npm ci
  node --test tests/fuses.test.mjs
)
npm run typecheck
npm run lint
npm run build
npm test
if [ "$(uname -s)" = "Linux" ] && [ -z "${DISPLAY:-}" ] && [ -z "${WAYLAND_DISPLAY:-}" ]; then
  xvfb-run -a npm run test:e2e
else
  npm run test:e2e
fi
