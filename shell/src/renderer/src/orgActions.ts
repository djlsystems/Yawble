import { ref } from 'vue';
import type { OrgActionAsking, OrgActions, OrgActionsValue } from '../../shared/methods';
import { errorCode, errorText } from './api';
import { capped, visible } from './linkDevices';

// Org actions, the window's side: Settings › Cloud Link shows the key, the
// "Actions from my organization" setting and the Activity list (LinkOrgActionsSection.vue); an action that asks opens
// the prompt wherever the person is (OrgActionPrompt.vue). Both read link.orgActions and follow its push.

export const ORG_ACTIONS_CHANGED = 'link.orgActionsChanged';

/** The push's data when it is the org actions' answer (an object with its setting), else null. */
export function orgActionsOf(d: unknown): OrgActions | null {
  if (!d || typeof d !== 'object' || !('setting' in d)) return null;
  const o = d as OrgActions;
  return { ...o, asking: Array.isArray(o.asking) ? o.asking : [], activity: Array.isArray(o.activity) ? o.activity : [] };
}

export const SETTING_VALUES: OrgActionsValue[] = ['runAndTell', 'askFirst', 'never'];
export const SETTING_LABEL: Record<OrgActionsValue, string> = { runAndTell: 'Run and tell me', askFirst: 'Ask me first', never: 'Never' };
export const SETTING_TEXT: Record<OrgActionsValue, string> = {
  runAndTell: 'An action your organization approved runs when it arrives; Activity below tells you what it did.',
  askFirst: 'Each action waits for you to choose Run or Not now. One you do not answer before it ends is not run.',
  never: 'Actions from your organization are refused. Your organization\'s computer policy still applies.',
};

/** The longest text from the cloud shown on one line (a name, an email, a summary); the rest is counted. */
export const LINE_MAX = 300;

const str = (v: unknown): string | null => (typeof v === 'string' ? v : null);
/** A JSON object of the payload, read field by field; null for anything else. */
const rec = (v: unknown): Record<string, unknown> | null => (v && typeof v === 'object' && !Array.isArray(v) ? Object.fromEntries(Object.entries(v)) : null);
const list = (v: unknown): unknown[] => (Array.isArray(v) ? [...v] : []);

/** Text the cloud signed, shown as it is: hidden characters made visible, cut to max. */
export function shown(v: unknown, max = LINE_MAX): string {
  return capped(visible(String(v ?? '')), max);
}

/** The script's name of an asking action, or null (a one-off action has none). */
export function scriptName(a: OrgActionAsking): string | null {
  return str(rec(a.payload?.script)?.name);
}

/** The prompt's title. */
export function promptTitle(a: OrgActionAsking): string {
  const name = scriptName(a);
  if (a.kind === 'rollback') return name ? `Your organization wants to undo "${shown(name)}" on this computer` : 'Your organization wants to undo an action on this computer';
  return name ? `Your organization wants to run "${shown(name)}" on this computer` : 'Your organization wants to run an action on this computer';
}

/** "Asked by ana@acme.com · approved by ben@acme.com" (or "no approver needed"). */
export function askedBy(a: OrgActionAsking): string {
  const email = str(rec(a.payload?.requester)?.email);
  const approvers = list(a.payload?.approvers).map((x) => shown(x)).filter((x) => x.length > 0);
  return `Asked by ${email ? shown(email) : 'someone in your organization'} · ${approvers.length ? `approved by ${approvers.join(', ')}` : 'no approver needed'}`;
}

/** A step as the prompt lists it: undo is the declared undo's method and params as text, undoMethod its method alone. */
export interface PromptStep { n: number; method: string; summary: string; params: string; undo: string | null; undoMethod: string | null }

/** The steps as the prompt lists them, in the bundle's order (a rollback's is the reverse of the run's). */
export function promptSteps(a: OrgActionAsking): PromptStep[] {
  const steps = list(a.payload?.steps).map(rec).filter((s): s is Record<string, unknown> => s !== null);
  return steps.map((s, i) => {
    const undo = rec(s.undo);
    return {
      n: typeof s.n === 'number' ? s.n : i + 1,
      method: shown(s.method, 120),
      summary: shown(s.summary),
      params: paramsText(s.params),
      undo: undo ? `${shown(undo.method, 120)} ${paramsText(undo.params)}` : null,
      undoMethod: undo ? shown(undo.method, 120) : null,
    };
  });
}

/** The longest params text shown under a step; the rest is counted. */
export const PARAMS_MAX = 4000;

/** Params as the prompt shows them: pretty JSON, hidden characters visible, capped. */
export function paramsText(p: unknown): string {
  return capped(visible(JSON.stringify(p ?? {}, null, 2) ?? ''), PARAMS_MAX);
}

/** "Steps 2 and 3" / "Step 1" / "Steps 1, 2 and 4". */
export function stepList(ns: number[]): string {
  if (ns.length === 1) return `Step ${ns[0]}`;
  return `Steps ${ns.slice(0, -1).join(', ')} and ${ns[ns.length - 1]}`;
}

/** What the organization could undo later (a run): a prediction, as the cloud makes it. Null when the core says nothing. */
export function undoText(a: OrgActionAsking): string | null {
  if (a.kind !== 'run' || !Array.isArray(a.undoable)) return null;
  const all = promptSteps(a).map((s) => s.n);
  const can = all.filter((n) => a.undoable!.includes(n));
  const cannot = all.filter((n) => !a.undoable!.includes(n));
  if (!can.length) return 'None of these steps can be undone.';
  const first = `Can be undone by your organization: ${stepList(can).replace(/^S/, 's')} (for 30 days).`;
  return cannot.length ? `${first} ${stepList(cannot)} cannot be undone.` : first;
}

/** Whether an asking action is still open by the clock (one without a readable expiry is left to the core). */
export function stillAsking(a: OrgActionAsking, now = Date.now()): boolean {
  const t = Date.parse(a.expires);
  return Number.isNaN(t) || now < t;
}

/** A refused answer, in the person's words. */
export function answerErrorText(e: unknown): string {
  if (errorCode(e) === 'not_found') return 'This request is no longer waiting: it ended, was cancelled or was answered. Nothing was run.';
  return errorText(e);
}

/** The prompts the person closed without answering (by bundle id): Settings › Cloud Link still lists them, and Review opens one again. */
export const closedOrgActionIds = ref<Set<string>>(new Set());
export function closeOrgAction(id: string) { closedOrgActionIds.value = new Set([...closedOrgActionIds.value, id]); }
export function reopenOrgAction(id: string) { const s = new Set(closedOrgActionIds.value); s.delete(id); closedOrgActionIds.value = s; }
