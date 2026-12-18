<script setup lang="ts">
import type { TeamUid } from '../../../shared/coreTypes';
import { computed, ref } from 'vue';
import MemberAvatar from '../faces/MemberAvatar.vue';
import type { MemberState } from '../faces/faces';
import LoadingNote from '../components/LoadingNote.vue';
import CommitText from '../components/CommitText.vue';
import { useNarrow } from '../narrowScreen';
import { memberKey, spaced, type ActivityRow, type TeamSnapshot } from './model';
import { Palette } from './palette';

/**
 * The Monitor's activity list beside the wall: newest first, only the picked team's or member's rows when one is
 * picked (with Open team and, for a member, Terminal). It folds to a thin rail to give the wall the room; how the
 * person left it is kept (on a phone it starts collapsed, a bar under the timeline, and how it is left there is not
 * kept, so the desktop's choice stands).
 */
const props = defineProps<{
  teams: TeamSnapshot[]; activity: ActivityRow[]; picked: string | null; loaded: boolean; replaying: boolean;
  /** The replay's playhead (ms), or null live: the rows' ages count from it. */
  playhead: number | null;
  rowState: (team: string, member: string) => MemberState;
}>();
const emit = defineEmits<{ unpick: []; openTeam: [teamId: TeamUid]; openTerminal: [teamId: TeamUid, memberId: number] }>();

const phone = useNarrow();
const activityOpen = ref(phone.value ? false : (() => { try { return localStorage.getItem('yawble.monitor.activity') !== 'collapsed'; } catch { return true; } })());
function toggleActivity(): void {
  activityOpen.value = !activityOpen.value;
  if (phone.value) return;
  try { localStorage.setItem('yawble.monitor.activity', activityOpen.value ? 'open' : 'collapsed'); } catch { /* not kept */ }
}

const pickedTeam = computed(() => {
  if (!props.picked) return null;
  for (const t of props.teams) {
    if (props.picked === `t:${t.name.toLowerCase()}`) return { team: t, member: null };
    const m = t.members.find((x) => memberKey(t.name, x.name) === props.picked);
    if (m) return { team: t, member: m };
  }
  return null;
});
const shown = computed(() => {
  const p = pickedTeam.value;
  if (!p) return props.activity;
  return props.activity.filter((r) => r.team.toLowerCase() === p.team.name.toLowerCase() && (!p.member || r.member?.toLowerCase() === p.member.name.toLowerCase()));
});

function openPicked() {
  const p = pickedTeam.value;
  if (p) emit('openTeam', p.team.id);
}
/** A picked member's terminal: on its team page, in that member's pane (App, memberTerminal.ts). */
function openPickedTerminal() {
  const p = pickedTeam.value;
  if (p?.member) emit('openTerminal', p.team.id, p.member.id);
}

function ago(at: string): string {
  const s = Math.max(0, ((props.playhead ?? Date.now()) - new Date(at).getTime()) / 1000);
  if (s < 60) return 'now';
  if (s < 3600) return `${Math.floor(s / 60)}m`;
  if (s < 86400) return `${Math.floor(s / 3600)}h`;
  return new Date(at).toLocaleDateString();
}
</script>

<template>
  <aside class="activity" :class="{ collapsed: !activityOpen }" data-test="monitor-activity">
    <button v-if="!activityOpen" class="rail" title="Show the activity" aria-label="Show the activity" aria-expanded="false"
      data-test="monitor-activity-toggle" @click="toggleActivity">
      <span class="chev">‹</span><span class="rail-label">Activity</span>
    </button>
    <header v-if="activityOpen">
      <template v-if="pickedTeam">
        <span class="pick">{{ pickedTeam.member ? spaced(pickedTeam.member.name) : pickedTeam.team.name }}</span>
        <button class="ctl" data-test="monitor-open-team" @click="openPicked">Open team</button>
        <button v-if="pickedTeam.member" class="ctl" data-test="monitor-open-terminal" :title="`Open ${spaced(pickedTeam.member.name)}'s terminal on the team page`" @click="openPickedTerminal">Terminal</button>
        <button class="ctl" title="Show everything" data-test="monitor-unpick" @click="emit('unpick')">×</button>
      </template>
      <span v-else class="pick">Activity<template v-if="replaying"> · replay</template></span>
      <button class="ctl" title="Hide the activity" aria-label="Hide the activity" aria-expanded="true" data-test="monitor-activity-toggle" @click="toggleActivity">›</button>
    </header>
    <ol v-if="activityOpen">
      <li v-for="r in shown" :key="r.key" :style="{ '--tone': Palette[r.tone] }" data-test="monitor-row">
        <MemberAvatar v-if="r.member" :team="r.team" :member="r.member" :state="rowState(r.team, r.member)" :size="22" wall />
        <span v-else class="noface" />
        <div class="line">
          <div><b>{{ r.verb }}</b> <template v-if="r.verb.endsWith('told')">{{ r.who }}</template><template v-else>· {{ r.who }}</template> <span class="dim">· {{ r.team }} · {{ ago(r.at) }}</span></div>
          <div v-if="r.text" class="text"><CommitText :text="r.text" :team="r.team" /></div>
        </div>
      </li>
      <li v-if="!loaded" class="none"><LoadingNote text="Loading activity…" /></li>
      <li v-else-if="!shown.length" class="dim none">Nothing yet.</li>
    </ol>
  </aside>
</template>

<style scoped>
.ctl { background: rgba(12, 19, 34, .85); color: #e2e8f0; border: 1px solid #1e293b; border-radius: 6px; padding: 3px 10px; font-size: 12px; }
.ctl:hover:not(:disabled) { border-color: #38bdf8; }
.dim { color: #94a3b8; }
.activity { width: 22rem; flex: none; display: flex; flex-direction: column; border-left: 1px solid #1e293b; background: #0c1322; min-height: 0; }
.activity.collapsed { width: 2.25rem; }
.rail { flex: 1; display: flex; flex-direction: column; align-items: center; gap: 10px; padding: 10px 0; border: 0; background: transparent; color: #94a3b8; cursor: pointer; }
.rail:hover { color: #e2e8f0; background: #111a2e; }
.chev { font-size: 16px; line-height: 1; }
.rail-label { writing-mode: vertical-rl; transform: rotate(180deg); font-size: 12px; font-weight: 600; letter-spacing: .04em; }
.activity header { display: flex; align-items: center; gap: 6px; padding: 10px 12px; border-bottom: 1px solid #1e293b; }
.pick { flex: 1; font-weight: 600; font-size: 13px; }
.activity ol { list-style: none; margin: 0; padding: 4px 0; overflow-y: auto; overflow-x: hidden; flex: 1; }
.activity li { display: flex; gap: 6px; padding: 6px 12px 6px 9px; border-left: 3px solid var(--tone); font-size: 12px; animation: row-in .5s ease-out; }
.activity li + li { border-top: 1px solid rgba(30, 41, 59, .6); }
.line { min-width: 0; flex: 1; }
.text { color: #cbd5e1; overflow: hidden; display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; }
.noface { width: 30px; flex: none; }
.none { border-left-color: transparent !important; }
@keyframes row-in { from { opacity: 0; transform: translateX(12px); } }
@media (prefers-reduced-motion: reduce) { .activity li { animation: none; } }
@media (max-width: 900px) { .activity { width: auto; height: 40%; border-left: 0; border-top: 1px solid #1e293b; } .activity.collapsed { width: auto; height: 2.25rem; } .rail { flex-direction: row; justify-content: center; } .rail-label { writing-mode: horizontal-tb; transform: none; } }
/* A phone: the activity is a 44 px bar (open: half the height). */
@media (max-width: 759.98px) {
  .activity { height: 50%; }
  .activity.collapsed { height: 44px; }
  .activity header .ctl { min-height: 44px; min-width: 44px; }
}
</style>
