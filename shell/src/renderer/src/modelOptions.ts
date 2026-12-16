import type { AgentModelList } from '../../shared/coreTypes';

/** One option of a model picker: the model, where it comes from (core's `from`, "" = not said) and its hint ("" = none). */
export interface ModelOption { model: string; from: string; hint: string; /** Why the organization's policy leaves it out ("Not allowed by Acme"); absent: pickable. */ notAllowed?: string }

/** A picker's options from agents.models: its items with their fromLabel, or (an older core, no items) its models with no hint. */
export function modelOptions(list: AgentModelList | null | undefined): ModelOption[] {
  if (!list) return [];
  const items = Array.isArray(list.items) ? list.items.filter((i) => i && typeof i.model === 'string' && i.model.trim()) : [];
  if (items.length) {
    const seen = new Set<string>();
    return items
      .filter((i) => { if (seen.has(i.model)) return false; seen.add(i.model); return true; })
      .map((i) => ({ model: i.model, from: i.from ?? '', hint: (i.fromLabel ?? '').trim(), ...reasonOf(i.notAllowed ?? list.notAllowed) }));
  }
  return (list.models ?? []).map((m) => ({ model: m, from: '', hint: '', ...reasonOf(list.notAllowed) }));
}

function reasonOf(r: string | null | undefined): { notAllowed?: string } {
  return typeof r === 'string' && r.trim() ? { notAllowed: r.trim() } : {};
}

/**
 * Whether the agent still offers a stored model name, by agents.models: not one of its retired names (trimmed, in any
 * letter case), and, when the CLI gave its own listing (listed), one of its models (exact case). Without a listing any
 * other name stands (Custom… text). "" = the default.
 */
export function isOffered(list: AgentModelList | null | undefined, model: string): boolean {
  const m = model.trim();
  if (!m || !list) return true;
  if (isRetired(list.retired, m)) return false;
  return !list.listed || (list.models ?? []).includes(m);
}

/** Whether a trimmed name is one of the retired names, ignoring letter case. */
function isRetired(retired: unknown, m: string): boolean {
  if (!Array.isArray(retired)) return false;
  const lower = m.toLowerCase();
  return retired.some((r) => typeof r === 'string' && r.trim().toLowerCase() === lower);
}

/** A stored name the agent no longer offers, as a picker shows it (trimmed). */
export function notOfferedText(model: string): string {
  return `${model.trim()} (no longer offered)`;
}

/** The option's text: the model, then its small hint ("gpt-6.1-sol · from your Codex settings", "opus · built-in"). */
export function modelOptionText(o: ModelOption): string {
  const base = !o.hint ? o.model : o.from === 'builtin' ? `${o.model} · ${o.hint}` : `${o.model} · from ${o.hint}`;
  return o.notAllowed ? `${base} · ${o.notAllowed}` : base;
}
