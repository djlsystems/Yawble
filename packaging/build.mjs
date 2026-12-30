#!/usr/bin/env node
// Installers. One command per OS, run on that OS:
//
//   node packaging/build.mjs [--rid linux-x64|osx-arm64|win-x64] [--skip-stage] [--sign]
//
// --sign (Windows): every .exe and .dll that ships, and the installer, signed with the DJL Systems certificate through
// Azure Artifact Signing (windows-signing.cjs, signing.json); files already signed by their maker keep that signature.
// The build fails if any file ends unsigned. Output: Yawble-Setup-<version>-<arch>.exe and SHA256SUMS.
// --sign (macOS): every Mach-O in the bundle and the app signed with the keychain's Developer ID Application identity
// (YAWBLE_MAC_IDENTITY picks one, e.g. "Name (TEAMID)"), hardened runtime with mac/entitlements.plist, then notarized
// and stapled. Notarization signs in with an App Store Connect API key (YAWBLE_NOTARY_KEY, the .p8 file's path, with
// YAWBLE_NOTARY_KEY_ID and YAWBLE_NOTARY_ISSUER), which needs no keychain and so works with the screen locked, or else
// with the notarytool keychain profile named in YAWBLE_NOTARY_PROFILE. The build fails unless Gatekeeper accepts the
// app. Output: Yawble-<version>-mac-arm64.dmg and .zip, and SHA256SUMS-mac.
//
// 1. Stage the .NET payload for the RID into packaging/stage/<rid>/:
//      core/  yawble-core, self-contained (no .NET install needed), with the sandbox's native lib (and wxc-exec.exe on Windows)
//      bin/   yawble-bridge, yawble-grok-auth and yawble-guardcheck (the guardrail check's probe), native AOT (the core's RunLayout.AppBinDir),
//             and yawble, the companion client (Claude Code's MCP server and a CLI; README.md, "yawble-companion")
// 2. Build the shell (`npm run build` in shell/, so shell/out matches this checkout) and package it with Electron and that payload under resources/:
//    The Electron fuses are set and the app's archive carries an integrity record (fuses.mjs), on every OS, signed or not.
//      Windows  NSIS setup .exe, per-user, no admin, with an uninstaller in Settings > Apps
//      macOS    .app in a .dmg and a .zip, arm64 only; ad-hoc signed (mac-adhoc-sign.cjs) unless --sign
//      Linux    .tar.gz with install.sh / uninstall.sh and install-apparmor.sh (root, once)
// Output: artifacts/installers/<rid>/. Without --sign nothing is signed with a certificate and macOS is not notarized. No agent CLI is bundled, pinned or fetched:
// the app detects the person's own installed Claude Code and Grok and runs them from where they are installed.
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { RECORD_NAME, assertStageRuntime, writeRecord } from './dotnet-runtime.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, '..');
const require = createRequire(import.meta.url);

const hostRid = `${{ win32: 'win', darwin: 'osx', linux: 'linux' }[process.platform]}-${process.arch === 'arm64' ? 'arm64' : 'x64'}`;
const argv = process.argv.slice(2);
let rid = hostRid;
let skipStage = false;
let sign = false;
for (let i = 0; i < argv.length; i++) {
  if (argv[i] === '--rid') rid = argv[++i];
  else if (argv[i] === '--skip-stage') skipStage = true;
  else if (argv[i] === '--sign') sign = true;
  else throw new Error(`unknown argument ${argv[i]}`);
}
const supported = ['linux-x64', 'linux-arm64', 'win-x64', 'win-arm64', 'osx-arm64'];
if (!supported.includes(rid)) {
  throw new Error(`${rid} is not packaged: ${rid === 'osx-x64' ? 'Microsoft.Mxc.Sdk ships no osx-x64 native library (checked in 1.1.0)' : `use one of ${supported.join(', ')}`}`);
}
if (rid.split('-')[0] !== hostRid.split('-')[0]) throw new Error(`build ${rid} on its own OS (this is ${hostRid})`);
const os = rid.split('-')[0];
if (sign && os === 'linux') throw new Error('--sign signs Windows and macOS builds; a Linux release signs SHA256SUMS-linux apart, with the Linux release key');
const signing = sign && os === 'win' ? require('./windows-signing.cjs') : null;
const macSign = sign && os === 'osx';
// How notarytool signs in: an App Store Connect API key (all three settings), else a keychain profile.
const notaryKey = macSign && process.env.YAWBLE_NOTARY_KEY
  ? { key: process.env.YAWBLE_NOTARY_KEY, keyId: process.env.YAWBLE_NOTARY_KEY_ID ?? '', issuer: process.env.YAWBLE_NOTARY_ISSUER ?? '' }
  : null;
if (notaryKey) {
  if (!notaryKey.keyId || !notaryKey.issuer) throw new Error('YAWBLE_NOTARY_KEY needs YAWBLE_NOTARY_KEY_ID and YAWBLE_NOTARY_ISSUER (App Store Connect > Users and Access > Integrations > Keys)');
  if (!existsSync(notaryKey.key)) throw new Error(`YAWBLE_NOTARY_KEY: no file at ${notaryKey.key}`);
} else if (macSign && !process.env.YAWBLE_NOTARY_PROFILE) {
  throw new Error('--sign on macOS notarizes: set YAWBLE_NOTARY_KEY (with YAWBLE_NOTARY_KEY_ID and YAWBLE_NOTARY_ISSUER), or YAWBLE_NOTARY_PROFILE to a notarytool keychain profile (xcrun notarytool store-credentials <name>)');
}
/** notarytool's sign-in arguments. */
const notaryArgs = () => (notaryKey ? ['--key', notaryKey.key, '--key-id', notaryKey.keyId, '--issuer', notaryKey.issuer] : ['--keychain-profile', process.env.YAWBLE_NOTARY_PROFILE]);
const exe = os === 'win' ? '.exe' : '';
const stage = path.join(here, 'stage', rid);
// The Native AOT programs (the runtime is compiled in): staged file and project folder, for the .NET runtime check.
const nativePrograms = [
  { name: 'yawble-bridge', file: path.join(stage, 'bin', `yawble-bridge${exe}`), project: path.join(repo, 'bridge', 'src', 'Yawble.Bridge') },
  { name: 'yawble-grok-auth', file: path.join(stage, 'bin', `yawble-grok-auth${exe}`), project: path.join(repo, 'bridge', 'src', 'Yawble.GrokAuth') },
  { name: 'yawble-guardcheck', file: path.join(stage, 'bin', `yawble-guardcheck${exe}`), project: path.join(repo, 'bridge', 'src', 'Yawble.GuardCheck') },
  { name: 'yawble-run', file: path.join(stage, 'bin', `yawble-run${exe}`), project: path.join(repo, 'bridge', 'src', 'Yawble.Run') },
  { name: 'yawble-companion', file: path.join(stage, 'bin', `yawble-companion${exe}`), project: path.join(repo, 'core', 'tools', 'Yawble.Companion') },
  ...(os === 'win' || os === 'osx'
    ? [{ name: 'dotnet (the dotnet wrapper)', file: path.join(stage, 'bin', 'dotnet-shim', `dotnet${exe}`), project: path.join(repo, 'bridge', 'src', 'Yawble.DotnetShim') }]
    : []),
];
const out = path.join(repo, 'artifacts', 'installers', rid);
// The build's version (scripts/build-version.mjs): it names the installers and is stamped into what they install, the
// .NET files (Properties' file and product version) and the Electron app (app.getVersion(), yawble.exe's Properties),
// as 2026.11.14.3. Worked out once, before anything is built, and checked against the staged core below.
const { readBuildVersion, dotnetVersionProperties, electronBuilderVersion } = await import('../scripts/build-version.mjs');
const buildVersion = readBuildVersion(repo).version;
const dotnetVersion = dotnetVersionProperties(buildVersion);
const appVersion = electronBuilderVersion(buildVersion);
console.log(`> build version ${buildVersion} (files and app: ${appVersion.buildVersion})`);

function run(cmd, args, opts = {}) {
  console.log(`> ${cmd} ${args.join(' ')}`);
  const r = spawnSync(cmd, args, { stdio: 'inherit', cwd: repo, ...opts });
  if (r.error) throw r.error;
  if (r.status !== 0) throw new Error(`${cmd} exited with ${r.status}`);
}

function mustExist(file, why) {
  if (!existsSync(file)) throw new Error(`missing ${path.relative(repo, file)}: ${why}`);
}

// Native AOT on Windows finds the C++ linker through vswhere.exe, which lives in the Visual Studio Installer folder; a shell
// such as Git Bash does not put that folder on PATH, and the AOT publish (bin/) then fails. Add it when vswhere is missing.
function withVswhereOnPath() {
  const dirs = (process.env.PATH ?? '').split(path.delimiter).filter(Boolean);
  if (dirs.some((d) => existsSync(path.join(d, 'vswhere.exe')))) return;
  const installer = path.join(process.env['ProgramFiles(x86)'] ?? 'C:\\Program Files (x86)', 'Microsoft Visual Studio', 'Installer');
  if (!existsSync(path.join(installer, 'vswhere.exe'))) return; // the publish says what is missing
  console.log(`> adding ${installer} to PATH (vswhere, for Native AOT)`);
  process.env.PATH = [...dirs, installer].join(path.delimiter);
}

// --- 1. the .NET payload ---------------------------------------------------------------------------------
if (!skipStage) {
  if (os === 'win') withVswhereOnPath();
  rmSync(stage, { recursive: true, force: true });
  if (os === 'win') {
    // The Windows core publish needs wxc-exec.exe from the same sandbox release (core csproj, YAWBLE001).
    const sandboxVersion = JSON.parse(readFileSync(path.join(repo, 'sandbox.lock.json'), 'utf8')).release.version;
    if (!existsSync(path.join(repo, '.toolchain', rid, 'sandbox', sandboxVersion, 'wxc-exec.exe'))) {
      run(process.execPath, [path.join(repo, 'toolchain', 'fetch-wxc-exec.mjs'), '--platform', rid]);
    }
  }
  // A release build ships the live model catalog as the app's built-in one (best effort: offline keeps the tree's copy).
  // The tree's copy is put back when this process ends, however it ends: the next release needs a clean checkout.
  if (process.env.YAWBLE_BUILD_VERSION) {
    const snapshot = path.join(repo, 'core', 'src', 'Yawble.Core', 'Agents', 'catalog-snapshot.json');
    const committed = readFileSync(snapshot);
    process.on('exit', () => writeFileSync(snapshot, committed));
    run(process.execPath, [path.join(repo, 'scripts', 'catalog-snapshot.mjs'), '--best-effort']);
  }
  const publish = (project, dir, ...extra) =>
    run('dotnet', ['publish', project, '-c', 'Release', '-r', rid, '-o', path.join(stage, dir), '-p:DebugType=none', '-p:DebugSymbols=false', ...dotnetVersion, ...extra]);
  // Self-contained: the person installing needs no .NET runtime. Not single-file: the sandbox's native lib is
  // loaded from beside the core and wxc-exec.exe is run from there (RpcDispatcher.WxcExec).
  publish('core/src/Yawble.Core', 'core', '--self-contained', 'true');
  publish('bridge/src/Yawble.Bridge', 'bin');
  publish('bridge/src/Yawble.GrokAuth', 'bin');
  publish('bridge/src/Yawble.GuardCheck', 'bin');
  publish('bridge/src/Yawble.Run', 'bin');
  // yawble-companion (AssemblyName yawble-companion, Native AOT): the core names <install>/bin/yawble-companion in companion.status.
  publish('core/tools/Yawble.Companion', 'bin');
  // Windows and macOS: the dotnet wrapper, first on the sandbox's PATH (builds in one MSBuild process; SandboxRequestCompiler.DotnetShimFolder).
  if (os === 'win' || os === 'osx') publish('bridge/src/Yawble.DotnetShim', path.join('bin', 'dotnet-shim'));
  // What each Native AOT program was built with (its restored NativeAOT runtime pack), kept beside the stage, not in it.
  writeRecord(path.join(stage, RECORD_NAME), rid, nativePrograms);
  // Native AOT leaves .dbg/.dSYM symbol files next to the binaries; they do not ship.
  for (const dir of [path.join(stage, 'bin'), path.join(stage, 'bin', 'dotnet-shim')].filter((d) => existsSync(d))) {
    for (const f of readdirSync(dir)) {
      if (f.endsWith('.dbg') || f.endsWith('.dSYM') || f.endsWith('.pdb')) rmSync(path.join(dir, f), { recursive: true, force: true });
    }
  }
}
const sandboxNative = { win: 'mxc_ffi.dll', osx: 'libmxc_ffi.dylib', linux: 'libmxc_ffi.so' }[os];
mustExist(path.join(stage, 'core', `yawble-core${exe}`), 'the core did not publish');
mustExist(path.join(stage, 'core', sandboxNative), `The sandbox's native library for ${rid} is not in Microsoft.Mxc.Sdk`);
if (os === 'win') mustExist(path.join(stage, 'core', 'wxc-exec.exe'), 'run node toolchain/fetch-wxc-exec.mjs --platform ' + rid);
mustExist(path.join(stage, 'bin', `yawble-bridge${exe}`), 'the bridge did not publish');
mustExist(path.join(stage, 'bin', `yawble-grok-auth${exe}`), 'yawble-grok-auth did not publish');
mustExist(path.join(stage, 'bin', `yawble-run${exe}`), 'yawble-run did not publish');
mustExist(path.join(stage, 'bin', `yawble-companion${exe}`), 'yawble-companion did not publish');
if (os === 'win') mustExist(path.join(stage, 'bin', 'dotnet-shim', 'dotnet.exe'), 'the dotnet wrapper did not publish');
// GuardrailService: the Guardrails tab is off ("the probe is not installed") without <install>/bin/yawble-guardcheck.
mustExist(path.join(stage, 'bin', `yawble-guardcheck${exe}`), 'yawble-guardcheck did not publish');
// roles/ (RoleTextDir) is granted to every agent run, and the sandbox refuses a request that grants a missing path (with a
// misleading slirp4netns/nsenter error on Linux), so it ships with a README: an empty folder is not packaged.
// There is no toolchain/ folder: the app runs the person's OWN installed Claude Code and Grok from their install
// folders (detected at run time, granted read-only), and never ships, pins or fetches an agent CLI.
mkdirSync(path.join(stage, 'roles'), { recursive: true });
writeFileSync(path.join(stage, 'roles', 'README.txt'), 'Role text for agents. This folder is granted to every agent run, so it must exist.\n');
rmSync(path.join(stage, 'toolchain'), { recursive: true, force: true }); // a stage left by an older build
// The staged core runs on its own (self-contained), before anything is packaged, and says this build's version
// (CoreInfo.Version, the assembly metadata build-version.mjs wrote): a stage from another checkout (--skip-stage) fails here.
{
  const core = path.join(stage, 'core', `yawble-core${exe}`);
  console.log(`> ${core} --version`);
  const r = spawnSync(core, ['--version'], { cwd: repo, encoding: 'utf8', stdio: ['ignore', 'pipe', 'inherit'], timeout: 30_000 });
  if (r.error) throw r.error;
  if (r.status !== 0) throw new Error(`yawble-core --version exited with ${r.status}`);
  const said = r.stdout.trim();
  console.log(said);
  if (said !== buildVersion) {
    throw new Error(`the staged core says ${said}, this build is ${buildVersion}${skipStage ? ': stage again (without --skip-stage)' : ''}`);
  }
}
// The runtime in the core (self-contained) and in every Native AOT program is at least the minimum, whichever SDK built it.
assertStageRuntime({ stage, programs: nativePrograms });
// Signed in place, so electron-builder copies signed files; those its maker signed (the .NET runtime, the sandbox) stay so.
if (signing) signing.signFiles(signing.signableFiles(stage));

// --- 2. Electron packaging -------------------------------------------------------------------------------
const shell = path.join(repo, 'shell');
mustExist(path.join(shell, 'node_modules', 'electron', 'package.json'), 'install the shell first: (cd shell && npm ci)');
// Always rebuilt: a shell/out left from an earlier checkout would ship an old window with this checkout's core.
// npm is npm.cmd on Windows, which Node starts only through a shell: there the whole fixed command is one string, since
// arguments beside shell: true are concatenated unescaped (Node's DEP0190).
if (process.platform === 'win32') run('npm run build', [], { cwd: shell, shell: true });
else run('npm', ['run', 'build'], { cwd: shell });
mustExist(path.join(shell, 'out', 'main', 'main', 'index.js'), 'the shell build wrote no out/main/main/index.js');
const electronVersion = JSON.parse(readFileSync(path.join(shell, 'node_modules', 'electron', 'package.json'), 'utf8')).version;

// electron-builder hard-links extraResources from the stage when USE_HARD_LINKS is true; the app's files are changed in
// place (signatures removed, then signed), which must never reach the stage. Read when electron-builder loads.
process.env.USE_HARD_LINKS = 'false';
const macSignatures = require('./mac-signatures.cjs');
const builder = require('electron-builder');
const archName = rid.endsWith('arm64') ? 'arm64' : 'x64';
const arch = builder.Arch[archName];
// Linux builds carry no code signature (their updates check SHA256SUMS-linux and its .sig, made apart from this build
// with the Linux release key), so the tarball is named for the release:
// yawble-<version>-linux-<arch>.tar.gz, what the app's updater looks for.
const name = macSign ? `Yawble-${buildVersion}-mac-${archName}` : sign ? `Yawble-Setup-${buildVersion}-${archName}` : os === 'linux' ? `yawble-${buildVersion}-${rid}` : `yawble-${buildVersion}-${rid}-unsigned`;
// The NSIS hooks (nsis-include.mjs): customInstall puts the build's version in the uninstall entry (Settings > Apps,
// inventory tools; electron-builder writes package.json's, and yyyy.mm.dd.N is not semver), and customUnInstall
// removes the person's data on a real uninstall (never on an update; "Keep my data" and --keep-data keep it);
// customInit stops on a Windows build below windows-builds.json's minimum for its release line.
const { nsisInclude: nsisIncludeText, loadWindowsBuilds } = await import('./nsis-include.mjs');
const { flipAppFuses, verifyPackagedApp, validatesIntegrity } = await import('./fuses.mjs');
// The packed app's Electron: the executable (Windows, Linux) or the .app bundle (macOS). Set when it is packed.
let packedApp = null;
const nsisInclude = path.join(stage, 'installer.nsh');
writeFileSync(nsisInclude, nsisIncludeText({ buildVersion, windowsBuilds: loadWindowsBuilds(repo) }));
const config = {
  appId: 'com.djlsystems.yawble',
  productName: 'Yawble',
  // The app's version, 2026.11.14.3 (scripts/build-version.mjs electronBuilderVersion): package.json's version in the
  // package (shell/package.json says 0.1.0), yawble.exe's file and product version, the bundle versions (macOS).
  ...appVersion,
  // Windows and Linux: yawble(.exe), which the AppArmor profile and launcher name. Not on macOS, where
  // electron-builder would also rename the bundle; the Mac app stays "Yawble.app".
  ...(os === 'osx' ? {} : { executableName: 'yawble' }),
  electronVersion,
  directories: { app: shell, output: out },
  // The shell is already compiled (tsc + vite) into out/; its one runtime dependency (vue) is bundled by vite.
  files: ['out/**', 'resources/**', 'package.json', '!out/**/*.map', '!node_modules/**'],
  npmRebuild: false,
  nodeGypRebuild: false,
  asar: true,
  // resources/ is the core's install dir (RunLayout): core/, bin/ and roles/. No agent CLIs: the person's own are used.
  extraResources: [
    { from: path.join(stage, 'core'), to: 'core' },
    { from: path.join(stage, 'bin'), to: 'bin' },
    { from: path.join(stage, 'roles'), to: 'roles' },
  ],
  publish: null,
  win: {
    target: [{ target: 'nsis', arch: [archName] }],
    // yawble.exe, the installer and the uninstaller carry the Yawble icon (the taskbar and Start show it), not Electron's.
    icon: path.join(shell, 'resources', 'icon.ico'),
    signAndEditExecutable: true,
    ...(signing
      ? {
          // The app's executable, its DLLs and the installer and uninstaller, through the same signing (sign-hook.cjs).
          signtoolOptions: { sign: path.join(here, 'sign-hook.cjs'), signingHashAlgorithms: ['sha256'], publisherName: signing.settings.publisher },
          signExts: ['.dll', '.node'],
          forceCodeSigning: true,
        }
      : {
          // Unsigned: no certificate is configured, and signing must not be attempted with whatever the machine has.
          forceCodeSigning: false,
        }),
  },
  nsis: {
    artifactName: signing ? `${name}.\${ext}` : `${name}-setup.\${ext}`,
    oneClick: false,
    // The person chooses: "Only for me" (the default: %LOCALAPPDATA%\Programs\Yawble, no administrator prompt) or "Anyone
    // who uses this computer" (%ProgramFiles%\Yawble, with Windows' permission prompt). IT deploys silently with
    // /S /allusers (docs/deploying.md); the app's updater installs in the scope it finds (shell install-scope.ts).
    perMachine: false,
    allowElevation: true,
    selectPerMachineByDefault: false,
    allowToChangeInstallationDirectory: true,
    // The Start Menu and desktop shortcuts. Windows titles the app's notifications with this name (the shortcut
    // carries appId, which the shell sets as its AppUserModelID). productName stays: it decides the data folder.
    shortcutName: 'Yawble Desktop',
    // Settings > Apps lists the name and the version (DisplayVersion, from nsisInclude) apart.
    uninstallDisplayName: 'Yawble',
    include: nsisInclude,
    // Off: electron-builder's would remove %APPDATA%\Yawble, where the app keeps nothing. customUnInstall removes the
    // data where it is (%LOCALAPPDATA%\Yawble and %APPDATA%\yawble-companion).
    deleteAppDataOnUninstall: false,
  },
  mac: {
    target: [{ target: 'dmg', arch: [archName] }, { target: 'zip', arch: [archName] }],
    artifactName: `${name}.\${ext}`,
    category: 'public.app-category.developer-tools',
    // The Yawble mark at 512 px (electron-builder makes the .icns); shell/resources/icon.png is 256, too small for macOS.
    icon: path.join(here, 'mac', 'icon.png'),
    // Restart to update's helper, sealed by the bundle's signature, at Yawble.app/Contents/Resources/apply-update-mac.sh:
    // the path the core's MacBundleCheck.Helper names and the shell's mac-update.ts checks (added to extraResources above).
    extraResources: [{ from: path.join(here, 'mac', 'apply-update.sh'), to: 'apply-update-mac.sh' }],
    ...(macSign
      ? {
          // The keychain's Developer ID Application identity (or the one YAWBLE_MAC_IDENTITY names). Every Mach-O in the
          // bundle, the core, bin/ and Electron's helpers included, is signed with the hardened runtime and the same
          // entitlements: the .NET core and V8 both generate code at run time.
          identity: process.env.YAWBLE_MAC_IDENTITY || undefined,
          hardenedRuntime: true,
          entitlements: path.join(here, 'mac', 'entitlements.plist'),
          entitlementsInherit: path.join(here, 'mac', 'entitlements.plist'),
          gatekeeperAssess: false,
          // electron-builder submits the app with notarytool (APPLE_API_KEY* or APPLE_KEYCHAIN_PROFILE) and staples the ticket.
          notarize: true,
        }
      : {
          identity: null, // no Developer ID: ad-hoc signed in afterPack instead, which Apple silicon requires to run at all
          hardenedRuntime: false,
          gatekeeperAssess: false,
          notarize: false,
        }),
  },
  // A Developer ID build signs the disk image too (notarized and stapled after the build, below).
  dmg: { artifactName: `${name}.\${ext}`, writeUpdateInfo: false, sign: macSign },
  // The packed app, before electron-builder edits and signs it: the Electron fuses are set (fuses.mjs), which changes
  // the binary, so every signature comes after. An unsigned Mac build is then ad-hoc signed (mac-adhoc-sign.cjs).
  afterPack: async (context) => {
    const packager = context.packager;
    packedApp = path.join(context.appOutDir, os === 'win' ? `${packager.appInfo.productFilename}.exe` : os === 'osx' ? `${packager.appInfo.productFilename}.app` : packager.executableName);
    await flipAppFuses(packedApp, os);
    if (os === 'osx' && !macSign) await require('./mac-adhoc-sign.cjs').default(context);
    if (os === 'osx' && macSign) {
      // The core's and bin's Mach-O files arrive signed by their makers; electron-builder signs with --force, which cannot
      // replace such a signature. Removed here, after the fuses and before electron-builder signs.
      const { removed, alreadyUnsigned } = macSignatures.removeSignatures(packedApp);
      console.log(`> removed the signature of ${removed} Mach-O file(s) under core and bin (${alreadyUnsigned} had none)`);
    }
  },
  linux: {
    target: [{ target: 'tar.gz', arch: [archName] }],
    artifactName: `${name}.\${ext}`,
    category: 'Development',
    // install.sh (no root), uninstall.sh, and install-apparmor.sh (root, once) beside the executable.
    // The Yawble icon beside them, for the menu entry install.sh writes (the one in the app's archive is out of its reach).
    extraFiles: [{ from: path.join(here, 'linux'), to: '.', filter: ['*.sh', '*.desktop.in'] }, { from: path.join(shell, 'resources'), to: '.', filter: ['icon.png'] }],
  },
};
if (macSign) {
  if (notaryKey) {
    process.env.APPLE_API_KEY = notaryKey.key;
    process.env.APPLE_API_KEY_ID = notaryKey.keyId;
    process.env.APPLE_API_ISSUER = notaryKey.issuer;
    delete process.env.APPLE_KEYCHAIN_PROFILE;
  } else {
    process.env.APPLE_KEYCHAIN_PROFILE = process.env.YAWBLE_NOTARY_PROFILE;
  }
  process.env.CSC_IDENTITY_AUTO_DISCOVERY = 'true';
}
const platform = { win: builder.Platform.WINDOWS, osx: builder.Platform.MAC, linux: builder.Platform.LINUX }[os];
rmSync(out, { recursive: true, force: true });
const files = await builder.build({ targets: platform.createTarget(null, arch), config, publish: 'never', projectDir: here });
const installers = files.filter((f) => !f.endsWith('.blockmap') && !f.endsWith('.yml'));
// The app as the installer holds it, after resource editing and signing: its fuses are set, and where Electron
// validates the archive (Windows, macOS) its integrity record is app.asar's real header hash. Files are read; nothing runs.
{
  if (!packedApp) throw new Error('electron-builder packed no app, so its fuses are not set');
  const { fuses } = await verifyPackagedApp(packedApp, os);
  console.log(`\nfuses: ${Object.entries(fuses).map(([n, v]) => `${n}=${v}`).join(', ')}`);
  console.log(validatesIntegrity(os) ? 'integrity: the app carries the header hash of app.asar and validates it at start' : 'integrity: Electron does not validate app.asar on Linux');
}
if (signing) {
  if (signing.failures.length > 0) throw new Error(`signing failed for ${signing.failures.length} file(s) packed into the installer: ${signing.failures.join(', ')}`);
  // electron-builder logs a file it could not sign and carries on; every file that ships is checked here instead.
  const checked = signing.verifyAll([path.join(out, archName === 'x64' ? 'win-unpacked' : `win-${archName}-unpacked`), ...installers]);
  console.log(`\nsigned: all ${checked} .exe and .dll files and the installer carry a valid signature`);
  const { createHash } = await import('node:crypto');
  const sums = installers.map((f) => `${createHash('sha256').update(readFileSync(f)).digest('hex')}  ${path.basename(f)}`).join('\n') + '\n';
  writeFileSync(path.join(out, 'SHA256SUMS'), sums);
}
if (macSign) {
  // Gatekeeper's own verdict on what ships: the signed, notarized, stapled app, and the stapled ticket on it.
  const app = path.join(out, `mac-${archName}`, 'Yawble.app');
  run('codesign', ['--verify', '--deep', '--strict', '--verbose=2', app]);
  // Every Mach-O under core and bin by itself: verified, our Team ID (the app's, which is the publisher's), hardened runtime.
  const checkedFiles = macSignatures.verifyFiles(app, { teamId: macSignatures.expectedTeamId(app, repo) });
  console.log(`\nsigned: ${checkedFiles.length} Mach-O file(s) under core and bin each verify, carry the publisher's Team ID and the hardened runtime`);
  run('spctl', ['--assess', '--type', 'execute', '--verbose=2', app]);
  run('xcrun', ['stapler', 'validate', app]);
  // The disk image itself: notarized and stapled as well, so Gatekeeper accepts it before it is opened, even offline.
  const dmg = installers.find((f) => f.endsWith('.dmg'));
  if (!dmg) throw new Error('the Mac build wrote no .dmg');
  run('xcrun', ['notarytool', 'submit', dmg, ...notaryArgs(), '--wait']);
  run('xcrun', ['stapler', 'staple', dmg]);
  run('xcrun', ['stapler', 'validate', dmg]);
  run('spctl', ['--assess', '--type', 'open', '--context', 'context:primary-signature', '--verbose=2', dmg]);
  const { createHash } = await import('node:crypto');
  const sums = installers.map((f) => `${createHash('sha256').update(readFileSync(f)).digest('hex')}  ${path.basename(f)}`).join('\n') + '\n';
  writeFileSync(path.join(out, 'SHA256SUMS-mac'), sums);
}
if (os === 'linux') {
  // The Linux release's own checksum file (the Windows updater reads SHA256SUMS, which this never touches).
  const { createHash } = await import('node:crypto');
  const tarballs = installers.filter((f) => f.endsWith('.tar.gz'));
  const sums = tarballs.map((f) => `${createHash('sha256').update(readFileSync(f)).digest('hex')}  ${path.basename(f)}`).join('\n') + '\n';
  writeFileSync(path.join(out, 'SHA256SUMS-linux'), sums);
}
console.log('\ninstallers:');
for (const f of installers) {
  console.log(`  ${path.relative(repo, f)}  ${(statSync(f).size / 1048576).toFixed(1)} MiB`);
}
