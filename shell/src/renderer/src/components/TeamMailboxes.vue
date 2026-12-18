<script setup lang="ts">
import { onMounted, reactive, ref } from 'vue';
import type { EmailIntegration, EmailSendMode, EmailSendPolicy, EmailSendPolicySet, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import {
  EMAIL_MAX_ALLOWED_RECIPIENTS, EMAIL_MAX_DAILY_CAP, EMAIL_MAX_RUN_CAP, emailPolicy, emailPolicySet,
} from '../../../shared/coreTypes';
import { emailRule } from '../../../shared/uiText';
import { errorText, resolveApi } from '../api';
import { readOnly, vChange } from '../remoteAccess';

/**
 * Team settings > Integrations, the team's mailboxes (Email integrations turned on for the team in Settings > Connections): per mailbox,
 * who the team's scripts may send to (exact addresses and "@domain" rules; none: the team cannot send through it), whether a send goes at
 * once or asks the person first, and the caps (the team's sends in 24 hours, one run's sends), with the count sent in the last 24 hours.
 * Reads integrations.emailPolicy and writes integrations.emailPolicySet. A rule is checked here with the core's own words before it is
 * sent; the core checks every value again and its refusal is shown as it comes. A read-only view shows the policy without controls.
 */
const props = defineProps<{ teamId: TeamUid; teamName: string; api?: YawbleApi }>();
const api = resolveApi(props.api);

interface Box { name: string; policy: EmailSendPolicy | null; error: string | null; adding: string; daily: string; perRun: string; busy: boolean }
const boxes = ref<Box[]>([]);
const ready = ref(false);

async function load() {
  let list: EmailIntegration[];
  try { list = await api.call('integrations.emailList', {}); } catch { list = []; /* mailboxes are extra here: the integrations above still show */ }
  const mine = list.filter((e) => e.enabledAll || e.teamIds.includes(props.teamId));
  boxes.value = mine.map((e) => reactive<Box>({ name: e.name, policy: null, error: null, adding: '', daily: '', perRun: '', busy: false }));
  await Promise.all(boxes.value.map(async (b) => {
    try { show(b, await emailPolicy(api, b.name, props.teamId)); } catch (e) { b.error = errorText(e); }
  }));
  ready.value = true;
}
onMounted(() => { void load(); });

function show(b: Box, p: EmailSendPolicy) {
  b.policy = p;
  b.daily = String(p.dailyCap);
  b.perRun = String(p.runCap);
}

/** Sends one change; the answer is the policy as it now stands. A refusal is the core's text, shown as it is. */
async function save(b: Box, change: Omit<EmailSendPolicySet, 'name' | 'teamId'>): Promise<boolean> {
  b.busy = true;
  b.error = null;
  try { show(b, await emailPolicySet(api, { name: b.name, teamId: props.teamId, ...change })); return true; }
  catch (e) { b.error = errorText(e); return false; }
  finally { b.busy = false; }
}

async function add(b: Box) {
  if (!b.policy) return;
  const checked = emailRule(b.adding);
  if ('problem' in checked) { b.error = checked.problem; return; }
  if (b.policy.recipients.includes(checked.rule)) { b.error = `${checked.rule} is already allowed.`; return; }
  if (b.policy.recipients.length >= EMAIL_MAX_ALLOWED_RECIPIENTS) {
    b.error = `a mailbox allows at most ${EMAIL_MAX_ALLOWED_RECIPIENTS} recipients and domains per team`;
    return;
  }
  if (await save(b, { recipients: [...b.policy.recipients, checked.rule] })) b.adding = '';
}

const remove = (b: Box, rule: string) => b.policy && save(b, { recipients: b.policy.recipients.filter((r) => r !== rule) });
const setMode = (b: Box, mode: EmailSendMode) => b.policy && b.policy.mode !== mode && save(b, { mode });

/** A cap as typed: a whole number in min..max, or what is wrong with it. */
function capOf(text: string, label: string, max: number): { n: number } | { problem: string } {
  const t = text.trim();
  const n = /^\d+$/.test(t) ? Number(t) : NaN;
  return Number.isInteger(n) && n >= 1 && n <= max ? { n } : { problem: `The ${label} is a whole number from 1 to ${max}.` };
}
async function saveCaps(b: Box) {
  const daily = capOf(b.daily, 'daily cap', EMAIL_MAX_DAILY_CAP);
  if ('problem' in daily) { b.error = daily.problem; return; }
  const perRun = capOf(b.perRun, 'per-run cap', EMAIL_MAX_RUN_CAP);
  if ('problem' in perRun) { b.error = perRun.problem; return; }
  await save(b, { dailyCap: daily.n, runCap: perRun.n });
}
const capsChanged = (b: Box) => !!b.policy && (b.daily.trim() !== String(b.policy.dailyCap) || b.perRun.trim() !== String(b.policy.runCap));
</script>

<template>
  <div v-if="ready && boxes.length" class="mailboxes" data-test="team-mailboxes">
    <div v-for="b in boxes" :key="b.name" class="block mailbox" :data-test="`team-mailbox-${b.name}`">
      <h4>{{ b.name }} <span class="tag">Mailbox</span></h4>
      <p v-if="b.error" class="error small" role="alert" data-test="mailbox-error">{{ b.error }}</p>
      <template v-if="b.policy">
        <p v-if="!b.policy.recipients.length" class="warn small" data-test="mailbox-cannot-send">
          {{ teamName }} cannot send mail through {{ b.name }}: no recipients are allowed yet. Add an address or an @domain below.
        </p>
        <div class="small">
          <b>Allowed recipients</b>
          <ul v-if="b.policy.recipients.length" class="rules" data-test="mailbox-recipients">
            <li v-for="r in b.policy.recipients" :key="r" :data-test="`mailbox-recipient-${r}`">
              <span class="mono">{{ r }}</span>
              <button v-if="!readOnly" v-change class="link" :aria-label="`Remove ${r}`" :disabled="b.busy" :data-test="`mailbox-remove-${r}`" @click="remove(b, r)">Remove</button>
            </li>
          </ul>
          <div v-if="!readOnly" class="row">
            <input v-model="b.adding" class="mono" autocomplete="off" placeholder="name@example.com or @example.com" aria-label="Address or @domain to allow"
              data-test="mailbox-add-input" @keydown.enter="add(b)" />
            <button v-change :disabled="b.busy || !b.adding.trim()" data-test="mailbox-add" @click="add(b)">Add</button>
          </div>
        </div>
        <div class="small row" role="radiogroup" aria-label="Sending">
          <label class="check"><input type="radio" :name="`mode-${b.name}`" :checked="b.policy.mode === 'send'" :disabled="readOnly || b.busy"
            data-test="mailbox-mode-send" @change="setMode(b, 'send')" /> Send without asking</label>
          <label class="check"><input type="radio" :name="`mode-${b.name}`" :checked="b.policy.mode === 'ask'" :disabled="readOnly || b.busy"
            data-test="mailbox-mode-ask" @change="setMode(b, 'ask')" /> Ask first</label>
        </div>
        <div class="small row">
          <label>Daily cap <input v-model="b.daily" class="num" inputmode="numeric" :disabled="readOnly" :aria-label="`Daily cap (1 to ${EMAIL_MAX_DAILY_CAP})`" data-test="mailbox-daily-cap" /></label>
          <label>Per-run cap <input v-model="b.perRun" class="num" inputmode="numeric" :disabled="readOnly" :aria-label="`Per-run cap (1 to ${EMAIL_MAX_RUN_CAP})`" data-test="mailbox-run-cap" /></label>
          <button v-if="!readOnly" v-change :disabled="b.busy || !capsChanged(b)" data-test="mailbox-caps-save" @click="saveCaps(b)">Save caps</button>
        </div>
        <p class="muted small" data-test="mailbox-sent">Sent in the last 24 hours: {{ b.policy.sentLast24h }} of {{ b.policy.dailyCap }}</p>
      </template>
    </div>
  </div>
</template>

<style scoped>
.mailbox h4 { margin: 0 0 4px; }
.rules { list-style: none; padding: 0; margin: 4px 0; }
.rules li { display: flex; gap: 8px; align-items: center; }
.row { display: flex; flex-wrap: wrap; gap: 6px 12px; align-items: center; margin: 4px 0; }
.check { display: inline-flex; gap: 4px; align-items: center; }
.num { width: 6em; }
</style>
