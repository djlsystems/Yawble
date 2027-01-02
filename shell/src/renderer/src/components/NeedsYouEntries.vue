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
import { copyCodeFrom, renderMarkdown } from '../markdown';

/**
 * The stalled and blocked-on-the-person entries of Needs you (app.needsYou, oldest first). A stalled deliverable shows its
 * reason and when it would expire, with Nudge (an optional note), Extend, Close (an optional reason) and Open. A deliverable
 * blocked on the person shows its one sentence first (without one: "<member> needs an answer from you"), the team,
 * deliverable and age small under it, the deliverables it asks to close with Close and Keep open (Close calls
 * bus.closeDeliverable for each; Keep open tells the Manager through bus.replyBlocked), a free reply box, and behind
 * "Show more" the ask as Markdown, its web links and files. Open shows the deliverable on the Deliverables page. An
 * older core (no app.needsYou) shows nothing.
 */
/** only: this deliverable's blocked report and nothing else (the "Before you leave" list answers one request per line). */
const props = defineProps<{ api: YawbleApi; pollMs?: number; team?: string; only?: { teamId: string; deliverable: string | number } }>();
const emit = defineEmits<{ count: [n: number]; answered: [] }>();

const entries = ref<NeedsYouEntry[]>([]);
const error = ref<string | null>(null);
const busy = ref<string | null>(null);
/** The entry whose Nudge note or Close reason is being written ('nudge' | 'close'), and the text so far. */
const writing = ref<{ key: string; action: 'nudge' | 'close' } | null>(null);
const note = ref('');
/** The reply being written under each blocked entry. */
const replies = ref<Record<string, string>>({});

const keyOf = (e: NeedsYouEntry) => `${e.kind}:${e.teamId}:${e.deliverable}`;
const shown = computed(() => entries.value.filter((e) => (!props.team || e.team === props.team)
  && (!props.only || (e.kind === 'blocked' && String(e.teamId) === String(props.only.teamId) && String(e.deliverable) === String(props.only.deliverable)))));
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
    emit('answered');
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

/** The first line of a blocked card: the report's sentence, or a plain line naming who waits (an older report has no sentence). */
const headline = (e: NeedsYouBlocked) => e.sentence?.trim() || `${e.member} needs an answer from you`;
const closesOf = (e: NeedsYouBlocked) => e.closes ?? [];
/** The cards whose "Show more" is open (by entry key). */
const openMore = ref<Record<string, boolean>>({});
const isOpen = (e: NeedsYouBlocked) => openMore.value[keyOf(e)] === true;
const toggleMore = (e: NeedsYouBlocked) => { openMore.value = { ...openMore.value, [keyOf(e)]: !isOpen(e) }; };
const moreId = (e: NeedsYouBlocked) => `ny-more-${keyOf(e).replace(/[^A-Za-z0-9_-]/g, '_')}`;
const hasMore = (e: NeedsYouBlocked) => e.ask.trim().length > 0 || e.links.length > 0 || !!e.path;

/** Close: each listed deliverable, one after the other; one that fails does not stop the rest, one already ended counts as closed. */
async function closeListed(e: NeedsYouBlocked) {
  if (busy.value) return;
  busy.value = `closes:${keyOf(e)}`;
  error.value = null;
  const failed: string[] = [];
  try {
    for (const c of closesOf(e)) {
      try { await props.api.call('bus.closeDeliverable', { teamId: e.teamId, deliverable: c.deliverable }); }
      catch (err) { if (errorCode(err) !== 'already_ended') failed.push(`${deliverableIdLabel(c.deliverable)} ${c.title} (${errorText(err)})`); }
    }
    if (failed.length) error.value = `Could not close ${failed.join('; ')}.`;
    await load();
    emit('answered');
  } finally { busy.value = null; }
}
/** Keep open: one plain sentence to the Manager naming them; it settles the ask. */
const keepOpen = (e: NeedsYouBlocked) => run(`keep:${keyOf(e)}`, async () => {
  const names = closesOf(e).map((c) => `${deliverableIdLabel(c.deliverable)} ${c.title}`).join(', ');
  await props.api.call('bus.replyBlocked', { teamId: e.teamId, deliverable: e.deliverable, text: `Keep open: ${names}. Do not close ${closesOf(e).length === 1 ? 'it' : 'them'}.` });
}, (err) => {
  if (errorCode(err) === 'not_blocked') { void load(); return `${deliverableIdLabel(e.deliverable)} is no longer waiting on you.`; }
  return errorText(err);
});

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
        <b data-test="needs-you-entry-title">{{ e.kind === 'stalled' ? e.title : headline(e) }}</b>
        <span v-if="e.kind === 'blocked'" class="meta small muted" data-test="needs-you-meta">
          <span class="keep" data-test="needs-you-meta-team">{{ e.team }}</span>
          <span class="keep">· {{ deliverableIdLabel(e.deliverable) }}</span>
          <span class="ttl" data-test="needs-you-meta-title" :title="e.deliverableTitle">{{ e.deliverableTitle }}</span>
          <span v-if="ago(e.at)" class="keep" data-test="needs-you-meta-age">· {{ ago(e.at) }}</span>
        </span>
        <span v-else class="small muted">{{ e.team }} · {{ deliverableIdLabel(e.deliverable) }} {{ e.deliverableTitle }}<template v-if="ago(e.at)"> · {{ ago(e.at) }}</template></span>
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
        <div v-if="closesOf(e).length" class="closes" data-test="needs-you-closes">
          <ul class="closes-list" data-test="needs-you-closes-list">
            <li v-for="c in closesOf(e)" :key="String(c.deliverable)" data-test="needs-you-closes-item"><b>{{ deliverableIdLabel(c.deliverable) }}</b> {{ c.title }}</li>
          </ul>
          <span class="small muted">Closing stops any work still running in {{ closesOf(e).length === 1 ? 'it' : 'them' }}.</span>
          <div class="row">
            <button v-change type="button" class="danger" :disabled="busy !== null" data-test="needs-you-closes-close"
              @click="closeListed(e)"><BusyLabel :busy="busy === `closes:${keyOf(e)}`" text="Closing…">Close</BusyLabel></button>
            <button v-change type="button" :disabled="busy !== null" data-test="needs-you-closes-keep"
              @click="keepOpen(e)"><BusyLabel :busy="busy === `keep:${keyOf(e)}`" text="Sending…">Keep open</BusyLabel></button>
          </div>
        </div>
        <template v-if="hasMore(e)">
          <button type="button" class="more" :aria-expanded="isOpen(e) ? 'true' : 'false'" :aria-controls="moreId(e)" data-test="needs-you-more"
            @click="toggleMore(e)">{{ isOpen(e) ? 'Show less' : 'Show more' }}</button>
          <div v-if="isOpen(e)" :id="moreId(e)" class="rest" data-test="needs-you-rest">
            <!-- eslint-disable-next-line vue/no-v-html : markdown-it with html disabled (markdown.ts) -->
            <div v-if="e.ask.trim()" class="md ask" data-test="needs-you-ask" @click="copyCodeFrom" v-html="renderMarkdown(e.ask)" />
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
          </div>
        </template>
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
/* The title keeps one line with an ellipsis; in a narrow lane it drops under the team, the id and the age instead of shrinking to nothing. */
.meta { display: flex; flex-wrap: wrap; gap: 0 4px; min-width: 0; }
.meta .keep { flex: none; }
.meta .ttl { flex: 1 1 9em; min-width: 0; max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.closes { display: flex; flex-direction: column; gap: 4px; }
.closes-list { margin: 0; padding-left: 18px; overflow-wrap: anywhere; }
.more { align-self: flex-start; padding: 0; border: 0; background: transparent; color: var(--accent); font-size: 12px; cursor: pointer; }
.more:hover, .more:focus-visible { text-decoration: underline; }
.rest { display: flex; flex-direction: column; gap: 4px; }
.md { overflow-wrap: anywhere; }
.md :deep(p) { margin: 0 0 6px; }
.md :deep(ul), .md :deep(ol) { margin: 0 0 6px; padding-left: 20px; }
.md :deep(code) { background: var(--chip); padding: 1px 4px; border-radius: 4px; }
.md :deep(pre) { background: var(--code-block-bg); color: var(--code-block-ink); padding: 8px 10px; border-radius: 8px; overflow: auto; margin: 0 0 6px; }
.md :deep(pre code) { background: transparent; padding: 0; color: inherit; }
.md :deep(.codebar) { display: none; }
.md :deep(h1), .md :deep(h2), .md :deep(h3), .md :deep(h4) { font-size: 13px; margin: 6px 0 4px; }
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
