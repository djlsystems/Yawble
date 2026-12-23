<script setup lang="ts">
import { nextTick, onMounted, ref } from 'vue';
import type { TeamAlert } from '../../../shared/coreTypes';
import { errorText } from '../api';
import { vChange } from '../remoteAccess';
import { dismissAlerts } from '../teamAlerts';
import BusyLabel from './BusyLabel.vue';
import Modal from './Modal.vue';

// What the move to the one Grok agent changed, opened from its item in the bell: what Grok needs, then every team, member
// and setting. Reading it closes nothing: Keep it in the bell, the ✕, Escape and the backdrop only put the dialog away.
// Close notice removes it for good (alerts.dismiss); a refusal shows here and the notice stays.
const props = defineProps<{ alert: TeamAlert }>();
const emit = defineEmits<{ close: [] }>();

const error = ref<string | null>(null);
const busy = ref(false);
const keep = ref<HTMLButtonElement | null>(null);
onMounted(async () => { await nextTick(); keep.value?.focus({ preventScroll: true }); });

// While the call runs the dialog stays open, so a refusal that comes back later is still shown in it.
function leave() { if (!busy.value) emit('close'); }

async function closeNotice() {
  if (busy.value) return;
  busy.value = true;
  error.value = null;
  try {
    await dismissAlerts([props.alert]);
    emit('close');
  } catch (e) { error.value = errorText(e); } finally { busy.value = false; }
}
</script>

<template>
  <Modal title="Grok is one agent now" @close="leave">
    <div class="move" data-test="agent-move">
      <p class="line" data-test="agent-move-title">{{ alert.title }}.</p>
      <p v-if="alert.details" class="line needs" data-test="agent-move-needs">{{ alert.details.needs }}</p>
      <div v-if="alert.details" class="list" data-test="agent-move-list" tabindex="0" role="region" aria-label="What was moved">
        <section v-for="(g, i) in alert.details.groups" :key="i" data-test="agent-move-group">
          <h3>{{ g.team ?? 'Not in a team' }}</h3>
          <ul>
            <li v-for="(item, j) in g.items" :key="j" data-test="agent-move-item">
              <span class="what">{{ item.what }}</span>
              <span v-for="(c, k) in item.changes" :key="k" class="change">{{ c }}</span>
            </li>
          </ul>
        </section>
      </div>
      <p v-if="error" class="error" role="alert" data-test="agent-move-error">{{ error }}</p>
      <div class="buttons">
        <span class="hint">Close notice removes this list for good.</span>
        <button ref="keep" type="button" data-test="agent-move-keep" :disabled="busy" @click="leave">Keep it in the bell</button>
        <button v-change type="button" class="primary" data-test="agent-move-close" :disabled="busy" :aria-busy="busy" @click="closeNotice">
          <BusyLabel :busy="busy" text="Closing…">Close notice</BusyLabel></button>
      </div>
    </div>
  </Modal>
</template>

<style scoped>
.move { display: flex; flex-direction: column; gap: 10px; }
.line { margin: 0; overflow-wrap: anywhere; }
.needs { padding: 8px 10px; border-left: 3px solid var(--accent); background: var(--info-bg); }
/* A long list scrolls by itself, so what Grok needs and the buttons stay in view. */
.list { max-height: 50vh; max-height: 50dvh; overflow-y: auto; overscroll-behavior: contain; border: 1px solid var(--line); border-radius: 8px; padding: 0 12px 8px; }
h3 { position: sticky; top: 0; margin: 0; padding: 10px 0 4px; font-size: 13px; background: var(--surface); overflow-wrap: anywhere; }
ul { margin: 0; padding: 0; list-style: none; }
li { display: flex; flex-direction: column; gap: 2px; padding: 6px 0; border-top: 1px solid var(--line); }
.what { font-weight: 600; overflow-wrap: anywhere; }
.change { font-size: 13px; color: var(--muted); overflow-wrap: anywhere; }
.error { margin: 0; color: var(--bad); }
.buttons { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
.hint { flex: 1 1 180px; font-size: 12px; color: var(--muted); }
</style>
