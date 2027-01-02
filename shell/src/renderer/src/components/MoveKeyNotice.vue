<script setup lang="ts">
import { onBeforeUnmount, ref, watch } from 'vue';
import type { MoveFailedRow, MoveKeyRow, MovePairRow, MoveSendRow, MoveUncheckedRow, MoveWaitRow } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { setIfChanged } from '../usePoll';
import {
  CHANGED_AFTER_UNKNOWN_TEXT, MOVE_KEY_ANSWER_LOCK_MS, MOVE_KEY_POLL_MS, answerFateUnknown, answerRefusalText, answeredSentence, cloudNameText,
  comparedDay, endedSentence, fixedSentence, groupedCode, isCodeRow, isFailedRow, isKeyRow, isKnownRow, isNewComputerRow, isOldComputerRow,
  isPairRow, isQuestionRow, isSendRow, isUncheckedRow, kindSentence, otherName, questionEndedSentence, refusalChangedCode, refusalEndsRow, rowKey,
  sendAnsweredSentence, uncheckedAnsweredSentence, unknownAnswerSentence,
} from '../moveKey';

// What of team moves waits for the person. The code of the two computers' keys, compared and answered on both; the question
// before secrets leave the old computer; a move that comes without a package check; a package that did not pass its check; and
// the key code of a move without a check, where the old computer shows its code with Same / Not the same and the new one shows
// its code and says where to answer. One notice per waiting row, at the top of the window on any page; it is not a dialog and
// does not take the focus. The core pushes nothing, so the window asks every few seconds, only at the computer's own window and
// only while Team moves is on, never two asks at once.
// The code goes back to the core exactly as it came; a click answers only the code that was on screen. A code or a question that
// was on screen and goes without an answer is said to have ended; a later code for the same move or team is hidden until the
// person asks to see it, so the person never answers a code they have not looked at.
const props = defineProps<{ api: YawbleApi; on: boolean }>();

const rows = ref<MoveWaitRow[]>([]);
/** The answer on its way: every button is off meanwhile. */
const answering = ref<string | null>(null);
/** The refusal of the last answer, per move. */
const problems = ref<Record<string, string>>({});
/** The codes answered here that are on screen, per move: only these can be answered. */
const shown = ref<Record<string, { team: string; code: string }>>({});
/** Said once, until dismissed: a comparison that ended under the person, or what the person answered. */
const notices = ref<{ id: number; kind: 'ended' | 'answered'; text: string }[]>([]);
let noticeId = 0;
/** The answers are off for a moment after the list of rows changed, so a click meant for one row never lands on another. */
const locked = ref(false);
let lockTimer: ReturnType<typeof setTimeout> | null = null;
/** Every move and team whose code has been on screen, and the codes the person asked to see. */
const seenMoves = new Set<string>();
const seenTeams = new Set<string>();
const revealed = new Set<string>();
/** The questions on screen, by row: a question has no code, so it is never hidden. */
const asked = new Map<string, { moveId: string; team: string }>();
/**
 * The first answer per row whose call failed without a code: it may have arrived. Kept until the end of that row is told or
 * a later answer for it is accepted; a refusal that leaves the row says nothing about the earlier answer.
 */
const unknownAnswers = new Map<string, string>();

let timer: ReturnType<typeof setInterval> | null = null;
let reading = false;
/** Moved on by every answer, so a read that began before it cannot put back what the answer changed. */
let generation = 0;

const isShown = (r: MoveKeyRow | MovePairRow) => shown.value[r.moveId]?.code === r.code;
const isHidden = (r: MoveWaitRow) => isCodeRow(r) && !isShown(r);

function lock() {
  locked.value = true;
  if (lockTimer) clearTimeout(lockTimer);
  lockTimer = setTimeout(() => { locked.value = false; lockTimer = null; }, MOVE_KEY_ANSWER_LOCK_MS);
}

function note(kind: 'ended' | 'answered', text: string) {
  notices.value = [...notices.value, { id: ++noticeId, kind, text }];
}

function setProblem(moveId: string, text: string) { problems.value = { ...problems.value, [moveId]: text }; }

function show(r: MoveKeyRow | MovePairRow) {
  shown.value = { ...shown.value, [r.moveId]: { team: r.team, code: r.code } };
  seenMoves.add(r.moveId);
  seenTeams.add(r.team);
}

function drop(moveId: string) {
  const g = { ...shown.value };
  delete g[moveId];
  shown.value = g;
}

/** Says, once, that the fate of an earlier answer for this row is not known; false when there was no such answer. */
function noteUnknown(key: string, moveId: string, team: string): boolean {
  const label = unknownAnswers.get(key);
  if (label === undefined) return false;
  unknownAnswers.delete(key);
  // The error under the row was about that answer, never about a code that comes later for the same move.
  setProblem(moveId, '');
  note('ended', unknownAnswerSentence(team, label));
  return true;
}

/** Sorts the rows with a code into on screen and hidden, and says what went without an answer, or with one that may not have arrived. */
function sort(list: MoveWaitRow[]) {
  const codes = list.filter(isCodeRow);
  for (const [moveId, s] of Object.entries(shown.value)) {
    if (codes.some((r) => r.moveId === moveId && r.code === s.code)) continue;
    drop(moveId);
    setProblem(moveId, '');
    if (!noteUnknown(`${moveId}|${s.code}`, moveId, s.team)) note('ended', endedSentence(s.team));
  }
  for (const r of codes) {
    if (isShown(r)) continue;
    if (revealed.has(rowKey(r)) || (!seenMoves.has(r.moveId) && !seenTeams.has(r.team))) show(r);
  }
  const questions = list.filter(isQuestionRow);
  for (const [key, q] of [...asked]) {
    if (questions.some((r) => rowKey(r) === key)) continue;
    asked.delete(key);
    setProblem(q.moveId, '');
    if (!noteUnknown(key, q.moveId, q.team)) note('ended', questionEndedSentence(q.team));
  }
  for (const r of questions) asked.set(rowKey(r), { moveId: r.moveId, team: r.team });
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
      const next: MoveWaitRow[] = Array.isArray(list) ? list.filter(isKnownRow) : [];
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
    seenMoves.clear(); seenTeams.clear(); revealed.clear(); asked.clear(); unknownAnswers.clear();
    return;
  }
  void read();
  timer = setInterval(() => { void read(); }, MOVE_KEY_POLL_MS);
}, { immediate: true });
onBeforeUnmount(() => { stop(); if (lockTimer) clearTimeout(lockTimer); });

/** Takes a row that is over out of the window; nothing more is said about it than the caller says. */
function forget(row: MoveWaitRow) {
  rows.value = rows.value.filter((r) => r.moveId !== row.moveId);
  drop(row.moveId);
  asked.delete(rowKey(row));
}

/**
 * Sends one answer for the row the person saw on screen (the row of this render), never for a newer one. `label`: the button,
 * named when the answer's fate is not known. `said`: what is told once it is accepted.
 */
async function submit(row: MoveWaitRow, label: string, said: string | null, send: () => Promise<unknown>) {
  if (answering.value || locked.value) return;
  const key = rowKey(row);
  if (isHidden(row) || !rows.value.some((r) => rowKey(r) === key)) { void read(); return; }
  answering.value = row.moveId;
  setProblem(row.moveId, '');
  try {
    await send();
    // An answered row is gone from the core's list: say what was answered, once.
    forget(row);
    unknownAnswers.delete(key);
    if (said) note('answered', said);
    lock();
  } catch (e) {
    if (refusalEndsRow(e)) {
      forget(row);
      if (!noteUnknown(key, row.moveId, row.team)) note('ended', `${answerRefusalText(e, !isCodeRow(row))} (Team ${row.team}.)`);
      lock();
    } else {
      // The code changed: what the core holds now is hidden until the person asks to see it, and nothing is answered for it.
      const changed = refusalChangedCode(e);
      if (changed) drop(row.moveId);
      const afterUnknown = changed && noteUnknown(key, row.moveId, row.team);
      setProblem(row.moveId, afterUnknown ? CHANGED_AFTER_UNKNOWN_TEXT : answerRefusalText(e, !isCodeRow(row)));
      // Not when the notice was turned off meanwhile: then the row is no longer on screen and nothing of it is kept.
      const onScreen = isCodeRow(row) ? isShown(row) : asked.has(key);
      if (answerFateUnknown(e) && onScreen && !unknownAnswers.has(key)) unknownAnswers.set(key, label);
      // The row stays and its refusal shows: a click meant for the row below it must not land on this one.
      lock();
    }
  } finally {
    generation++;
    answering.value = null;
    await read();
  }
}

function answer(row: MoveKeyRow | MovePairRow, same: boolean) {
  return submit(row, same ? 'Same' : 'Not the same', answeredSentence(row, same),
    () => props.api.call('teams.moveKeyAnswer', { moveId: row.moveId, same, code: row.code }));
}
function answerSend(row: MoveSendRow, send: boolean) {
  return submit(row, send ? 'Send the secrets' : 'Don\'t send', sendAnsweredSentence(row, send),
    () => props.api.call('teams.moveSecretsAnswer', { moveId: row.moveId, send }));
}
function answerUnchecked(row: MoveUncheckedRow, allow: boolean) {
  return submit(row, allow ? 'Take it without the check' : 'Stop the move', uncheckedAnsweredSentence(row, allow),
    () => props.api.call('teams.moveUncheckedAnswer', { moveId: row.moveId, allow }));
}
function dismissFailure(row: MoveFailedRow) {
  return submit(row, 'Dismiss', null, () => props.api.call('teams.moveFailureDismiss', { moveId: row.moveId }));
}

/** The person asked to see the code that came after one they saw. */
function reveal(row: MoveKeyRow | MovePairRow) {
  revealed.add(rowKey(row));
  show(row);
  lock();
}

function dismiss(id: number) { notices.value = notices.value.filter((n) => n.id !== id); lock(); }

/** The row's name for tests, and how loud it is. */
function testName(r: MoveWaitRow): string {
  if (isSendRow(r)) return 'move-send';
  if (isUncheckedRow(r)) return 'move-unchecked';
  if (isFailedRow(r)) return 'move-failed';
  const side = isOldComputerRow(r) ? 'old' : 'new';
  return `${isPairRow(r) ? 'move-pair' : 'move-key'}-${side}${isHidden(r) ? '-hidden' : ''}`;
}
function tone(r: MoveWaitRow): string {
  if (isFailedRow(r)) return 'tone-bad';
  return isUncheckedRow(r) || (isPairRow(r) && r.keyChanged && !isHidden(r)) ? 'tone-warn' : '';
}
</script>

<template>
  <div v-if="rows.length || notices.length" class="move-key" data-test="move-key" role="status" aria-live="polite">
    <p v-for="n in notices" :key="n.id" class="banner key-row" :data-test="n.kind === 'ended' ? 'move-key-ended' : 'move-key-answered'">
      <span class="text">{{ n.text }}</span>
      <button type="button" :data-test="n.kind === 'ended' ? 'move-key-ended-dismiss' : 'move-key-answered-dismiss'" @click="dismiss(n.id)">Dismiss</button>
    </p>
    <section v-for="r in rows" :key="r.moveId" class="banner key-row" :class="tone(r)" :data-test="testName(r)" :data-move="r.moveId">
      <!-- A code that came after one the person saw. -->
      <template v-if="isCodeRow(r) && !isShown(r)">
        <p class="text" data-test="move-key-hidden-text">A new {{ isPairRow(r) ? 'code' : 'key code' }} is waiting for the move of the team <bdi data-test="move-key-team">{{ r.team }}</bdi> {{ isOldComputerRow(r) ? 'to' : 'from' }} <bdi data-test="move-key-other">{{ otherName(r) }}</bdi>. It is a new code, not the one you saw before, and it must be compared again from the start.</p>
        <p v-if="problems[r.moveId]" class="error" role="alert" data-test="move-key-error">{{ problems[r.moveId] }}</p>
        <div class="buttons">
          <button type="button" class="primary" data-test="move-key-show" :disabled="locked" @click="reveal(r)">Show the new code</button>
        </div>
      </template>
      <!-- The code of the two computers' keys, on both. -->
      <template v-else-if="isPairRow(r)">
        <p v-if="r.keyChanged" class="text" data-test="move-pair-changed"><b><bdi>{{ otherName(r) }}</bdi> has a new key.</b> It is not the one you compared{{ r.comparedBefore ? ` on ${comparedDay(r.comparedBefore)}` : ' before' }}. That happens when Yawble was set up again on that computer or its saved key was lost, or when this is another computer with the same name. If none of these is so, choose <b>Not the same</b>.</p>
        <p v-else-if="r.otherAsks" class="text" data-test="move-pair-asks"><b><bdi>{{ otherName(r) }}</bdi> asks you to compare again.</b></p>
        <p class="text" data-test="move-pair-lead"><component :is="r.keyChanged || r.otherAsks ? 'span' : 'b'">Moving the team <bdi data-test="move-key-team">{{ r.team }}</bdi> {{ isOldComputerRow(r) ? 'to' : 'here from' }} <bdi data-test="move-key-other">{{ otherName(r) }}</bdi><bdi>{{ cloudNameText(r) }}</bdi>.</component> {{ r.keyChanged || r.otherAsks ? `Compare this code with the one ${otherName(r)} shows in its own Yawble window.` : 'This is the first move between these two computers, so compare this code once.' }}</p>
        <p v-if="r.compareHint" class="text" data-test="move-pair-hint">If you compared these two before and did not choose Forget since, choose <b>Not the same</b>.</p>
        <p class="code"><code data-test="move-key-code" aria-label="Code">{{ groupedCode(r.code) }}</code></p>
        <p v-if="r.secrets === true" class="text" data-test="move-pair-secrets">This move includes the team's secrets. <b>Same</b> also sends them to <bdi>{{ otherName(r) }}</bdi>.</p>
        <p class="text muted" data-test="move-pair-how">Read the other code on the screen of the computer you call <bdi>{{ otherName(r) }}</bdi>: Yawble will remember that computer by this name. This computer's ID is <code class="id" data-test="move-pair-own-id">{{ groupedCode(r.ownDeviceId) }}</code> and <bdi>{{ otherName(r) }}</bdi>'s is <code class="id" data-test="move-pair-other-id">{{ groupedCode(r.deviceId) }}</code>; <bdi>{{ otherName(r) }}</bdi> shows the same two. Compare the code, not only the IDs. If <bdi>{{ otherName(r) }}</bdi> shows no code for this move, or another code, choose <b>Not the same</b>.</p>
        <p v-if="problems[r.moveId]" class="error" role="alert" data-test="move-key-error">{{ problems[r.moveId] }}</p>
        <div class="buttons">
          <button type="button" class="primary" data-test="move-key-same" :disabled="!!answering || locked" @click="answer(r, true)">Same</button>
          <button type="button" data-test="move-key-different" :disabled="!!answering || locked" @click="answer(r, false)">Not the same</button>
        </div>
      </template>
      <!-- Before the secrets of a checked move leave this computer. -->
      <template v-else-if="isSendRow(r)">
        <p class="text" data-test="move-send-text"><b>Send the secrets of <bdi>{{ r.team }}</bdi> to <bdi>{{ r.target }}</bdi><bdi>{{ cloudNameText(r) }}</bdi>?</b> <template v-if="r.comparedBefore">You compared codes with <bdi>{{ r.target }}</bdi> on {{ comparedDay(r.comparedBefore) }}. </template>Choose <b>Don't send</b> if you did not start this move.</p>
        <p v-if="problems[r.moveId]" class="error" role="alert" data-test="move-key-error">{{ problems[r.moveId] }}</p>
        <div class="buttons">
          <button type="button" class="primary" data-test="move-send-yes" :disabled="!!answering || locked" @click="answerSend(r, true)">Send the secrets</button>
          <button type="button" data-test="move-send-no" :disabled="!!answering || locked" @click="answerSend(r, false)">Don't send</button>
        </div>
      </template>
      <!-- A move that comes without a package check, before anything is unpacked here. -->
      <template v-else-if="isUncheckedRow(r)">
        <p class="text" data-test="move-unchecked-text"><b>This move of <bdi>{{ r.team }}</bdi> from <bdi>{{ r.source }}</bdi><bdi>{{ cloudNameText(r) }}</bdi> comes without a package check.</b> <template v-if="r.comparedBefore">You compared codes with <bdi>{{ r.source }}</bdi> on {{ comparedDay(r.comparedBefore) }}, so its moves normally come with one. Choose <b>Stop the move</b> unless you chose "Move without the check" or put an older Yawble on <bdi>{{ r.source }}</bdi>.</template><template v-else-if="r.listEmpty">This computer has compared codes before, but no longer remembers with which computers. If <bdi>{{ r.source }}</bdi> was one of them, its moves normally come with a check: choose <b>Stop the move</b> unless you chose "Move without the check" or <bdi>{{ r.source }}</bdi> has an older Yawble. The name <bdi>{{ r.source }}</bdi> comes from Yawble Cloud: go on only if you started this move yourself.</template><template v-else>That is normal when <bdi>{{ r.source }}</bdi> has an older Yawble. It would also happen if someone had removed the check on the way. The name <bdi>{{ r.source }}</bdi> comes from Yawble Cloud: go on only if you started this move yourself.</template></p>
        <p class="text" data-test="move-unchecked-codes">If you take it, compare the package codes after the move: they are then the only check. (A very old Yawble shows none.)</p>
        <p v-if="problems[r.moveId]" class="error" role="alert" data-test="move-key-error">{{ problems[r.moveId] }}</p>
        <div class="buttons">
          <button type="button" data-test="move-unchecked-take" :disabled="!!answering || locked" @click="answerUnchecked(r, true)">Take it without the check</button>
          <button type="button" class="primary" data-test="move-unchecked-stop" :disabled="!!answering || locked" @click="answerUnchecked(r, false)">Stop the move</button>
        </div>
      </template>
      <!-- A package that did not pass its check, until dismissed. -->
      <template v-else-if="isFailedRow(r)">
        <p class="text" data-test="move-failed-text"><b>The move of <bdi>{{ r.team }}</bdi> from <template v-if="r.nameFromCloud">a computer the cloud calls </template><bdi>{{ r.source }}</bdi><bdi>{{ cloudNameText(r) }}</bdi> was stopped: the package did not pass its check.</b> Nothing was unpacked. The team stays on <template v-if="r.nameFromCloud">that computer</template><bdi v-else>{{ r.source }}</bdi>.</p>
        <p v-if="problems[r.moveId]" class="error" role="alert" data-test="move-key-error">{{ problems[r.moveId] }}</p>
        <div class="buttons">
          <button type="button" data-test="move-failed-dismiss" :disabled="!!answering || locked" @click="dismissFailure(r)">Dismiss</button>
        </div>
      </template>
      <!-- The key code of a move without a check. -->
      <template v-else-if="isKeyRow(r) && isOldComputerRow(r)">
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
      <template v-else-if="isKeyRow(r) && isNewComputerRow(r)">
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
/* Not .warn: the app's own class of that name colours the text too. */
.key-row.tone-warn { border-left-color: var(--warn-edge); background: var(--warn-bg); }
.key-row.tone-bad { border-left-color: var(--bad-line); background: var(--bad-bg); }
.key-row p { margin: 0; }
.text { flex: 1 1 100%; min-width: 0; overflow-wrap: anywhere; }
.code { flex: 1 1 100%; }
.code code { font-size: 18px; font-weight: 700; letter-spacing: 2px; overflow-wrap: anywhere; }
.id { white-space: nowrap; }
.muted { color: var(--muted); }
.error { color: var(--bad); flex: 1 1 100%; overflow-wrap: anywhere; }
.buttons { display: flex; flex-wrap: wrap; gap: 8px; }
.buttons button, .key-row > button { min-height: 44px; min-width: 44px; }
</style>
