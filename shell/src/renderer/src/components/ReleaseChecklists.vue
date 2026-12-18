<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { OVERVIEW_CHANGED, RECONNECTED } from '../usePoll';
import type { ReleaseChecklist, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { usePhone } from '../phone';
import { releaseHeadline as headline, releaseLineText as lineText } from '../releaseChecklists';

/**
 * The release setup checklists in Needs you (teams.releaseChecklists): one per team and platform whose release computer
 * is not set up. Each line says ok, or the problem as the check wrote it (the person fixes it on that computer; the app
 * never answers a prompt there, runs sudo or makes a secret). "Check again" runs the team's release-<platform>-check host
 * task (teams.releaseCheckAgain), asked for as any program is. The release script's line has one action: update the
 * checkout (teams.releaseUpdateCheckout), after which the check runs again and its approval is asked as usual. An entry
 * closes when every line is ok. Read once when shown, then again only on overview.changed (the core sends it whenever an
 * entry changes) and after a remote view reconnects; it has no timer of its own. An older core shows nothing.
 */
const props = defineProps<{ api: YawbleApi; pollMs?: number; teamId?: TeamUid }>();
const emit = defineEmits<{ count: [n: number] }>();
const phone = usePhone();

const lists = ref<ReleaseChecklist[]>([]);
watch(() => lists.value.length, (n) => emit('count', n), { immediate: true });
/** The entry a call is under way for ("<teamId>:<platform>"), and the last call's answer or error per entry. */
const busy = ref<string | null>(null);
const said = ref<Record<string, { text: string; error: boolean }>>({});

const key = (c: Pick<ReleaseChecklist, 'teamId' | 'platform'>) => `${c.teamId}:${c.platform}`;

let loading = false;
let again = false;
async function load() {
  if (loading) { again = true; return; }
  loading = true;
  let ok: boolean;
  try {
    do {
      again = false;
      try {
        const all = await props.api.call('teams.releaseChecklists', props.teamId != null ? { teamId: props.teamId } : {});
        lists.value = Array.isArray(all) ? all.filter((c) => c.open !== false) : [];
        ok = true;
      } catch { lists.value = []; ok = false; } // an older core, or one without host tasks: nothing to show
    } while (again);
  } finally { loading = false; }
  return ok;
}

async function checkAgain(c: ReleaseChecklist) {
  busy.value = key(c);
  try {
    const entry = await props.api.call('teams.releaseCheckAgain', { teamId: c.teamId, platform: c.platform });
    said.value = { ...said.value, [key(c)]: { text: 'Checking again…', error: false } };
    if (entry) lists.value = lists.value.map((x) => (key(x) === key(c) ? { ...x, state: 'checking' } : x));
  } catch (e) {
    said.value = { ...said.value, [key(c)]: { text: e instanceof Error ? e.message : String(e), error: true } };
  } finally { busy.value = null; }
  void load();
}

async function updateCheckout(c: ReleaseChecklist) {
  busy.value = key(c);
  try {
    const r = await props.api.call('teams.releaseUpdateCheckout', { teamId: c.teamId, platform: c.platform });
    said.value = { ...said.value, [key(c)]: { text: `${r.message} The check runs again; approve it when it asks.`, error: false } };
  } catch (e) {
    said.value = { ...said.value, [key(c)]: { text: e instanceof Error ? e.message : String(e), error: true } };
  } finally { busy.value = null; }
  void load();
}

// Read once when shown, then only when the core says an entry changed (overview.changed, sent on every change of an
// entry), or when a remote view's socket is open again (an event may have been missed while it was closed). No timer:
// at rest this asks nothing.
let off: (() => void) | null = null;
onMounted(() => {
  void load();
  off = props.api.onEvent?.((e) => { if (e.event === OVERVIEW_CHANGED || e.event === RECONNECTED) void load(); }) ?? null;
});
onBeforeUnmount(() => { off?.(); off = null; });

defineExpose({ load });
</script>

<template>
  <section v-if="lists.length" class="release-checks" :class="{ phone }" data-test="release-checklists">
    <article v-for="c in lists" :key="key(c)" class="entry" data-test="release-checklist" :data-team="c.team" :data-platform="c.platform" :data-state="c.state">
      <p class="title"><b>Needs you</b>: <span data-test="release-checklist-title">{{ headline(c) }}</span></p>
      <ul class="lines">
        <li v-for="(l, i) in c.lines" :key="i" class="line" :class="l.state" data-test="release-check-line" :data-state="l.state">
          <span class="mark" aria-hidden="true">{{ l.state === 'ok' ? 'ok' : l.state === 'fail' ? 'FAIL' : '·' }}</span>
          <span class="text" data-test="release-check-text">{{ lineText(l) }}</span>
          <button v-if="l.action === 'updateCheckout'" type="button" class="small" data-test="release-update-checkout"
            :disabled="busy === key(c)" @click="updateCheckout(c)">Update the checkout</button>
        </li>
      </ul>
      <p v-if="c.result" class="result small" data-test="release-check-result">{{ c.result }}</p>
      <p v-if="said[key(c)]" class="small" :class="{ error: said[key(c)].error }" data-test="release-check-said" role="status">{{ said[key(c)].text }}</p>
      <div class="actions">
        <button type="button" class="small" data-test="release-check-again" :disabled="busy === key(c) || c.state === 'checking'" @click="checkAgain(c)">
          {{ c.state === 'checking' ? 'Checking…' : 'Check again' }}
        </button>
      </div>
    </article>
  </section>
</template>

<style scoped>
.release-checks { display: flex; flex-direction: column; gap: 8px; padding: 8px 18px; border-bottom: 1px solid var(--line); border-left: 3px solid var(--warn); background: var(--side); }
.release-checks.phone { padding: 8px 8px; }
.entry { display: flex; flex-direction: column; gap: 4px; }
.title { margin: 0; font-size: 13px; }
.lines { margin: 0; padding: 0; list-style: none; display: flex; flex-direction: column; gap: 2px; font-size: 12px; }
.line { display: flex; gap: 8px; align-items: baseline; flex-wrap: wrap; }
.mark { flex: none; width: 34px; font-family: var(--mono, monospace); font-weight: 600; }
.line.ok .mark { color: var(--ok); }
.line.fail .mark { color: var(--bad, var(--warn)); }
.text { min-width: 0; overflow-wrap: anywhere; white-space: pre-wrap; }
.result { margin: 0; color: var(--muted); }
.actions { display: flex; gap: 8px; }
.small { font-size: 12px; }
.error { color: var(--bad, var(--warn)); }
p.small { margin: 0; }
</style>
