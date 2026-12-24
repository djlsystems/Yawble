// The Mach-O files this build adds to the Mac app (Contents/Resources/core and bin), and what is done to their code
// signatures, for both ways of building: the ad-hoc signed dev build and the Developer ID build (--sign).
//
// A file the .NET runtime ships (libclrgc.dylib and others) arrives signed by Microsoft, and `codesign --force` cannot
// replace that signature ("timestamps differ"). So afterPack removes the signature of every such file first, and the
// signing that follows (ours, or electron-builder's through @electron/osx-sign) starts from unsigned files. Afterwards
// every one of them is verified by itself.
//
// `codesign` is a parameter everywhere, so tests pass a fake: (args: string[]) => { status, stdout, stderr }.
const { spawnSync } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');

/** The folders under Contents/Resources that hold the files we add. Electron's own frameworks and helpers are never listed. */
const PAYLOAD_DIRS = ['core', 'bin'];

const MACH_O_MAGIC = [0xfeedfacf, 0xcffaedfe, 0xfeedface, 0xcefaedfe];
const FAT_MAGIC = 0xcafebabe; // also the first word of a Java class file; a fat header counts a few architectures

/** True when the file starts like a Mach-O program or library (thin or universal). */
function isMachO(file) {
  const fd = fs.openSync(file, 'r');
  try {
    const b = Buffer.alloc(8);
    if (fs.readSync(fd, b, 0, 8, 0) < 8) return false;
    const magic = b.readUInt32BE(0);
    if (MACH_O_MAGIC.includes(magic)) return true;
    return magic === FAT_MAGIC && b.readUInt32BE(4) < 20;
  } finally {
    fs.closeSync(fd);
  }
}

function* walk(dir) {
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
    const p = path.join(dir, e.name);
    if (e.isDirectory()) yield* walk(p);
    else if (e.isFile()) yield p; // a symbolic link is neither: it is not followed and not listed
  }
}

/** Every Mach-O file under the app's Contents/Resources/core and bin, sorted. A missing folder is an error: the payload is not there. */
function payloadFiles(app) {
  const files = [];
  for (const sub of PAYLOAD_DIRS) {
    const dir = path.join(app, 'Contents', 'Resources', sub);
    if (!fs.existsSync(dir)) throw new Error(`the packed app has no ${path.join('Contents', 'Resources', sub)} (${dir})`);
    for (const f of walk(dir)) if (isMachO(f)) files.push(f);
  }
  return files.sort();
}

/** The default codesign: the real tool, both output streams captured. */
function realCodesign(args) {
  const r = spawnSync('codesign', args, { encoding: 'utf8', maxBuffer: 16 * 1024 * 1024 });
  if (r.error) return { status: -1, stdout: '', stderr: `codesign could not run: ${r.error.message}` };
  return { status: r.status ?? -1, stdout: r.stdout ?? '', stderr: r.stderr ?? '' };
}

const words = (r) => `${r.stderr ?? ''}${r.stdout ?? ''}`.trim();

/** Runs codesign; a failure throws an error that names the file and carries codesign's own words. */
function runCodesign(codesign, args, file) {
  const r = codesign(args);
  if (r.status !== 0) {
    throw new Error(`codesign ${args.join(' ')} failed for ${file} (exit ${r.status}): ${words(r) || '(no output)'}`);
  }
  return r;
}

/**
 * A hard link from the stage would make a change to the app's file a change to the staged one (electron-builder links
 * extraResources when USE_HARD_LINKS is true). Such a file gets its own copy before anything is written to it.
 */
function ownCopy(file, linksOf = (f) => fs.statSync(f).nlink) {
  if (linksOf(file) <= 1) return false;
  const tmp = `${file}.own`;
  fs.copyFileSync(file, tmp);
  fs.renameSync(tmp, file);
  return true;
}

const NOT_SIGNED = /not signed at all/i;

/**
 * Removes the signature of every Mach-O under core and bin. A file with no signature is counted, not an error; any
 * other failure stops with the file named. Returns { removed, alreadyUnsigned, files }.
 */
function removeSignatures(app, { codesign = realCodesign, linksOf } = {}) {
  const files = payloadFiles(app);
  let removed = 0;
  let alreadyUnsigned = 0;
  for (const f of files) {
    ownCopy(f, linksOf);
    const args = ['--remove-signature', f];
    const r = codesign(args);
    if (r.status === 0) removed++;
    else if (NOT_SIGNED.test(words(r))) alreadyUnsigned++;
    else throw new Error(`codesign ${args.join(' ')} failed for ${f} (exit ${r.status}): ${words(r) || '(no output)'}`);
  }
  return { removed, alreadyUnsigned, files };
}

/** Ad-hoc signs the files under core and bin, then the app. The files were unsigned by removeSignatures. */
function signAdhoc(app, { codesign = realCodesign } = {}) {
  const files = payloadFiles(app);
  for (const f of files) runCodesign(codesign, ['--force', '--sign', '-', f], f);
  runCodesign(codesign, ['--force', '--sign', '-', '--deep', app], app);
  return files;
}

/** The fields of `codesign --display --verbose=4`: the Team ID and the code directory's flag names. */
function parseDisplay(text) {
  const team = /^TeamIdentifier=(.*)$/m.exec(text)?.[1]?.trim() ?? '';
  const flags = /flags=0x[0-9a-f]+\(([^)]*)\)/i.exec(text)?.[1]?.split(',').map((s) => s.trim()).filter(Boolean) ?? [];
  return { team, flags };
}

/** True for a Team ID codesign printed: "not set" (ad hoc, unsigned) and nothing are not. */
const isTeamId = (t) => /^[A-Z0-9]{10}$/.test(t);

/** The Team ID of a signed file or app, from codesign's own output. */
function teamIdOf(target, { codesign = realCodesign } = {}) {
  const r = runCodesign(codesign, ['--display', '--verbose=4', target], target);
  return parseDisplay(words(r)).team;
}

/**
 * After signing: every Mach-O under core and bin is verified by itself (a file with no signature fails and is named).
 * With `teamId`, each must also carry that Team ID and the hardened runtime flag, as codesign prints them.
 * Returns the files checked.
 */
function verifyFiles(app, { codesign = realCodesign, teamId } = {}) {
  if (teamId !== undefined && !isTeamId(teamId)) throw new Error(`the expected Team ID is "${teamId}", not a Team ID`);
  const files = payloadFiles(app);
  const problems = [];
  for (const f of files) {
    const v = codesign(['--verify', '--strict', '--verbose=2', f]);
    if (v.status !== 0) {
      problems.push(`${f}: codesign --verify failed (exit ${v.status}): ${words(v) || '(no output)'}`);
      continue;
    }
    if (teamId === undefined) continue;
    const d = codesign(['--display', '--verbose=4', f]);
    if (d.status !== 0) {
      problems.push(`${f}: codesign --display failed (exit ${d.status}): ${words(d) || '(no output)'}`);
      continue;
    }
    const { team, flags } = parseDisplay(words(d));
    if (team !== teamId) problems.push(`${f}: Team ID is "${team || 'missing'}", expected ${teamId}`);
    if (!flags.includes('runtime')) problems.push(`${f}: the hardened runtime flag is not set (flags: ${flags.join(',') || 'none'})`);
  }
  if (problems.length > 0) throw new Error(`${problems.length} file(s) under core and bin failed the signature check:\n  ${problems.join('\n  ')}`);
  return files;
}

/**
 * The Team ID a Developer ID build must carry: the app's own, which must be a real Team ID, and the publisher's constant
 * in the core (MacUpdate.PublisherTeamId, what the app's update check compares with). Both must agree.
 */
function expectedTeamId(app, repoRoot, { codesign = realCodesign } = {}) {
  const source = fs.readFileSync(path.join(repoRoot, 'core', 'src', 'Yawble.Core', 'Updates', 'MacUpdate.cs'), 'utf8');
  const publisher = /PublisherTeamId\s*=\s*"([A-Z0-9]{10})"/.exec(source)?.[1];
  if (!publisher) throw new Error('core/src/Yawble.Core/Updates/MacUpdate.cs has no PublisherTeamId constant to check the signed files against');
  const appTeam = teamIdOf(app, { codesign });
  if (!isTeamId(appTeam)) throw new Error(`the signed app ${app} has no Team ID (codesign says "${appTeam || 'missing'}")`);
  if (appTeam !== publisher) throw new Error(`the signed app ${app} has Team ID ${appTeam}, the publisher's is ${publisher}`);
  return publisher;
}

module.exports = {
  PAYLOAD_DIRS, isMachO, runCodesign, payloadFiles, removeSignatures, signAdhoc, verifyFiles, expectedTeamId, teamIdOf, parseDisplay, realCodesign,
};
