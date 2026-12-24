// The .NET runtime an installer ships. Releases carry their own copy of the runtime, taken from the SDK that builds them,
// so an old SDK would ship an old, vulnerable runtime. This module holds the minimum once and checks a staged build
// against it (packaging/build.mjs runs it before signing and packaging, with and without --skip-stage). Pure: it reads
// files it is given and writes nothing but the record.
//
// Two kinds of staged program:
//   core/     self-contained: the runtime is copied beside yawble-core, and yawble-core.runtimeconfig.json lists it under
//             includedFrameworks.
//   native    Native AOT (bridge, grok-auth, guardcheck, run, companion, the dotnet wrapper): the runtime is compiled in, from
//             the Microsoft.NETCore.App.Runtime.NativeAOT.<rid> pack the SDK restored for that publish. That pack's version is
//             recorded in the project's obj/project.assets.json (downloadDependencies); the build copies it to a record
//             beside the stage, which does not ship.
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';

export const MINIMUM_RUNTIME = '10.0.16';
export const RECORD_NAME = 'dotnet-runtime.json';

const VERSION = /^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$/;

/** { numbers: [major, minor, patch], pre: string|null } for "10.0.16" or "10.0.17-rc.1.25101.3", else null. */
export function parseVersion(text) {
  if (typeof text !== 'string') return null;
  const m = VERSION.exec(text.trim());
  if (!m) return null;
  const numbers = [m[1], m[2], m[3]].map(Number);
  if (!numbers.every(Number.isSafeInteger)) return null;
  return { numbers, pre: m[4] ?? null };
}

/** Negative when a is older than b, 0 when equal, positive when newer. Numbers compare as numbers; a prerelease is older than its release. */
export function compareVersions(a, b) {
  const x = parseVersion(a);
  const y = parseVersion(b);
  if (!x || !y) throw new Error(`cannot compare ${a} with ${b}`);
  for (let i = 0; i < 3; i++) if (x.numbers[i] !== y.numbers[i]) return x.numbers[i] - y.numbers[i];
  if (x.pre === y.pre) return 0;
  if (x.pre === null) return 1;
  if (y.pre === null) return -1;
  const xs = x.pre.split('.');
  const ys = y.pre.split('.');
  for (let i = 0; i < Math.max(xs.length, ys.length); i++) {
    if (xs[i] === undefined) return -1;
    if (ys[i] === undefined) return 1;
    const xn = /^\d+$/.test(xs[i]);
    const yn = /^\d+$/.test(ys[i]);
    if (xn && yn) { if (Number(xs[i]) !== Number(ys[i])) return Number(xs[i]) - Number(ys[i]); }
    else if (xn !== yn) return xn ? -1 : 1;
    else if (xs[i] !== ys[i]) return xs[i] < ys[i] ? -1 : 1;
  }
  return 0;
}

const tail = () => `Update the .NET SDK on this computer to one that carries runtime ${MINIMUM_RUNTIME} or later, and build again.`;

/** The refusal text for one program: what was found (a version, or why none could be read), the minimum, and what to do. */
export function refusal(program, found, why) {
  return found
    ? `${program} was built with .NET runtime ${found}, below the minimum ${MINIMUM_RUNTIME}. ${tail()}`
    : `${program}: the .NET runtime version cannot be read (${why}); the minimum is ${MINIMUM_RUNTIME}. ${tail()}`;
}

function readJson(file) {
  if (!existsSync(file)) return { why: `${file} is missing` };
  try {
    return { value: JSON.parse(readFileSync(file, 'utf8')) };
  } catch (e) {
    return { why: `${file} is not valid JSON: ${e.message}` };
  }
}

/** Refusals (an array of text, empty when fine) for the frameworks a self-contained core carries. EVERY listed framework is checked. */
export function checkCoreRuntimeConfig(file, program = 'yawble-core') {
  const { value, why } = readJson(file);
  if (why) return [refusal(program, null, why)];
  const frameworks = value?.runtimeOptions?.includedFrameworks;
  if (!Array.isArray(frameworks) || frameworks.length === 0) return [refusal(program, null, 'runtimeconfig.json lists no includedFrameworks')];
  const problems = [];
  for (const f of frameworks) {
    const label = `${program} (${typeof f?.name === 'string' ? f.name : 'a framework'})`;
    const version = typeof f?.version === 'string' ? f.version : null;
    if (!parseVersion(version)) problems.push(refusal(label, null, `version ${JSON.stringify(f?.version)} is not a version`));
    else if (compareVersions(version, MINIMUM_RUNTIME) < 0) problems.push(refusal(label, version));
  }
  return problems;
}

/** The runtime pack version a NuGet range names: "[10.0.16, 10.0.16]", "[10.0.16]" or "10.0.16". Null for anything else. */
export function rangeVersion(range) {
  if (typeof range !== 'string') return null;
  const m = /^\s*\[?\s*([^,\s\]\[()]+)\s*(?:,\s*([^,\s\]\[()]+)\s*)?\]?\s*$/.exec(range);
  if (!m) return null;
  if (m[2] !== undefined && m[2] !== m[1]) return null; // a real range is not one version
  return parseVersion(m[1]) ? m[1] : null;
}

/** The Native AOT runtime pack a project restored for rid: { pack, version }, or { why }. Reads obj/project.assets.json. */
export function nativeRuntimeOfProject(projectDir, rid) {
  const file = path.join(projectDir, 'obj', 'project.assets.json');
  const { value, why } = readJson(file);
  if (why) return { why };
  const pack = `Microsoft.NETCore.App.Runtime.NativeAOT.${rid}`;
  const frameworks = Object.values(value?.project?.frameworks ?? {});
  const hits = frameworks.flatMap((f) => (Array.isArray(f?.downloadDependencies) ? f.downloadDependencies : []))
    .filter((d) => typeof d?.name === 'string' && d.name.toLowerCase() === pack.toLowerCase());
  if (hits.length === 0) return { why: `${file} lists no ${pack}` };
  const versions = [...new Set(hits.map((d) => rangeVersion(d.version)))];
  if (versions.length !== 1 || versions[0] === null) return { why: `${file} has no single version for ${pack}` };
  return { pack, version: versions[0] };
}

/** Writes the record of what each Native AOT program was built with: programs is [{ name, project }] (project is a folder). Returns the record. */
export function writeRecord(recordFile, rid, programs) {
  const record = { rid, minimum: MINIMUM_RUNTIME, programs: {} };
  for (const p of programs) {
    const r = nativeRuntimeOfProject(p.project, rid);
    record.programs[p.name] = r.why ? { error: r.why } : { pack: r.pack, version: r.version };
  }
  writeFileSync(recordFile, `${JSON.stringify(record, null, 2)}\n`);
  return record;
}

/** Refusals for the Native AOT programs: each must be in the stage and in the record, with a version at or above the minimum. */
export function checkNativeRecord(recordFile, programs) {
  const { value, why } = readJson(recordFile);
  if (why) return programs.map((p) => refusal(p.name, null, `no record of what it was built with: ${why}; stage again (without --skip-stage)`));
  const problems = [];
  for (const p of programs) {
    if (!existsSync(p.file)) { problems.push(refusal(p.name, null, `${p.file} is missing`)); continue; }
    const entry = value?.programs?.[p.name];
    if (!entry) { problems.push(refusal(p.name, null, `the record at ${recordFile} has no entry for it`)); continue; }
    if (typeof entry.version !== 'string' || !parseVersion(entry.version)) { problems.push(refusal(p.name, null, entry.error ?? 'the record has no readable version')); continue; }
    if (compareVersions(entry.version, MINIMUM_RUNTIME) < 0) problems.push(refusal(p.name, entry.version));
  }
  return problems;
}

/** The whole check on a stage folder: core and native programs. Throws one Error naming every program that fails. programs: [{ name, file }]. */
export function assertStageRuntime({ stage, programs }) {
  const problems = [
    ...checkCoreRuntimeConfig(path.join(stage, 'core', 'yawble-core.runtimeconfig.json')),
    ...checkNativeRecord(path.join(stage, RECORD_NAME), programs),
  ];
  if (problems.length) throw new Error(problems.join('\n'));
}
