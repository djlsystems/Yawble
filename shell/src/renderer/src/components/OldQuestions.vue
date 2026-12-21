<script setup lang="ts">
import { ref } from 'vue';
import type { BusAnswerParams, OldDecision, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import { useBusy } from '../busy';
import { renderMarkdown } from '../markdown';
import { answerOld, oldAge } from '../oldQuestions';
import { decisionLayout, questionMarkdown, type DecisionButton } from '../questionFormat';
import { vChange } from '../remoteAccess';
import BusyLabel from './BusyLabel.vue';

// Questions left unanswered in deliverables that have ended: one collapsed list under the team's open questions,
// not counted in Needs You or the bell. Each can be closed as obsolete, or answered, which first asks whether to
// reopen the deliverable and wake its Manager.
const props = defineProps<{ decisions: OldDecision[]; teamId: TeamUid; api: YawbleApi }>();
const emit = defineEmits<{ changed: []; closed: [seq: string] }>();

const answers = ref<Record<string, string>>({});
const error = ref<string | null>(null);
const busy = useBusy();

const layout = (d: OldDecision) => decisionLayout(d);
const md = (text: string) => renderMarkdown(questionMarkdown(text));
const buttonKey = (b: DecisionButton) => (b.kind === 'option' ? `option-${b.optionIndex}` : b.kind === 'numbered' ? `option-${b.n}` : b.kind);

function run(d: OldDecision, action: string, work: () => Promise<boolean | void>) {
  return busy.run(`old-${d.seq}`, async () => {
    error.value = null;
    try {
      if ((await work()) === false) return;
      delete answers.value[d.seq];
      emit('changed');
    } catch (e) {
      error.value = errorText(e);
    }
  }, action);
}

const typed = (d: OldDecision) => (answers.value[d.seq] ?? '').trim();
const send = (d: OldDecision, params: BusAnswerParams) => answerOld(props.api, d, params);

/** The same answers the open questions send: the option's index, a numbered choice spelt out, Approved., Skip it. */
function paramsFor(d: OldDecision, b: DecisionButton): BusAnswerParams {
  const base = { teamId: props.teamId, seq: d.seq };
  if (b.kind === 'option') return { ...base, optionIndex: b.optionIndex, text: typed(d) };
  if (b.kind === 'numbered') {
    const label = b.label.replace(/^\d+\.\s*/, '');
    return { ...base, text: `Option ${b.n}: ${label}.${typed(d) ? ` ${typed(d)}` : ''}\n\n(You offered: ${(b.text ?? b.reply).replace(/\*\*/g, '')})` };
  }
  return { ...base, text: b.kind === 'skip' ? 'Skip it.' : 'Approved.' };
}

const clickButton = (d: OldDecision, b: DecisionButton) => run(d, buttonKey(b), () => send(d, paramsFor(d, b)));
const answer = (d: OldDecision) => run(d, 'answer', () => send(d, { teamId: props.teamId, seq: d.seq, text: typed(d) }));
// No confirm: closing only takes the question off this list. The row goes at once (closed), before the next read.
const closeObsolete = (d: OldDecision) => run(d, 'close', async () => {
  await props.api.call('bus.closeObsolete', { teamId: props.teamId, seq: d.seq });
  emit('closed', d.seq);
});
</script>

<template>
  <details v-if="decisions.length" class="old" data-test="old-questions">
    <summary data-test="old-questions-summary">Old questions ({{ decisions.length }})</summary>
    <p class="muted small">Questions nobody answered before their deliverable ended. They are not counted in Needs You.</p>
    <p v-if="error" class="error" data-test="old-question-error">{{ error }}</p>
    <div v-for="d in decisions" :key="d.seq" class="item" data-test="old-question" :data-old-seq="d.seq">
      <p><strong>{{ d.from }} asked</strong> <span class="muted small" data-test="old-question-age" :title="d.age">{{ oldAge(d) }}</span></p>
      <div class="question md" data-test="old-question-text" v-html="md(layout(d).summary)"></div>
      <div class="row quick">
        <button v-for="b in layout(d).buttons" :key="buttonKey(b)" v-change :title="b.disabled ? b.disabledReason : b.text"
          :data-test="`old-question-${buttonKey(b)}`" :disabled="b.disabled || busy.is(`old-${d.seq}`)" @click="clickButton(d, b)">
          <BusyLabel :busy="busy.is(`old-${d.seq}`, buttonKey(b))" text="Answering…">{{ b.label }}</BusyLabel></button>
        <button v-change data-test="old-question-close" title="Remove this question from the list without answering it"
          :disabled="busy.is(`old-${d.seq}`)" @click="closeObsolete(d)"><BusyLabel :busy="busy.is(`old-${d.seq}`, 'close')" text="Closing…">Close as obsolete</BusyLabel></button>
      </div>
      <div class="row">
        <input v-model="answers[d.seq]" class="grow" placeholder="Or answer in your own words…" data-test="old-question-answer"
          @keydown.enter="typed(d) && !busy.is(`old-${d.seq}`) && answer(d)" />
        <button v-change data-test="old-question-send" :disabled="!typed(d) || busy.is(`old-${d.seq}`)" @click="answer(d)">
          <BusyLabel :busy="busy.is(`old-${d.seq}`, 'answer')" text="Answering…">Answer</BusyLabel></button>
      </div>
      <details v-if="layout(d).details" class="details">
        <summary>Details</summary>
        <div class="question md" v-html="md(layout(d).details)"></div>
      </details>
    </div>
  </details>
</template>

<style scoped>
.old { border: 1px solid var(--line); border-radius: 6px; padding: 6px 10px; background: var(--surface); }
.old > summary { cursor: pointer; color: var(--ink-soft); font-size: 13px; }
.old > p { margin: 6px 0; }
.item { border-top: 1px solid var(--line-soft); padding: 8px 0 4px; margin-top: 6px; }
.item p { margin: 0 0 6px; }
.item > .row { margin-top: 6px; }
.question { font-size: 13.5px; border: 1px solid var(--line-soft); border-radius: 6px; padding: 4px 10px; overflow-x: auto; }
.quick { gap: 6px; flex-wrap: wrap; }
.details { margin-top: 6px; font-size: 13px; }
.details > summary { cursor: pointer; color: var(--ink-soft); }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.error { color: var(--bad); }
@media (max-width: 759.98px) {
  .row { flex-wrap: wrap; }
  .row button, .row input, .old > summary { min-height: 44px; box-sizing: border-box; }
}
</style>
