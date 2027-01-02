<script setup lang="ts">
import { ref } from 'vue';
import { vChange } from '../remoteAccess';
import type { BusAnswerParams, Decision, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { answerReopening } from '../oldQuestions';
import { renderMarkdown } from '../markdown';
import { decisionLayout, questionMarkdown, type DecisionButton } from '../questionFormat';
import type { Busy } from '../busy';
import BusyLabel from './BusyLabel.vue';

/**
 * One open question of a team (bus.decisions): the plain ask, the answer buttons (+ Discuss), the free-text answer, then
 * a collapsed Details (the findings; for an old question everything but the paragraph that asks). Used by the team's page
 * and by the "Before you leave" list. busy holds its buttons while an answer is sent; run carries the answer out and
 * shows what it refuses where the screen that holds the card shows errors.
 */
const props = defineProps<{
  decision: Decision; api: YawbleApi; teamId: TeamUid; busy: Busy;
  run: (key: string, work: () => Promise<unknown>, action: string) => Promise<unknown>;
}>();
const emit = defineEmits<{ discuss: [decision: Decision] }>();

const typed = ref('');
const key = () => `decision-${props.decision.seq}`;
const go = (work: () => Promise<unknown>, action: string) => props.run(key(), work, action);
// Every answer goes through answerReopening: a question whose deliverable ended meanwhile (the core says
// "reopen_needed") asks the person whether to reopen it, and sends again only on yes (no: the typed words stay).
const send = (params: BusAnswerParams) => answerReopening(props.api, params);
const base = () => ({ teamId: props.teamId, seq: props.decision.seq });
const clear = (sent: boolean) => { if (sent) typed.value = ''; };
const answer = () => go(async () => { clear(await send({ ...base(), text: typed.value })); }, 'answer');
// A question's quick answers: Approve, or Approve and remember it for the team (a standing approval the Manager is
// told in every run), or take it to the Concierge to talk it through first.
const remembering = ref<string | null>(null);
const approve = () => go(() => send({ ...base(), text: 'Approved.' }), 'approve');
// A question that offers numbered options gets a button per option instead of Approve (an "Approved." to a choice
// says nothing about which one). The answer names the option and repeats it, so the agent cannot misread it.
const chooseOption = (o: { n: number; label: string; text: string }) => go(() => send({
  ...base(),
  text: `Option ${o.n}: ${o.label}.${typed.value.trim() ? ` ${typed.value.trim()}` : ''}\n\n(You offered: ${o.text.replace(/\*\*/g, '')})`,
}).then(clear), `option-${o.n}`);
// An option the asker gave (needs_decision options): its reply is the answer, with its index so core applies the
// option's action (if any) first. The text is only the words typed in the box; the core puts the option's
// reply before them, once (sending the reply too made the agent read it twice).
const answerWith = (b: DecisionButton) => go(() => send({ ...base(), optionIndex: b.optionIndex, text: typed.value.trim() }).then(clear), `option-${b.optionIndex}`);
const skip = () => go(() => send({ ...base(), text: 'Skip it.' }), 'skip');
function clickButton(b: DecisionButton) {
  if (b.kind === 'option') return answerWith(b);
  if (b.kind === 'numbered') return chooseOption({ n: b.n!, label: b.label.replace(/^\d+\.\s*/, ''), text: b.text ?? b.reply });
  if (b.kind === 'skip') return skip();
  return approve();
}
const buttonKey = (b: DecisionButton) => (b.kind === 'option' ? `option-${b.optionIndex}` : b.kind === 'numbered' ? `option-${b.n}` : b.kind);
const buttonTest = (b: DecisionButton) => (b.kind === 'option' ? `decision-choice-${b.optionIndex}` : b.kind === 'numbered' ? `decision-option-${b.n}` : `decision-${b.kind}`);
const layout = () => decisionLayout(props.decision);
function startRemember() {
  const d = props.decision;
  const first = (d.summary?.trim() || d.question).split(/(?<=[.?!])\s/)[0].replace(/^(do you |can you |may i |shall i )/i, '').replace(/\?$/, '');
  remembering.value = first.slice(0, 200);
}
const approveAlways = () => go(async () => {
  const text = (remembering.value ?? '').trim();
  await props.api.call('teams.addApproval', { teamId: props.teamId, text });
  const sent = await send({
    ...base(),
    text: `Approved. I have also approved this for the team once and for all: "${text}". Do not ask me about it again; go ahead and tell me what you did.`,
  });
  if (sent) remembering.value = null;
}, 'remember');
const md = (text: string) => renderMarkdown(questionMarkdown(text));
</script>

<template>
  <div class="decision" data-test="decision" :data-decision-seq="decision.seq">
    <p><strong>{{ decision.from }} needs a decision</strong></p>
    <!-- eslint-disable-next-line vue/no-v-html : markdown-it with html disabled (markdown.ts) -->
    <div class="question md" data-test="decision-question" v-html="md(layout().summary)"></div>
    <div class="row quick">
      <span v-for="b in layout().buttons" :key="buttonKey(b)" class="choice">
        <button :class="{ primary: b.kind !== 'skip' }" v-change :title="b.disabled ? b.disabledReason : b.text" :data-test="buttonTest(b)"
          :disabled="b.disabled || busy.is(`decision-${decision.seq}`)" @click="clickButton(b)"><BusyLabel :busy="busy.is(`decision-${decision.seq}`, buttonKey(b))" text="Answering…">{{ b.label }}</BusyLabel></button>
        <small v-if="b.disabled" class="muted note" data-test="decision-choice-unavailable">{{ b.disabledReason }}</small>
        <small v-else-if="b.actionNote" class="muted note" data-test="decision-choice-note">{{ b.actionNote }}</small>
      </span>
      <button v-if="layout().approval" v-change data-test="decision-always" title="Approve, and let the team go ahead with this kind of thing from now on without asking" @click="startRemember">Always approve for this team…</button>
      <button data-test="decision-discuss" title="Talk it through with the Concierge first" @click="emit('discuss', decision)">Discuss with the Concierge</button>
    </div>
    <div v-if="remembering !== null" class="row remember" data-test="decision-remember">
      <label class="grow">What the team may do from now on without asking
        <input v-model="remembering" maxlength="500" data-test="decision-remember-text" />
      </label>
      <button class="primary" v-change data-test="decision-remember-save" :disabled="!(remembering ?? '').trim() || busy.is(`decision-${decision.seq}`)" @click="approveAlways"><BusyLabel :busy="busy.is(`decision-${decision.seq}`, 'remember')" text="Approving…">Approve and remember</BusyLabel></button>
      <button @click="remembering = null">Cancel</button>
    </div>
    <div class="row">
      <input v-model="typed" class="grow" placeholder="Or answer in your own words…" data-test="decision-answer" @keydown.enter="typed.trim() && answer()" />
      <button v-change data-test="decision-send" :disabled="!typed.trim() || busy.is(`decision-${decision.seq}`)" @click="answer"><BusyLabel :busy="busy.is(`decision-${decision.seq}`, 'answer')" text="Answering…">Answer</BusyLabel></button>
    </div>
    <details v-if="layout().details" class="details" data-test="decision-details">
      <summary>Details</summary>
      <!-- eslint-disable-next-line vue/no-v-html : markdown-it with html disabled (markdown.ts) -->
      <div class="question md" data-test="decision-details-body" v-html="md(layout().details)"></div>
    </details>
  </div>
</template>

<style scoped>
.decision { background: var(--warn-bg); border: 1px solid var(--warn-line); border-radius: 6px; padding: 6px 10px; }
.decision p { margin: 0 0 6px; }
.decision > .row { margin-top: 6px; }
.question { font-size: 13.5px; background: var(--surface); border: 1px solid var(--warn-line-soft); border-radius: 6px; padding: 4px 10px; overflow-x: auto; }
.question :deep(table) { border-collapse: collapse; width: 100%; margin: 6px 0; font-size: 13px; }
.question :deep(th), .question :deep(td) { border: 1px solid var(--line-soft); padding: 4px 8px; text-align: left; vertical-align: top; }
.question :deep(th) { background: var(--warn-bg-soft); font-weight: 600; }
.question :deep(td:first-child), .question :deep(th:first-child) { width: 28px; color: var(--muted); }
.quick { gap: 6px; flex-wrap: wrap; align-items: flex-start; }
/* An action option's one-line note (what it allows) or why it is off sits under its button. */
.choice { display: inline-flex; flex-direction: column; gap: 2px; max-width: 320px; }
.choice .note { font-size: 11.5px; line-height: 1.3; }
.details { margin-top: 6px; font-size: 13px; }
.details > summary { cursor: pointer; color: var(--ink-soft); }
.details > .question { margin-top: 4px; }
.remember label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--ink-soft); }
.remember input { font: inherit; font-size: 13px; padding: 4px 8px; border: 1px solid var(--line); border-radius: 6px; }
.muted { color: var(--muted); }
@media (max-width: 759.98px) {
  .row button, .row input { min-height: 44px; box-sizing: border-box; }
  .row { flex-wrap: wrap; }
}
</style>
