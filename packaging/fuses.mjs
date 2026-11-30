// The packaged app's Electron fuses and its archive's integrity record (build.mjs flips and checks them).
//
// Fuses are switches inside the Electron binary. They are set once, when the app is packaged and before it is signed
// (a signature covers the binary), and nothing at run time, no environment variable and no argument, changes them.
// The development run uses the unpackaged Electron from shell/node_modules, whose fuses stay as Electron ships them.
//
//   RunAsNode off                            ELECTRON_RUN_AS_NODE does not turn the app's executable into a plain Node.js.
//   EnableNodeOptionsEnvironmentVariable off NODE_OPTIONS and NODE_EXTRA_CA_CERTS are ignored.
//   EnableNodeCliInspectArguments off        --inspect and its kin (and SIGUSR1) open no debugger in the main process.
//   OnlyLoadAppFromAsar on                   the app's code comes from resources/app.asar only: no app folder beside it.
//   EnableEmbeddedAsarIntegrityValidation on Windows and macOS: Electron compares app.asar's header with the SHA-256
//                                            recorded in the executable (Windows, a resource) or Info.plist (macOS)
//                                            and stops when they differ. Electron validates on these two systems
//                                            only, so the Linux build leaves this fuse as Electron ships it.
//
// Left as Electron ships them: EnableCookieEncryption (it re-encrypts the website sessions' cookie stores with a key
// from the system's keychain, cannot be turned back, and asks for the keychain on macOS and Linux),
// GrantFileProtocolExtraPrivileges (the window is loaded from file:// and its module scripts need those privileges)
// and LoadBrowserProcessSpecificV8Snapshot (the app ships no such snapshot).
import { createHash } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import path from 'node:path';

const require = createRequire(import.meta.url);

/** The fuses the packaged app sets on an OS ('win', 'osx', 'linux'), by their @electron/fuses names. */
export function appFuses(os) {
  return {
    RunAsNode: false,
    EnableNodeOptionsEnvironmentVariable: false,
    EnableNodeCliInspectArguments: false,
    OnlyLoadAppFromAsar: true,
    ...(os === 'linux' ? {} : { EnableEmbeddedAsarIntegrityValidation: true }),
  };
}

/** Whether Electron checks app.asar against an integrity record on this OS. */
export const validatesIntegrity = (os) => os !== 'linux';

/**
 * Sets the app's fuses in a packaged Electron: the executable (Windows, Linux) or the .app bundle (macOS). Run before
 * any signing: it changes the binary.
 */
export async function flipAppFuses(binary, os) {
  const { flipFuses, FuseVersion, FuseV1Options } = require('@electron/fuses');
  const config = { version: FuseVersion.V1 };
  for (const [name, on] of Object.entries(appFuses(os))) config[FuseV1Options[name]] = on;
  await flipFuses(binary, config);
}

/** Every fuse the binary has, by name: true (on), false (off), or 'removed' / 'inherit' as Electron marks it. */
export async function readFuses(binary) {
  const { getCurrentFuseWire, FuseV1Options } = require('@electron/fuses');
  // A fuse's byte in the binary: the characters '1' and '0', 'r' for one Electron has removed, 0x90 for one that inherits.
  const states = { 0x31: true, 0x30: false, 0x72: 'removed', 0x90: 'inherit' };
  const wire = await getCurrentFuseWire(binary);
  const fuses = {};
  for (const [index, state] of Object.entries(wire)) {
    const name = FuseV1Options[index];
    if (name === undefined) continue; // "version", and fuses newer than this @electron/fuses knows
    fuses[name] = states[state] ?? String(state);
  }
  return fuses;
}

/** The folder that holds app.asar: resources beside the executable, or Contents/Resources in the .app bundle. */
export const resourcesDir = (binary, os) => (os === 'osx' ? path.join(binary, 'Contents', 'Resources') : path.join(path.dirname(binary), 'resources'));

/** What Electron hashes to validate an archive: the SHA-256 of its header, in hex. */
export function asarHeaderHash(asar) {
  const { getRawHeader } = require('@electron/asar');
  return createHash('sha256').update(getRawHeader(asar).headerString).digest('hex');
}

/**
 * The integrity record for app.asar that the packaged app carries, { algorithm, hash }, or null when it has none.
 * Windows: the executable's resource of type "Integrity" named "ElectronAsar", a JSON list of { file, alg, value }.
 * macOS: Info.plist's ElectronAsarIntegrity, keyed by the archive's path inside Contents.
 */
export function integrityRecord(binary, os) {
  if (os === 'win') {
    const { NtExecutable, NtExecutableResource } = require('resedit');
    const resources = NtExecutableResource.from(NtExecutable.from(readFileSync(binary), { ignoreCert: true }));
    const entry = resources.entries.find((e) => String(e.type).toUpperCase() === 'INTEGRITY' && String(e.id).toUpperCase() === 'ELECTRONASAR');
    if (!entry) return null;
    const list = JSON.parse(Buffer.from(entry.bin).toString('utf8'));
    const item = list.find((i) => String(i.file).replaceAll('/', '\\').toLowerCase() === 'resources\\app.asar');
    return item ? { algorithm: item.alg, hash: item.value } : null;
  }
  if (os === 'osx') {
    const plist = require('plist');
    const info = plist.parse(readFileSync(path.join(binary, 'Contents', 'Info.plist'), 'utf8'));
    const item = info.ElectronAsarIntegrity?.['Resources/app.asar'];
    return item ? { algorithm: item.algorithm, hash: item.hash } : null;
  }
  return null;
}

/**
 * Checks a packaged app as it ships (after resource editing and signing): every fuse of appFuses(os) has its state,
 * app.asar is there, and where Electron validates it, the integrity record equals the archive's real header hash.
 * Reads files only; nothing is started. Throws with every difference; returns what it read.
 */
export async function verifyPackagedApp(binary, os) {
  const problems = [];
  const fuses = await readFuses(binary);
  for (const [name, want] of Object.entries(appFuses(os))) {
    if (fuses[name] !== want) problems.push(`the fuse ${name} is ${fuses[name]}, not ${want}`);
  }
  const asar = path.join(resourcesDir(binary, os), 'app.asar');
  let integrity = null;
  if (!existsSync(asar)) problems.push(`there is no ${asar}`);
  else if (validatesIntegrity(os)) {
    const hash = asarHeaderHash(asar);
    integrity = integrityRecord(binary, os);
    if (!integrity) problems.push('the app carries no integrity record for app.asar');
    else if (String(integrity.algorithm).toUpperCase() !== 'SHA256' || String(integrity.hash).toLowerCase() !== hash) {
      problems.push(`the integrity record (${integrity.algorithm} ${integrity.hash}) is not app.asar's header hash (SHA256 ${hash})`);
    }
  }
  if (problems.length > 0) throw new Error(`${binary}: ${problems.join('; ')}`);
  return { fuses, integrity };
}
