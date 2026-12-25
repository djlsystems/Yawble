import type { Connection, McpEnvInput, McpServerInfo, ReadyField, ReadyItem } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';
import { errorText } from './api';

// Values typed into the "Ready on this computer" box. The value goes into the row the item names by its id, with the save the
// Integrations page uses for that kind; the row is read just before, and what is not typed is sent as the row has it. A value
// is never kept after the save, logged, or shown again, not even inside a refusal.

/** The key of an item for a list: an item of today has none beyond its words, one the move wrote is tied to its row. */
export function readyKey(it: ReadyItem, index: number): string {
  return it.what && typeof it.id === 'number' ? `${it.what}:${it.sort ?? ''}:${it.id}` : `${it.kind}:${it.name}:${index}`;
}

/** Whether a Connection's kind can be saved with some secrets from here: the keys its save takes. */
function savableKeys(kind: string | undefined): ((key: string) => boolean) | null {
  if (kind === 'secret') return () => true;
  if (kind === 'email') return (k) => k === 'password';
  if (kind === 'oauth') return (k) => k === 'client_secret';
  return null; // a website login has no secret to type
}

/** Whether the item's fields can be typed here, and so shown as inputs; else the item stays text with its fix. */
export function fieldsTypable(it: ReadyItem): boolean {
  if (!it.fields?.length || typeof it.id !== 'number') return false;
  if (it.what === 'mcpEnv') return true;
  if (it.what !== 'connection') return false;
  const ok = savableKeys(it.connectionKind);
  return !!ok && it.fields.every((f) => ok(f.key));
}

/** What the person typed that is not empty, for the fields the item has now. */
export function filledValues(fields: readonly ReadyField[] | undefined, typed: Record<string, string>): Record<string, string> {
  const out: Record<string, string> = {};
  for (const f of fields ?? []) if (typeof typed[f.key] === 'string' && typed[f.key].length > 0) out[f.key] = typed[f.key];
  return out;
}

/** For an MCP server's variables: the secret fields of the item still empty. The server saves its secrets together, so none may stay empty. Other items: none. */
export function missingSecrets(it: ReadyItem, typed: Record<string, string>): ReadyField[] {
  if (it.what !== 'mcpEnv') return [];
  const filled = filledValues(it.fields, typed);
  return (it.fields ?? []).filter((f) => f.secret && filled[f.key] === undefined);
}

/** Whether a save can be sent now: something typed, and for an MCP server every secret field filled. */
export function canSaveReady(it: ReadyItem, typed: Record<string, string>): boolean {
  return Object.keys(filledValues(it.fields, typed)).length > 0 && missingSecrets(it, typed).length === 0;
}

/** A refusal's words without any typed value in them. */
export function withoutValues(text: string, values: Record<string, string>): string {
  let out = text;
  for (const v of Object.values(values)) {
    if (v.length >= 3) out = out.split(v).join('•••');
    else out = out.split(/(\W+)/).map((part) => (part === v ? '•••' : part)).join('');
  }
  return out;
}

export class ReadyValueGone extends Error {}

/**
 * Saves the typed values into the row the item names. Reads the row first; throws ReadyValueGone when it is gone or no
 * longer has the field. Nothing is sent when nothing was typed. Returns whether a save was sent.
 */
export async function saveReadyValues(api: YawbleApi, item: ReadyItem, typed: Record<string, string>): Promise<boolean> {
  const values = filledValues(item.fields, typed);
  if (!canSaveReady(item, typed) || typeof item.id !== 'number') return false;
  let masked: string | undefined;
  try {
    if (item.what === 'connection') return await saveConnection(api, item, values);
    if (item.what === 'mcpEnv') return await saveMcpEnv(api, item, values);
  } catch (e) {
    if (e instanceof ReadyValueGone) throw e;
    masked = withoutValues(errorText(e), values);
  }
  // Thrown outside the catch with no cause: the original error can hold the typed secret.
  if (masked !== undefined) throw new Error(masked);
  return false;
}

async function saveConnection(api: YawbleApi, item: ReadyItem, values: Record<string, string>): Promise<boolean> {
  const row: Connection | undefined = (await api.call('integrations.connections', {})).find((c) => c.id === item.id);
  if (!row) throw new ReadyValueGone(`The Connection ${item.name} is no longer here. Nothing was saved.`);
  const ok = savableKeys(row.kind);
  const keys = Object.keys(values);
  if (!ok || !keys.every(ok)) throw new ReadyValueGone(`The Connection ${item.name} cannot be filled in here. Open it in Settings, Integrations, Connections.`);
  if (!keys.every((k) => row.fields.some((f) => f.key === k))) throw new ReadyValueGone(`The Connection ${item.name} has no such field now. Nothing was saved.`);
  if (row.kind === 'email') { await api.call('integrations.connectionSave', { kind: 'email', id: row.id, password: values.password }); return true; }
  if (row.kind === 'oauth') { await api.call('integrations.connectionSave', { id: row.id, secrets: { client_secret: values.client_secret } }); return true; }
  // A key or token Connection is saved with every field it has: a secret field the save does not list is deleted.
  const secrets: Record<string, string> = {};
  const fields = row.fields.map((f) => {
    if (f.secret) { if (values[f.key] !== undefined) secrets[f.key] = values[f.key]; return { key: f.key, label: f.label, secret: true }; }
    return { key: f.key, label: f.label, secret: false, value: values[f.key] ?? f.shown ?? '' };
  });
  await api.call('integrations.connectionSave', { id: row.id, name: row.name, fields, secrets });
  return true;
}

async function saveMcpEnv(api: YawbleApi, item: ReadyItem, values: Record<string, string>): Promise<boolean> {
  const row: McpServerInfo | undefined = (await api.call('integrations.mcpList', {})).find((s) => s.name === item.name && (s.id == null || s.id === item.id));
  if (!row) throw new ReadyValueGone(`The MCP server ${item.name} is no longer here. Nothing was saved.`);
  if (row.transport !== 'stdio') throw new ReadyValueGone(`The MCP server ${item.name} has no variables now. Nothing was saved.`);
  const keys = Object.keys(values);
  if (!keys.every((k) => row.env.some((v) => v.name === k))) throw new ReadyValueGone(`The MCP server ${item.name} has no such variable now. Nothing was saved.`);
  const secrets: Record<string, string> = {};
  for (const v of row.env) if (v.secret && values[v.name] !== undefined) secrets[v.name] = values[v.name];
  const params: { name: string; command: string; secrets: Record<string, string>; env?: McpEnvInput[] } = { name: row.name, command: row.command, secrets };
  // The server's variables are replaced as a list: sent only when a plain one was typed, and then whole, secret ones without a value.
  if (row.env.some((v) => !v.secret && values[v.name] !== undefined)) {
    params.env = row.env.map((v) => (v.secret ? { name: v.name, secret: true } : { name: v.name, secret: false, value: values[v.name] ?? v.value ?? '' }));
  }
  await api.call('integrations.mcpSave', params);
  return true;
}
