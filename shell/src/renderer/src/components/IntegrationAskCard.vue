<script setup lang="ts">
import { computed, ref } from 'vue';
import { vChange } from '../remoteAccess';
import type { AskApproveParams, IntegrationAsk } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import type { Busy } from '../busy';
import BusyLabel from './BusyLabel.vue';

/**
 * A command-line or API call that waits for the person's approval (integrations.asks, not a program: that is
 * TaskAskCard). Used by the team's page and by the "Before you leave" list. busy holds its buttons while an answer is
 * sent; run carries the answer out and shows what it refuses where the screen that holds the card shows errors.
 */
const props = defineProps<{
  ask: IntegrationAsk; api: YawbleApi; busy: Busy;
  run: (key: string, work: () => Promise<unknown>, action: string) => Promise<unknown>;
}>();

const note = ref('');
// An ask's remember choice: once, or always / ask (a choice saved on the row) scoped to this team or every team; declining may be "never".
type Scope = 'team' | 'all';
const scope = ref<Scope>('team');
// Identical calls that joined one ask: who asked, by member name, the first asker first ("Asked by Ada, Bob, Ada").
const askedByTitle = computed(() => `Asked by ${(props.ask.askedBy?.length ? props.ask.askedBy : [props.ask.member]).map((m) => m.split('/')[1] ?? m).join(', ')}`);
// Read-only GitHub lookups, allowed as a kind: where. A repository outside the team's leaves only "any".
type ReadWhere = 'team' | 'any';
const readWhere = ref<ReadWhere>('team');
const lookup = computed(() => (props.ask.alwaysReason ? null : props.ask.readOnlyLookup ?? null));
const where = computed<ReadWhere>(() => (lookup.value?.teamRepo ? readWhere.value : 'any'));
const scopeTitle = computed(() => {
  const a = props.ask;
  const names = [
    ...(lookup.value ? ['Always allow read-only GitHub lookups'] : a.alwaysReason ? [] : ['Always allow']),
    ...(a.commitShape && !a.alwaysReason ? ['Always allow, any commit'] : []),
    'Keep asking',
  ];
  const title = `Applies to ${names.join(', ')} and Never`;
  return lookup.value?.teamRepo ? `${title}. With every team, "the team's repositories" means those of whichever team makes the call` : title;
});
const key = computed(() => `ask-${props.ask.id}`);
// A host task's approval that could not run answers "refused" (it does not fail): its words show as the error.
const approve = (remember: NonNullable<AskApproveParams['remember']>) => props.run(key.value, async () => {
  const r = await props.api.call('integrations.approve', remember === 'once' ? { id: props.ask.id, remember } : { id: props.ask.id, remember, scope: scope.value });
  if (r.kind === 'refused') throw new Error(r.text);
}, remember);
const decline = (remember?: 'never') => props.run(key.value, () => props.api.call('integrations.decline',
  { id: props.ask.id, note: note.value || undefined, ...(remember ? { remember, scope: scope.value } : {}) }), remember ?? 'decline');
</script>

<template>
  <div class="decision ask" data-test="integration-ask">
    <p><strong>{{ ask.member.split('/')[1] }} asks to run</strong> <code>{{ ask.command }}</code> <span class="muted">in {{ ask.repo ?? 'the main repository' }} — {{ ask.reason }}</span></p>
    <p v-if="(ask.askedCount ?? 1) > 1" class="muted small" data-test="ask-asked-count" :title="askedByTitle">asked {{ ask.askedCount }} times: one answer covers every run that asked</p>
    <p v-if="ask.action" class="muted small" data-test="ask-action">{{ lookup || ask.alwaysReason ? 'Keep asking and Never remember as' : 'remembers as' }} <code>{{ ask.action }}</code></p>
    <div class="row" :class="{ lookups: lookup }">
      <input v-model="note" class="grow" placeholder="A note if you decline (optional)" />
      <button class="primary" v-change data-test="ask-approve" :disabled="busy.is(key)" @click="approve('once')"><BusyLabel :busy="busy.is(key, 'once')" text="Approving…">Approve once</BusyLabel></button>
      <span v-if="lookup" class="read-lookup">
        <button v-change data-test="ask-always-read" title="Approve, and from now on run read-only GitHub lookups without asking" :disabled="busy.is(key)" @click="approve(`always-read-${where}`)"><BusyLabel :busy="busy.is(key, `always-read-${where}`)" text="Approving…">Always allow read-only GitHub lookups</BusyLabel></button>
        <span class="read-where" role="radiogroup" aria-label="Where read-only lookups are allowed" data-test="ask-read-where">
          <label><input type="radio" :name="`read-where-${ask.id}`" data-test="ask-read-team" :checked="where === 'team'" :disabled="!lookup.teamRepo" @change="readWhere = 'team'" /> the team's repositories</label>
          <label><input type="radio" :name="`read-where-${ask.id}`" data-test="ask-read-any" :checked="where === 'any'" @change="readWhere = 'any'" /> any repository your GitHub sign-in can read</label>
        </span>
      </span>
      <button v-else-if="ask.canAlways !== false && !ask.alwaysReason" v-change data-test="ask-always" title="Approve, and let this run without asking from now on" :disabled="busy.is(key)" @click="approve('always')"><BusyLabel :busy="busy.is(key, 'always')" text="Approving…">Always allow</BusyLabel></button>
      <button v-if="ask.commitShape && !ask.alwaysReason" v-change data-test="ask-always-commit" title="Approve, and from now on run this exact line with any commit of the team's repository without asking (never a forced update)" :disabled="busy.is(key)" @click="approve('always-commit')"><BusyLabel :busy="busy.is(key, 'always-commit')" text="Approving…">Always allow, any commit</BusyLabel></button>
      <button v-change data-test="ask-keep-asking" title="Approve this one and keep asking each time" :disabled="busy.is(key)" @click="approve('ask')"><BusyLabel :busy="busy.is(key, 'ask')" text="Approving…">Keep asking</BusyLabel></button>
      <button v-change data-test="ask-decline" :disabled="busy.is(key)" @click="decline()"><BusyLabel :busy="busy.is(key, 'decline')" text="Declining…">Decline</BusyLabel></button>
      <button v-change data-test="ask-never" title="Decline, and never allow this" :disabled="busy.is(key)" @click="decline('never')"><BusyLabel :busy="busy.is(key, 'never')" text="Declining…">Never</BusyLabel></button>
      <select v-model="scope" data-test="ask-scope" :title="scopeTitle">
        <option value="team">this team</option>
        <option value="all">every team</option>
      </select>
    </div>
    <p v-if="lookup && !lookup.teamRepo" class="small read-note" data-test="ask-read-outside">{{ lookup.repo }} is not one of the team's repositories, so the lookups can only be allowed in any repository your GitHub sign-in can read.</p>
    <p v-if="lookup && where === 'any'" class="small warn read-note" data-test="ask-read-any-warning">Any repository includes your other private repositories: the agents can read what is in them.</p>
    <p v-if="ask.alwaysReason" class="muted small read-note" data-test="ask-always-reason">{{ ask.alwaysReason }}</p>
    <p v-if="ask.commitShape && !ask.alwaysReason" class="muted small" data-test="ask-commit-shape">Any commit remembers as <code>{{ ask.commitShape }}</code></p>
  </div>
</template>

<style scoped>
.decision { background: var(--warn-bg); border: 1px solid var(--warn-line); border-radius: 6px; padding: 6px 10px; }
.decision p { margin: 0 0 6px; }
.decision > .row { margin-top: 6px; }
.read-lookup { display: inline-flex; flex-wrap: wrap; gap: 4px 10px; align-items: center; min-width: 0; }
/* The lookups button and its choice are wide: the row wraps rather than squeezing the note and the other buttons. */
.decision > .row.lookups { flex-wrap: wrap; }
.row.lookups > button { white-space: nowrap; }
.row.lookups > input.grow { min-width: min(16rem, 100%); }
.read-where { display: inline-flex; flex-direction: column; gap: 2px; font-size: 12px; }
.read-where label { display: flex; align-items: center; gap: 4px; }
.decision.ask p.read-note { margin: 6px 0 0; overflow-wrap: anywhere; }
.decision.ask code { background: var(--code-bg); padding: 1px 5px; border-radius: 4px; overflow-wrap: anywhere; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
@media (max-width: 759.98px) {
  .row button, .row input, .row select { min-height: 44px; box-sizing: border-box; }
  /* The two choices: each label is the 44 px target, the radio keeps its own 22 px box. */
  .read-where label { min-height: 44px; }
  .read-where input[type=radio] { min-height: 22px; flex: none; }
  .read-lookup button { white-space: normal; }
  .row { flex-wrap: wrap; }
}
</style>
