<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import type { ConciergePlan, ConciergePlanStep } from '../../../shared/coreTypes';
import { usePhone } from '../phone';

// The plan of a Concierge chat: the steps the person agreed to that come after a team's work. Folded it is one line (which
// step, what it waits for) with Stop plan; open it lists every step with its state in words. Every text comes from the
// core and is shown as text (never Markdown or HTML). The panel is at most 40% of the window's height and scrolls inside itself.
const props = defineProps<{ plan: ConciergePlan; stopping?: boolean; error?: string | null }>();
const emit = defineEmits<{ stop: [] }>();

const phone = usePhone();
// Open by default on a desktop when a plan is recorded, folded on a phone; the person's own toggle holds for that plan.
const open = ref(!phone.value);
watch(() => props.plan.id, () => { open.value = !phone.value; });
const details = ref(new Set<number>());
watch(() => props.plan.id, () => { details.value = new Set(); });
function toggleDetail(n: number) {
  const next = new Set(details.value);
  if (!next.delete(n)) next.add(n);
  details.value = next;
}

const STATE_WORDS: Record<ConciergePlanStep['state'], string> = {
  next: 'Next',
  later: 'Later',
  running: 'Running now',
  asked: 'Waiting for your answer',
  waiting: 'Started, waiting for it to finish',
  done: 'Done',
};
const stateWord = (s: ConciergePlanStep) => STATE_WORDS[s.state] ?? s.state;
const total = computed(() => props.plan.steps.length);
// The step the plan is at: the first one that is not done (all done: the last).
const current = computed(() => props.plan.steps.find((s) => s.state !== 'done')?.n ?? props.plan.steps[props.plan.steps.length - 1]?.n ?? 0);
const title = computed(() => `Plan: step ${current.value} of ${total.value}`);
</script>

<template>
  <section class="plan" :class="{ phone }" data-test="plan">
    <div class="head">
      <button class="fold" type="button" data-test="plan-toggle" :aria-expanded="open" :aria-label="open ? 'Fold the plan' : 'Open the plan'" @click="open = !open">
        <span class="caret" aria-hidden="true">{{ open ? '▾' : '▸' }}</span>
        <span class="title">{{ title }}</span>
      </button>
      <button class="stop" type="button" data-test="plan-stop" :disabled="stopping" @click="emit('stop')">{{ stopping ? 'Stopping…' : 'Stop plan' }}</button>
    </div>
    <p class="waiting" data-test="plan-waiting">{{ `Waiting for: ${plan.waitingFor}` }}</p>
    <p v-if="plan.held" class="held" data-test="plan-held">Paused: your last message came through the Cloud Link. Write in the app's window to go on.</p>
    <p v-if="error" class="error" role="alert" data-test="plan-error">{{ error }}</p>
    <ol v-if="open" class="steps" data-test="plan-steps">
      <li v-for="s in plan.steps" :key="s.n" class="step" :data-state="s.state" data-test="plan-step">
        <div class="line">
          <span class="n">{{ s.n }}.</span>
          <span class="state" data-test="plan-step-state">{{ stateWord(s) }}</span>
          <span class="team">{{ s.team }}</span>
        </div>
        <p class="text">{{ s.text }}</p>
        <p v-if="s.needs" class="needs" data-test="plan-step-needs">You will be asked<template v-if="s.needs === 'click'"> to click</template><template v-else> to say yes</template></p>
        <button v-if="s.detail" class="more" type="button" data-test="plan-step-detail-toggle" :aria-expanded="details.has(s.n)" @click="toggleDetail(s.n)">
          {{ details.has(s.n) ? 'Hide the whole call' : 'Show the whole call' }}
        </button>
        <pre v-if="s.detail && details.has(s.n)" class="detail" data-test="plan-step-detail">{{ s.detail }}</pre>
      </li>
    </ol>
  </section>
</template>

<style scoped>
/* A flex column: the head and the notes keep their size, only the list scrolls; at most 40% of the window's height. */
.plan { display: flex; flex-direction: column; min-height: 0; max-height: 40vh; margin: 0 0 8px; border: 1px solid var(--line); border-radius: 10px; background: var(--surface); font-size: 13px; color: var(--ink-soft); overflow-wrap: anywhere; }
.head { flex: none; display: flex; align-items: center; justify-content: space-between; gap: 8px; padding: 4px 8px; }
.fold { flex: 1 1 auto; min-width: 0; display: flex; align-items: center; gap: 6px; border: 0; background: transparent; color: var(--ink); font-weight: 600; font-size: 13px; text-align: left; padding: 4px 0; cursor: pointer; }
.caret { color: var(--muted); }
.stop { flex: none; border: 1px solid var(--line-strong); background: var(--surface); color: var(--ink); border-radius: 8px; padding: 4px 12px; font-size: 13px; cursor: pointer; }
.stop:hover:not(:disabled) { background: var(--hover); }
.stop:disabled { opacity: .6; cursor: default; }
.waiting, .held, .error { flex: none; margin: 0; padding: 0 12px 6px; }
.waiting { color: var(--muted); }
.held { color: var(--warn-ink); background: var(--warn-bg); border-top: 1px solid var(--warn-line); padding-top: 6px; }
.error { color: var(--bad-ink); }
.steps { flex: 1 1 auto; min-height: 0; overflow: auto; list-style: none; margin: 0; padding: 4px 12px 8px; border-top: 1px solid var(--line-soft); }
.step { padding: 6px 0; border-bottom: 1px solid var(--line-soft); }
.step:last-child { border-bottom: 0; }
.step[data-state='done'] .text { color: var(--muted); }
.line { display: flex; flex-wrap: wrap; align-items: baseline; gap: 4px 8px; }
.n { font-weight: 600; color: var(--ink); }
.state { border: 1px solid var(--line-strong); background: var(--chip); color: var(--ink); border-radius: 10px; padding: 0 8px; font-size: 12px; }
.step[data-state='asked'] .state { border-color: var(--warn-line-strong); background: var(--warn-soft); color: var(--warn-ink); }
.step[data-state='next'] .state, .step[data-state='running'] .state { border-color: var(--pill-blue-line); background: var(--pill-blue-bg); color: var(--pill-blue-ink); }
.team { color: var(--muted); }
.text { margin: 2px 0 0; color: var(--ink); white-space: pre-wrap; }
.needs { margin: 2px 0 0; color: var(--warn-ink); font-weight: 600; }
.more { border: 0; background: transparent; color: var(--accent); padding: 2px 0; margin-top: 2px; font-size: 12px; cursor: pointer; text-decoration: underline; }
.detail { margin: 4px 0 0; padding: 6px 8px; max-height: 180px; overflow: auto; white-space: pre-wrap; overflow-wrap: anywhere; word-break: break-word; font: 12px/1.4 ui-monospace, Menlo, Consolas, monospace; background: var(--bubble); border: 1px solid var(--line-soft); border-radius: 6px; color: var(--ink); }
.plan.phone .fold, .plan.phone .stop, .plan.phone .more { min-height: 44px; }
.plan.phone .more { padding: 0 4px; }
</style>
