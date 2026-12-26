<script setup lang="ts">
import { onBeforeUnmount, ref, watch } from 'vue';
import type { MoveKeyRow } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { setIfChanged } from '../usePoll';
import {
  CHANGED_AFTER_UNKNOWN_TEXT, MOVE_KEY_ANSWER_LOCK_MS, MOVE_KEY_POLL_MS, answerFateUnknown, answerRefusalText, answeredSentence, endedSentence,
  fixedSentence, groupedCode, isNewComputerRow, isOldComputerRow, kindSentence, refusalChangedCode, refusalEndsRow, unknownAnswerSentence,
} from '../moveKey';

// The key code of a move that waits for the person (Team moves, Include secrets). The old computer shows its code with
// Same / Not the same; the new computer shows its code and says where to answer. One notice per waiting row, at the top
// of the window on any page; it is not a dialog and does not take the focus. The core pushes nothing, so the window asks
// every few seconds, only at the computer's own window and only while Team moves is on, never two asks at once.
// The code goes back to the core exactly as it came; a click answers only the code that was on screen. A code that was on
// screen and goes without an answer is said to have ended; a later code for the same move or team is hidden until the
// person asks to see it, so the person never answers a code they have not looked at.
const props = defineProps<{ api: YawbleApi; on: boolean }>();

const rows = ref<MoveKeyRow[]>([]);
/** The answer on its way: both buttons are off meanwhile. */
const answering = ref<string | null>(null);
/** The refusal of the last answer, per move. */
const problems = ref<Record<string, string>>({});
/** The old computer's codes that are on screen, per move: only these can be answered. */
const shown = ref<Record<string, { team: string; code: string }>>({});
/** Said once, until dismissed: a comparison that ended under the person, or what the person answered. */
const notices = ref<{ id: number; kind: 'ended' | 'answered'; text: string }[]>([]);
let noticeId = 0;
/** Both answers are off for a moment after the list of rows changed, so a click meant for one row never lands on another. */
const locked = ref(false);
let lockTimer: ReturnType<typeof setTimeout> | null = null;
/** Every move and team whose code has been on screen, and the codes the person asked to see. */
const seenMoves = new Set<string>();
const seenTeams = new Set<string>();
const revealed = new Set<string>();
/**
 * The first answer per move and code whose call failed without a code: it may have arrived. Kept until the end of that code is
 * told or a later answer for it is accepted; a refusal that leaves the row says nothing about the earlier answer.
 */
const unknownAnswers = new Map<string, boolean>();

let timer: ReturnType<typeof setInterval> | null = null;
let reading = false;
/** Moved on by every answer, so a read that began before it cannot put back what the answer changed. */
let generation = 0;

const keyOf = (r: { moveId: string; code: string }) => `${r.moveId}|${r.code}`;
const isShown = (r: MoveKeyRow) => shown.value[r.moveId]?.code === r.code;

function lock() {
  locked.value = true;
  if (lockTimer) clearTimeout(lockTimer);
  lockTimer = setTimeout(() => { locked.value = false; lockTimer = null; }, MOVE_KEY_ANSWER_LOCK_MS);
}

function note(kind: 'ended' | 'answered', text: string) {
  notices.value = [...notices.value, { id: ++noticeId, kind, text }];
}

function show(r: MoveKeyRow) {
  shown.value = { ...shown.value, [r.moveId]: { team: r.team, code: r.code } };
  seenMoves.add(r.moveId);
  seenTeams.add(r.team);
}

function drop(moveId: string) {
  const g = { ...shown.value };
  delete g[moveId];
  shown.value = g;
}

/** Says, once, that the fate of an earlier answer for this code is not known; false when there was no such answer. */
function noteUnknown(r: { moveId: string; code: string; team: string }): boolean {
  const same = unknownAnswers.get(keyOf(r));
  if (same === undefined) return false;
  unknownAnswers.delete(keyOf(r));
  // The error under the row was about that answer, never about a code that comes later for the same move.
  problems.value = { ...problems.value, [r.moveId]: '' };
  note('ended', unknownAnswerSentence(r.team, same));
  return true;
}

/** Sorts the old computer's rows into on screen and hidden, and says what went without an answer, or with one that may not have arrived. */
function sort(list: MoveKeyRow[]) {
  const old = list.filter(isOldComputerRow);
  for (const [moveId, s] of Object.entries(shown.value)) {
    if (old.some((r) => r.moveId === moveId && r.code === s.code)) continue;
    drop(moveId);
    if (!noteUnknown({ moveId, ...s })) note('ended', endedSentence(s.team));
  }
  for (const r of old) {
    if (isShown(r)) continue;
    if (revealed.has(keyOf(r)) || (!seenMoves.has(r.moveId) && !seenTeams.has(r.team))) show(r);
  }
}

async function read() {
  if (reading || props.api.remote) return;
  reading = true;
  const mine = generation;
  try {
    const list = await props.api.call('teams.moveKeyPending');
    // A list that lands while an answer is on its way is not applied: the core has already taken the row out, and the person must not be told it ended.
    // Whatever the answer's own read, or the next poll, brings is the fresh list.
    if (mine === generation && props.on && !answering.value) {
      const next: MoveKeyRow[] = Array.isArray(list) ? list : [];
      const changed = setIfChanged(rows, next);
      sort(next);
      if (changed) lock();
    }
  } catch {
    // An older core has no key check, and a failed read leaves what is shown; the next read tries again.
  } finally {
    reading = false;
  }
}

function stop() {
  if (timer) clearInterval(timer);
  timer = null;
}

watch(() => props.on && !props.api.remote, (go) => {
  stop();
  if (!go) {
    rows.value = []; problems.value = {}; shown.value = {}; notices.value = [];
    seenMoves.clear(); seenTeams.clear(); revealed.clear(); unknownAnswers.clear();
    return;
  }
  void read();
  timer = setInterval(() => { void read(); }, MOVE_KEY_POLL_MS);
}, { immediate: true });
onBeforeUnmount(() => { stop(); if (lockTimer) clearTimeout(lockTimer); });

/** Answers for the code the person saw on screen (the row of this render), never for a newer one. */
async function answer(row: MoveKeyRow, same: boolean) {
  if (answering.value || locked.value) return;
  const now = rows.value.find((r) => r.moveId === row.moveId);
  if (!isShown(row) || !now || now.code !== row.code) { void read(); return; }
  answering.value = row.moveId;
  problems.value = { ...problems.value, [row.moveId]: '' };
  try {
    await props.api.call('teams.moveKeyAnswer', { moveId: row.moveId, same, code: row.code });
    // An answered check is gone from the core's list: say what was answered, once.
    rows.value = rows.value.filter((r) => r.moveId !== row.moveId);
    drop(row.moveId);
    unknownAnswers.delete(keyOf(row));
    note('answered', answeredSentence(row.team, same));
    lock();
  } catch (e) {
    if (refusalEndsRow(e)) {
      rows.value = rows.value.filter((r) => r.moveId !== row.moveId);
      drop(row.moveId);
      if (!noteUnknown(row)) note('ended', `${answerRefusalText(e)} (Team ${row.team}.)`);
      lock();
    } else {
      // The code changed: what the core holds now is hidden until the person asks to see it, and nothing is answered for it.
      const changed = refusalChangedCode(e);
      if (changed) drop(row.moveId);
      const afterUnknown = changed && noteUnknown(row);
      problems.value = { ...problems.value, [row.moveId]: afterUnknown ? CHANGED_AFTER_UNKNOWN_TEXT : answerRefusalText(e) };
      // Not when the notice was turned off meanwhile: then the code is no longer on screen and nothing of it is kept.
      if (answerFateUnknown(e) && isShown(row) && !unknownAnswers.has(keyOf(row))) unknownAnswers.set(keyOf(row), same);
      // The row stays and its refusal shows: a click meant for the row below it must not land on this one.
      lock();
    }
  } finally {
    generation++;
    answering.value = null;
    await read();
  }
}

/** The person asked to see the code that came after one they saw. */
function reveal(row: MoveKeyRow) {
  revealed.add(keyOf(row));
  show(row);
  lock();
}

function dismiss(id: number) { notices.value = notices.value.filter((n) => n.id !== id); lock(); }
</script>

<template>
  <div v-if="rows.length || notices.length" class="move-key" data-test="move-key" role="status" aria-live="polite">
    <p v-for="n in notices" :key="n.id" class="banner key-row" :data-test="n.kind === 'ended' ? 'move-key-ended' : 'move-key-answered'">
      <span class="text">{{ n.text }}</span>
      <button type="button" :data-test="n.kind === 'ended' ? 'move-key-ended-dismiss' : 'move-key-answered-dismiss'" @click="dismiss(n.id)">Dismiss</button>
    </p>
    <section v-for="r in rows" :key="r.moveId" class="banner key-row" :data-test="isOldComputerRow(r) ? (isShown(r) ? 'move-key-old' : 'move-key-old-hidden') : 'move-key-new'" :data-move="r.moveId">
      <template v-if="isOldComputerRow(r) && isShown(r)">
        <p class="text">Moving the team <bdi data-test="move-key-team">{{ r.team }}</bdi> to <bdi data-test="move-key-other">{{ r.target }}</bdi>. Compare this key code with the one <bdi>{{ r.target }}</bdi> shows, in the windows of the two computers themselves.</p>
        <p class="code"><code data-test="move-key-code" aria-label="Key code">{{ groupedCode(r.code) }}</code></p>
        <p v-if="kindSentence(r)" class="text" data-test="move-key-kind">{{ kindSentence(r) }}</p>
        <p class="text muted" data-test="move-key-fixed">{{ fixedSentence(r.target ?? '') }}</p>
        <p v-if="problems[r.moveId]" class="error" role="alert" data-test="move-key-error">{{ problems[r.moveId] }}</p>
        <div class="buttons">
          <button type="button" class="primary" data-test="move-key-same" :disabled="!!answering || locked" @click="answer(r, true)">Same</button>
          <button type="button" data-test="move-key-different" :disabled="!!answering || locked" @click="answer(r, false)">Not the same</button>
        </div>
      </template>
      <template v-else-if="isOldComputerRow(r)">
        <p class="text" data-test="move-key-hidden-text">A new key code is waiting for the move of the team <bdi data-test="move-key-team">{{ r.team }}</bdi> to <bdi data-test="move-key-other">{{ r.target }}</bdi>. It is a new code, not the one you saw before, and it must be compared again from the start.</p>
        <p v-if="problems[r.moveId]" class="error" role="alert" data-test="move-key-error">{{ problems[r.moveId] }}</p>
        <div class="buttons">
          <button type="button" class="primary" data-test="move-key-show" :disabled="locked" @click="reveal(r)">Show the new code</button>
        </div>
      </template>
      <template v-else-if="isNewComputerRow(r)">
        <p class="text">Moving the team <bdi data-test="move-key-team">{{ r.team }}</bdi> here from <bdi data-test="move-key-other">{{ r.source }}</bdi>. This is the key code of this computer for the move.</p>
        <p class="code"><code data-test="move-key-code" aria-label="Key code">{{ groupedCode(r.code) }}</code></p>
        <p v-if="kindSentence(r)" class="text" data-test="move-key-kind">{{ kindSentence(r) }}</p>
        <p class="text muted" data-test="move-key-new-text">Compare it with the code <bdi>{{ r.source }}</bdi> shows, and answer there; nothing is asked of you here. This code stays until the move begins, is cancelled, or 6 hours have passed.</p>
      </template>
    </section>
  </div>
</template>

<style scoped>
.move-key { display: flex; flex-direction: column; }
.banner { padding: 6px 18px; margin: 0; }
.key-row { display: flex; flex-wrap: wrap; align-items: center; gap: 4px 12px; border-left: 3px solid var(--accent); background: var(--info-bg); }
.key-row p { margin: 0; }
.text { flex: 1 1 100%; min-width: 0; overflow-wrap: anywhere; }
.code { flex: 1 1 100%; }
.code code { font-size: 18px; font-weight: 700; letter-spacing: 2px; overflow-wrap: anywhere; }
.muted { color: var(--muted); }
.error { color: var(--bad); flex: 1 1 100%; overflow-wrap: anywhere; }
.buttons { display: flex; flex-wrap: wrap; gap: 8px; }
.buttons button, .key-row > button { min-height: 44px; min-width: 44px; }
</style>
