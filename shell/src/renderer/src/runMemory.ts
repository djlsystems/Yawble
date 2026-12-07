// Memory for agent runs (Settings > Guardrails > Limits): the value as typed with its unit, and back to the MB the core
// keeps (app.runMemoryMb). The refusals are the core's words, so the dialog says them before Save.

export type MemoryUnit = 'GB' | 'MB';
export const MemoryUnits: readonly MemoryUnit[] = ['GB', 'MB'];
const MbPerGb = 1024;
/** The least the core takes (1 GB). */
export const RunMemoryMinMb = MbPerGb;

/** MB as GB in words: a whole number when it is one, else one decimal (16384 -> "16", 9830 -> "9.6"). */
export function gbText(mb: number): string {
  const gb = mb / MbPerGb;
  return Number.isInteger(gb) ? String(gb) : gb.toFixed(1);
}

/** A stored value as the field shows it: GB when that reads exactly (to one decimal), else MB; null shows empty in GB. */
export function memoryToField(mb: number | null | undefined): { value: string; unit: MemoryUnit } {
  if (mb == null || !Number.isFinite(mb)) return { value: '', unit: 'GB' };
  const tenths = (mb * 10) / MbPerGb;
  return Number.isInteger(tenths) ? { value: String(tenths / 10), unit: 'GB' } : { value: String(mb), unit: 'MB' };
}

/** What is typed, in MB (rounded to a whole MB); null when empty (the default); NaN when it is not a number. */
export function fieldToMb(text: string, unit: MemoryUnit): number | null {
  const t = text.trim();
  if (t === '') return null;
  const n = Number(t);
  if (!Number.isFinite(n)) return NaN;
  return Math.round(unit === 'GB' ? n * MbPerGb : n);
}

/** A unit switch keeps the amount: 2 GB -> 2048 MB; 1536 MB -> 1.5 GB. Text that is no number stays as typed. */
export function switchUnit(text: string, from: MemoryUnit, to: MemoryUnit): string {
  if (from === to) return text;
  const mb = fieldToMb(text, from);
  if (mb === null || Number.isNaN(mb)) return text;
  if (to === 'MB') return String(mb);
  const gb = mb / MbPerGb;
  return String(Number.isInteger(gb * 10) ? gb : Number(gb.toFixed(2)));
}

/** Why the core would refuse a value (its own words), or null when it takes it. Empty (null) is always taken: the default. */
export function runMemoryProblem(mb: number | null, machineMb: number | null | undefined): string | null {
  if (mb === null) return null;
  if (Number.isNaN(mb)) return 'Memory for agent runs: a number of GB or MB.';
  if (mb < RunMemoryMinMb) return 'Memory for agent runs must be at least 1 GB.';
  if (machineMb != null && Number.isFinite(machineMb) && mb > machineMb) {
    return `Memory for agent runs can't be more than this computer's memory (${gbText(machineMb)} GB).`;
  }
  return null;
}

/** The empty field's words: "default: 9.6 GB (60% of this computer)". */
export function runMemoryPlaceholder(defaultMb: number | null | undefined): string {
  return defaultMb != null && Number.isFinite(defaultMb) ? `default: ${gbText(defaultMb)} GB (60% of this computer)` : 'default: 60% of this computer';
}
