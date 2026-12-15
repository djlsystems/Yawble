// Writes the app's built-in model catalog from the live public catalog, at release time.
//   node scripts/generate-catalog-snapshot.mjs [--url <endpoint>] [--out <file>] [--from <file>]
// --from reads a saved body instead of fetching (offline and tests). Exit 0: the file was written. Exit 1: nothing was
// written (the committed snapshot stays); the release script says so and goes on.
// The body is checked like core/src/Yawble.Core/Agents/Catalog/CatalogDocument.cs checks it, and is refused whole.
import { readFileSync, writeFileSync, renameSync } from 'node:fs'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const DEFAULT_URL = 'https://cloud.yawble.ai/api/catalog/models'
const DEFAULT_OUT = join(root, 'core', 'src', 'Yawble.Core', 'Agents', 'Catalog', 'catalog-snapshot.json')
const MAX_BYTES = 2 * 1024 * 1024
const MAX_MODELS = 2000

export function validate(body) {
  const fail = (why) => { throw new Error(why) }
  if (body.length > MAX_BYTES) fail('over the size cap')
  let doc
  try { doc = JSON.parse(body) } catch { fail('not JSON') }
  if (doc === null || typeof doc !== 'object' || Array.isArray(doc)) fail('not an object')
  if (doc.schema !== 1) fail(`schema ${doc.schema} is not 1`)
  if (!Number.isInteger(doc.version) || doc.version < 0) fail('no version')
  if (!Array.isArray(doc.models) || doc.models.length === 0 || doc.models.length > MAX_MODELS) fail('models missing or too many')
  const seen = new Set()
  for (const m of doc.models) {
    if (typeof m.agent !== 'string' || typeof m.id !== 'string' || !/^[A-Za-z0-9._:/@-]{1,128}$/.test(m.id)) fail('a model has an invalid agent or id')
    if (seen.has(`${m.agent}/${m.id}`)) fail('a model is listed twice')
    seen.add(`${m.agent}/${m.id}`)
    for (const k of ['input', 'cachedInput', 'output']) {
      const v = m.price?.[k]
      if (v != null && !(typeof v === 'number' && Number.isFinite(v) && v >= 0)) fail('a price is negative or not a number')
    }
  }
  // Yawble Agent's built-in default deployment must stay offered offline.
  if (!doc.models.some((m) => m.agent === 'yawble-agent' && (m.state ?? 'active') === 'active')) fail('no active yawble-agent model')
  return doc
}

function arg(name) {
  const i = process.argv.indexOf(name)
  return i >= 0 ? process.argv[i + 1] : undefined
}

async function main() {
  const out = arg('--out') ?? DEFAULT_OUT
  const from = arg('--from')
  let body
  if (from) body = readFileSync(from, 'utf8')
  else {
    const res = await fetch(arg('--url') ?? DEFAULT_URL, { headers: { Accept: 'application/json' }, redirect: 'error', signal: AbortSignal.timeout(30000) })
    if (!res.ok) throw new Error(`the catalog answered ${res.status}`)
    body = await res.text()
  }
  const doc = validate(body)
  const temp = `${out}.tmp`
  writeFileSync(temp, JSON.stringify(doc, null, 2) + '\n')
  renameSync(temp, out)
  console.log(`catalog snapshot: version ${doc.version}, ${doc.models.length} models -> ${out}`)
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main().catch((e) => { console.error(`catalog snapshot not written: ${e.message}`); process.exit(1) })
}
