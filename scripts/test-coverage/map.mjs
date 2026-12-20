// Reads Cobertura coverage XML and builds the file -> test classes map.
import fs from 'node:fs';
import path from 'node:path';

const decode = (s) =>
  s
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&quot;/g, '"')
    .replace(/&apos;/g, "'")
    .replace(/&amp;/g, '&');

const attr = (tag, name) => {
  const m = new RegExp(`\\s${name}\\s*=\\s*(?:"([^"]*)"|'([^']*)')`).exec(tag);
  return m ? decode(m[1] ?? m[2]) : null;
};

const isAbsolute = (p) => /^[A-Za-z]:\//.test(p) || p.startsWith('/');

// Normalizes to forward slashes with "." and ".." resolved; keeps a drive prefix or leading slash.
function normalize(p) {
  const s = p.replace(/\\/g, '/');
  const drive = /^[A-Za-z]:/.exec(s);
  const rest = drive ? s.slice(2) : s;
  const lead = rest.startsWith('/') ? '/' : '';
  const out = [];
  for (const part of rest.split('/')) {
    if (part === '' || part === '.') continue;
    if (part === '..') out.pop();
    else out.push(part);
  }
  return (drive ? drive[0] : '') + lead + out.join('/');
}

// Repo-relative path with forward slashes, or null when the path is outside the repo.
function relativeToRoot(full, root) {
  const f = normalize(full);
  const r = normalize(root).replace(/\/+$/, '');
  const caseless = /^[A-Za-z]:/.test(r);
  const fc = caseless ? f.toLowerCase() : f;
  const rc = caseless ? r.toLowerCase() : r;
  if (!fc.startsWith(rc + '/')) return null;
  return f.slice(r.length + 1);
}

export function readCobertura(xmlText, repoRoot) {
  const sources = [...xmlText.matchAll(/<source>([\s\S]*?)<\/source>/g)].map((m) => decode(m[1].trim()));
  const result = new Map();
  for (const cm of xmlText.matchAll(/<class\b([^>]*?)(\/>|>([\s\S]*?)<\/class>)/g)) {
    const filename = attr(cm[1], 'filename');
    if (filename === null) continue;
    const name = filename.replace(/\\/g, '/');
    const candidates = isAbsolute(name) ? [name] : sources.map((s) => `${s}/${name}`);
    let rel = null;
    for (const c of candidates) {
      rel = relativeToRoot(c, repoRoot);
      if (rel !== null) break;
    }
    if (rel === null) continue;
    const covered = new Set();
    for (const lm of (cm[3] ?? '').matchAll(/<line\b([^>]*?)\/?>/g)) {
      const n = Number(attr(lm[1], 'number'));
      const hits = Number(attr(lm[1], 'hits'));
      if (Number.isInteger(n) && hits > 0) covered.add(n);
    }
    if (!result.has(rel)) result.set(rel, new Set());
    for (const n of covered) result.get(rel).add(n);
  }
  return result;
}

const byCode = (a, b) => (a < b ? -1 : a > b ? 1 : 0);

export function buildMap({ commit, date, perClass }) {
  const files = {};
  const lines = {};
  const alwaysRun = [];
  for (const { cls, files: classFiles, error } of perClass) {
    if (classFiles === null) {
      alwaysRun.push({ class: cls, reason: error ?? 'no coverage' });
      continue;
    }
    lines[cls] = {};
    for (const [file, set] of classFiles) {
      (files[file] ??= []).push(cls);
      lines[cls][file] = [...set].sort((a, b) => a - b);
    }
  }
  for (const file of Object.keys(files)) files[file].sort(byCode);
  const map = { schema: 1, commit, date, classes: perClass.length, files, alwaysRun };
  return { map, lines };
}

function sortKeys(value) {
  if (Array.isArray(value)) return value.map(sortKeys);
  if (value && typeof value === 'object') {
    const out = {};
    for (const k of Object.keys(value).sort(byCode)) out[k] = sortKeys(value[k]);
    return out;
  }
  return value;
}

export function writeMap(map, filePath) {
  fs.mkdirSync(path.dirname(path.resolve(filePath)), { recursive: true });
  fs.writeFileSync(filePath, JSON.stringify(sortKeys(map), null, 2) + '\n');
}
