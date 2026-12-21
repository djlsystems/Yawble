<script setup lang="ts">
import { deliverableIdLabel } from '../../../shared/deliverableLabel';
import { computed, ref, watch } from 'vue';
import { usePoll } from '../usePoll';
import { DELIVERABLE_EXTEND, type NeedsYouBlocked, type NeedsYouEntry, type NeedsYouStalled } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorCode, errorText } from '../api';
import { extendErrorText } from '../deliverableExpiry';
import { openDeliverablesPage } from '../deliverables/page';
import { openPathErrorText } from '../tellErrors';
import BusyLabel from './BusyLabel.vue';
import { vChange } from '../remoteAccess';
import { dateTime, dayClock } from '../time';

/**
 * The stalled and blocked-on-the-person entries of Needs you (app.needsYou, oldest first). A stalled deliverable shows its
 * reason and when it would expire, with Nudge (an optional note), Extend, Close (an optional reason) and Open. A deliverable
 * blocked on the person shows the ask, the web links and files it names, and a reply box that tells its Manager
 * (bus.replyBlocked). Open shows the deliverable on the Deliverables page. An older core (no app.needsYou) shows nothing.
 */
const props = defineProps<{ api: YawbleApi; pollMs?: number; team?: string }>();
const emit = defineEmits<{ count: [n: number] }>();

const entries = ref<NeedsYouEntry[]>([]);
const error = ref<string | null>(null);
const busy = ref<string | null>(null);
/** The entry whose Nudge note or Close reason is being written ('nudge' | 'close'), and the text so far. */
const writing = ref<{ key: string; action: 'nudge' | 'close' } | null>(null);
const note = ref('');
/** The reply being written under each blocked entry. */
const replies = ref<Record<string, string>>({});

const keyOf = (e: NeedsYouEntry) => `${e.kind}:${e.teamId}:${e.deliverable}`;
const shown = computed(() => entries.value.filter((e) => !props.team || e.team === props.team));
watch(() => shown.value.length, (n) => emit('count', n), { immediate: true });

let loading = false;
async function load() {
  if (loading) return;
  loading = true;
  try {
    const answer = await props.api.call('app.needsYou');
    entries.value = Array.isArray(answer?.entries) ? answer.entries : [];
  } catch { /* an older core, or a read that failed: keeps what it showed */ } finally { loading = false; }
}

function open(e: NeedsYouEntry) { openDeliverablesPage({ teamId: e.teamId, deliverable: e.deliverable }); }

function ago(at: string | null): string {
  if (!at) return '';
  const ms = Date.now() - Date.parse(at);
  if (!Number.isFinite(ms) || ms < 0) return '';
  const min = Math.floor(ms / 60_000);
  if (min < 1) return 'just now';
  if (min < 60) return `${min} min ago`;
  const h = Math.floor(min / 60);
  return h < 24 ? `${h} h ago` : `${Math.floor(h / 24)} d ago`;
}
function expiry(e: NeedsYouStalled): string {
  if (!e.expiresAt) return 'it will not expire while it waits';
  const ms = Date.parse(e.expiresAt) - Date.now();
  if (!Number.isFinite(ms)) return '';
  if (ms <= 0) return 'expires now';
  const h = Math.floor(ms / 3_600_000);
  return h < 1 ? `expires in ${Math.max(1, Math.floor(ms / 60_000))} min` : h < 48 ? `expires in ${h} h` : `expires in ${Math.floor(h / 24)} d`;
}
const isWeb = (link: string) => /^https?:\/\//i.test(link);

function startWriting(e: NeedsYouStalled, action: 'nudge' | 'close') {
  const key = keyOf(e);
  writing.value = writing.value?.key === key && writing.value.action === action ? null : { key, action };
  note.value = '';
}

/** Runs one change; the entry list is read again after it. */
async function run(key: string, call: () => Promise<unknown>, onError?: (err: unknown) => string) {
  if (busy.value) return;
  busy.value = key;
  error.value = null;
  try {
    await call();
    await load();
  } catch (err) { error.value = onError ? onError(err) : errorText(err); } finally { busy.value = null; }
}

const nudge = (e: NeedsYouStalled) => run(`nudge:${keyOf(e)}`, async () => {
  const text = note.value.trim();
  await props.api.call('bus.nudgeDeliverable', text ? { teamId: e.teamId, deliverable: e.deliverable, note: text } : { teamId: e.teamId, deliverable: e.deliverable });
  writing.value = null;
});
const extend = (e: NeedsYouStalled) => run(`extend:${keyOf(e)}`, () => props.api.call(DELIVERABLE_EXTEND, { teamId: e.teamId, deliverable: e.deliverable }),
  (err) => extendErrorText(err, e.deliverable));
const close = (e: NeedsYouStalled) => run(`close:${keyOf(e)}`, async () => {
  const text = note.value.trim();
  await props.api.call('bus.closeDeliverable', text ? { teamId: e.teamId, deliverable: e.deliverable, reason: text } : { teamId: e.teamId, deliverable: e.deliverable });
  writing.value = null;
});

const openFile = (e: NeedsYouBlocked) => run(`file:${keyOf(e)}`, async () => {
  if (e.path) await props.api.call('bus.openPath', { teamId: e.teamId, path: e.path });
}, (err) => openPathErrorText(err, e.path ?? ''));

const replyText = (e: NeedsYouBlocked) => replies.value[keyOf(e)] ?? '';
const canReply = (e: NeedsYouBlocked) => replyText(e).trim().length > 0;
const reply = (e: NeedsYouBlocked) => run(`reply:${keyOf(e)}`, async () => {
  if (!canReply(e)) return;
  await props.api.call('bus.replyBlocked', { teamId: e.teamId, deliverable: e.deliverable, text: replyText(e).trim() });
  const { [keyOf(e)]: _sent, ...rest } = replies.value;
  replies.value = rest;
}, (err) => {
  const code = errorCode(err);
  if (code === 'not_blocked') { void load(); return `${deliverableIdLabel(e.deliverable)} is no longer waiting on you.`; }
  if (code === 'empty_reply') return 'Write a reply first.';
  return errorText(err);
});

usePoll(load, Math.max(props.pollMs ?? 30000, 2000));
defineExpose({ load });
</script>

<template>
  <div v-if="shown.length || error" class="ny-entries" data-test="needs-you-entries">
    <p v-if="error" class="error small" data-test="needs-you-entry-error">{{ error }}</p>
    <div v-for="e in shown" :key="keyOf(e)" class="ny-card" :class="e.kind" :data-test="`needs-you-${e.kind}`" :data-deliverable="e.deliverable">
      <button type="button" class="ny-head" data-test="needs-you-entry-open" :title="`Open ${deliverableIdLabel(e.deliverable)}`" @click="open(e)">
        <b data-test="needs-you-entry-title">{{ e.kind === 'stalled' ? e.title : `${deliverableIdLabel(e.deliverable)} ${e.deliverableTitle}: ${e.member} is blocked on you` }}</b>
        <span class="small muted">{{ e.team }} · {{ deliverableIdLabel(e.deliverable) }} {{ e.deliverableTitle }}<template v-if="ago(e.at)"> · {{ ago(e.at) }}</template></span>
      </button>

      <template v-if="e.kind === 'stalled'">
        <span class="small" data-test="needs-you-why">{{ e.why }}</span>
        <span class="small muted" data-test="needs-you-expiry"><template v-if="dayClock(e.stalledSince)"><span data-test="needs-you-since" :title="dateTime(e.stalledSince)">stalled since {{ dayClock(e.stalledSince) }}</span> · </template>{{ expiry(e) }}<template v-if="e.nudgedAt"> · nudged {{ ago(e.nudgedAt) }}</template></span>
        <div class="row">
          <button v-if="e.actions.includes('nudge')" v-change type="button" :disabled="busy !== null" data-test="needs-you-nudge"
            title="Tell its Manager to pick it up again" @click="startWriting(e, 'nudge')">Nudge</button>
          <button v-if="e.actions.includes('extend')" v-change type="button" :disabled="busy !== null" data-test="needs-you-extend"
            title="Reset its expiry clock" @click="extend(e)"><BusyLabel :busy="busy === `extend:${keyOf(e)}`" text="Extending…">Extend</BusyLabel></button>
          <button v-if="e.actions.includes('close')" v-change type="button" :disabled="busy !== null" data-test="needs-you-close"
            title="Close it without declaring it complete" @click="startWriting(e, 'close')">Close</button>
          <button v-if="e.actions.includes('open')" type="button" data-test="needs-you-open" @click="open(e)">Open</button>
        </div>
        <div v-if="writing?.key === keyOf(e)" class="write" data-test="needs-you-write">
          <textarea v-model="note" rows="2" :aria-label="writing.action === 'nudge' ? 'Note for the Manager (optional)' : 'Reason (optional)'"
            :placeholder="writing.action === 'nudge' ? 'A note for the Manager (optional)' : 'Why it is closed (optional)'" data-test="needs-you-note" />
          <div class="row">
            <button v-if="writing.action === 'nudge'" v-change type="button" class="primary" :disabled="busy !== null" data-test="needs-you-nudge-send"
              @click="nudge(e)"><BusyLabel :busy="busy === `nudge:${keyOf(e)}`" text="Nudging…">Send nudge</BusyLabel></button>
            <button v-else v-change type="button" class="danger" :disabled="busy !== null" data-test="needs-you-close-send"
              @click="close(e)"><BusyLabel :busy="busy === `close:${keyOf(e)}`" text="Closing…">Close it</BusyLabel></button>
            <button type="button" data-test="needs-you-write-cancel" @click="writing = null">Cancel</button>
          </div>
        </div>
      </template>

      <template v-else>
        <span class="ask" data-test="needs-you-ask">{{ e.ask }}</span>
        <ul v-if="e.links.length" class="links" data-test="needs-you-links">
          <li v-for="l in e.links" :key="l">
            <a v-if="isWeb(l)" :href="l" target="_blank" rel="noopener noreferrer" data-test="needs-you-link">{{ l }}</a>
            <span v-else class="file" data-test="needs-you-file">{{ l }}</span>
          </li>
        </ul>
        <div v-if="e.path" class="row">
          <button type="button" :disabled="busy !== null" :title="e.path" data-test="needs-you-open-file" @click="openFile(e)">
            <BusyLabel :busy="busy === `file:${keyOf(e)}`" text="Opening…">Open file</BusyLabel></button>
        </div>
        <div v-if="e.actions.includes('reply')" class="write">
          <textarea :value="replyText(e)" rows="2" aria-label="Your reply to the Manager" placeholder="Your reply (goes to the Manager)"
            data-test="needs-you-reply" @input="replies = { ...replies, [keyOf(e)]: ($event.target as HTMLTextAreaElement).value }" />
          <div class="row">
            <button v-change type="button" class="primary" :disabled="busy !== null || !canReply(e)" data-test="needs-you-reply-send"
              @click="reply(e)"><BusyLabel :busy="busy === `reply:${keyOf(e)}`" text="Sending…">Reply</BusyLabel></button>
            <button v-if="e.actions.includes('open')" type="button" data-test="needs-you-open" @click="open(e)">Open</button>
          </div>
        </div>
        <div v-else-if="e.actions.includes('open')" class="row"><button type="button" data-test="needs-you-open" @click="open(e)">Open</button></div>
      </template>
    </div>
  </div>
</template>

<style scoped>
.ny-entries { display: flex; flex-direction: column; gap: 8px; }
.ny-card { display: flex; flex-direction: column; gap: 4px; font-size: 12.5px; padding: 8px 10px; border: 1px solid var(--warn-edge-soft);
  border-left: 3px solid var(--warn-edge); border-radius: 10px; background: var(--surface); }
.ny-head { display: flex; flex-direction: column; gap: 2px; padding: 0; border: 0; background: transparent; color: var(--ink); text-align: left; cursor: pointer; }
.ny-head:hover b, .ny-head:focus-visible b { text-decoration: underline; }
.ask { white-space: pre-wrap; overflow-wrap: anywhere; }
.links { margin: 0; padding-left: 18px; font-size: 12px; overflow-wrap: anywhere; }
.file { color: var(--muted); }
.row { display: flex; flex-wrap: wrap; gap: 6px; margin-top: 2px; }
.write { display: flex; flex-direction: column; gap: 4px; }
.write textarea { width: 100%; box-sizing: border-box; resize: vertical; font: inherit; }
.primary { background: var(--accent); color: var(--on-accent); border-color: var(--accent); }
.danger { color: var(--bad); }
.small { font-size: 12px; }
.muted { color: var(--muted); }
.error { color: var(--bad); margin: 0; }
@media (max-width: 759.98px) { .row button { min-height: 44px; } }
</style>
