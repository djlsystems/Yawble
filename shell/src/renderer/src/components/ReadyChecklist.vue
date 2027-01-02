<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import BusyLabel from './BusyLabel.vue';
import LinkChoiceRow from './LinkChoiceRow.vue';
import ReadyAllow from './ReadyAllow.vue';
import ReadyValues from './ReadyValues.vue';
import SetupEntryDialog from './SetupEntryDialog.vue';
import { errorText, resolveApi } from '../api';
import { candidateName, hasChoice, useLinkChoices } from '../linkChoices';
import { loadNotOffered } from '../notOffered';
import { isCliItem, NOT_OFFERED_WORDS, notOfferedItem, readyKindWords, toCheck } from '../readiness';
import { closeReady, readyClosed, reopenReady } from '../readyClosed';
import { addReadyNotes, closeReadyNotes, readyNotes } from '../readyNotes';
import { fieldsTypable, readyKey } from '../readyValues';
import { readOnly } from '../remoteAccess';
import { nextToSetUp, offersSetUp, type RulesOffer } from '../setupEntry';
import type { ImportLink, LinkCandidate, NotOfferedAgent, ReadyItem, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';

/**
 * The team's "Ready on this computer" checklist (teams.readyChecklist): after an import or a move, what still fails here,
 * each with its fix. Each item goes once it is done; with none left the list is not shown. The team can work meanwhile.
 * An item about a Connection or integration of the file has the import's link row with a Link button (teams.readyLink);
 * after a link, `linked` asks the page to read the list again. A read-only viewer sees no link row. While the entry is
 * `missing`, the core's `fails` and `fix` say that it is not on this computer and what to do: the row does not repeat it.
 * The core's `fix` sends the person to Settings; where the row has the Set up button, the fix is to press that (fixText).
 * The X closes the box to one small line that opens it again; it comes back by itself when it lists something new (readyClosed.ts).
 * What a link did not take over (the core's notes) stays above it until closed, also once the box is gone (readyNotes.ts).
 */
const props = defineProps<{ items: ReadyItem[]; teamId?: TeamUid; api?: YawbleApi }>();
const emit = defineEmits<{ linked: [] }>();

// The agents that are not offered, read only once an item is about an agent CLI: that item is then not "missing".
const notOffered = ref<NotOfferedAgent[]>([]);
watch(() => props.items.some(isCliItem), async (any) => {
  if (any) notOffered.value = await loadNotOffered(resolveApi(props.api));
}, { immediate: true });
/** The item's `fails` is who uses the agent and the notice, which says what to do: it stands alone, with no "Fix" repeating it. */
function saysItAll(it: ReadyItem): boolean {
  const agent = notOfferedItem(it, notOffered.value);
  return !!agent && it.fails.includes(agent.notice);
}

const fixText = (it: ReadyItem): string =>
  (it.link?.state === 'missing' && offersSetUp(it.link) ? 'press Set up below. It takes you through each step and links it to this team.' : it.fix);

const choices = useLinkChoices(() => props.items.flatMap((i) => (i.link ? [i.link] : [])));
/** The key of the entry being linked: one at a time. */
const linking = ref<string | null>(null);
/** The name of the Connection whose value is being kept: one at a time. */
const keeping = ref<string | null>(null);
/** The last refusal of keeping a value, beside the row it is about. */
const keepRefused = ref<{ name: string; text: string } | null>(null);
/** The last refusal, beside the row it is about. */
const refused = ref<{ key: string; text: string } | null>(null);

function pick(link: ImportLink, to: Parameters<typeof choices.setPick>[1]) {
  if (refused.value?.key === link.key) refused.value = null;
  choices.setPick(link, to);
}
function linkLabel(link: ImportLink): string | undefined {
  const c = choices.chosenOf(link);
  return c ? `Link ${link.name} to ${candidateName(c.target)}` : undefined;
}
async function doLink(link: ImportLink) {
  const c = choices.chosenOf(link);
  if (!c || !props.teamId || linking.value !== null) return;
  linking.value = link.key;
  refused.value = null;
  const teamId = props.teamId;
  try {
    addReadyNotes(teamId, await sendLink(link.key, c.target.id, c.withRules, c.confirmedService));
    emit('linked');
  } catch (e) {
    refused.value = { key: link.key, text: errorText(e) };
  } finally { linking.value = null; }
}
/** Links, and answers the core's notes about allowed actions it did not add (an older core sends none). */
async function sendLink(key: string, targetId: number, withRules: boolean, confirmedService?: string): Promise<string[]> {
  const r = await resolveApi(props.api).call('teams.readyLink', { teamId: props.teamId!, key, targetId, withRules, ...(confirmedService !== undefined ? { confirmedService } : {}) });
  return r?.notes ?? [];
}

// "Set up" on a row: the guided setup, which links at once. The list is read again when it closes, so the row stays under it.
const setting = ref<ImportLink | null>(null);
const setUpLinked = ref(false);
async function setUpDone(link: ImportLink, target: LinkCandidate, confirmedService: string, withRules: boolean) {
  // a target the file's matches list is an ordinary link; anything else goes with the service the person confirmed.
  // With the rules it is one of the matches as they are now (offerRules), whatever the row was read with.
  const notes = await sendLink(link.key, target.id, withRules, withRules || link.candidates.some((c) => c.id === target.id) ? undefined : confirmedService);
  setUpLinked.value = true;
  linkedNow.value.add(link.key);
  const left = withRules ? await rulesNotTaken(link, target, notes) : undefined;
  // The dialog shows them at its end, where they stay until it is closed.
  return [...notes, ...(left ? [left] : [])].join('\n') || undefined;
}
/** The file's allowed actions go to the file's service only: the entry is matched again now that the target is here. */
async function offerRules(link: ImportLink, target: LinkCandidate): Promise<RulesOffer> {
  if (!link.rules.length) return null;
  const r = await resolveApi(props.api).call('teams.readyChecklist', { teamId: props.teamId! });
  const now = r.items.find((i) => i.link?.key === link.key)?.link?.candidates.find((c) => c.id === target.id);
  return now && now.match !== 'nameOnly' ? 'offer' : 'notSame';
}
/**
 * For an API or website the team's checklist is also read: it says which actions are allowed now, also when the core named
 * none (an older core answers ok without a word). One that a note already names is not said again.
 */
async function rulesNotTaken(link: ImportLink, target: LinkCandidate, notes: readonly string[]): Promise<string | undefined> {
  if (link.type !== 'api' && link.type !== 'website') return undefined;
  let allowed: string[] = [];
  try {
    const list = await resolveApi(props.api).call('integrations.checklist', { kind: 'api', name: target.name, teamId: props.teamId! });
    allowed = list.nodes.filter((n) => n.teamDecision === 'allow').map((n) => n.path);
  } catch { /* its actions were never read: none was taken over */ }
  const left = link.rules.filter((p) => !allowed.includes(p.trim()) && !notes.some((n) => n.includes(`'${p}'`)));
  return left.length ? `Linked, but these allowed actions were not taken over: ${left.join(', ')}. Allow them in Settings > Integrations.` : undefined;
}
// The list is read again only when the dialog closes: what was linked since is not offered as the next one.
const linkedNow = ref(new Set<string>());
watch(() => props.items, () => linkedNow.value.clear());
const nextSetUp = computed(() => (setting.value
  ? nextToSetUp(props.items.flatMap((i) => (i.link ? [i.link] : [])), setting.value.key, (l) => linkedNow.value.has(l.key))
  : null));
function setUpClosed(left: boolean) {
  setting.value = null;
  if (left || setUpLinked.value) emit('linked');
  setUpLinked.value = false;
}
/** Keeping the present value is the person's own act at this computer's window: never offered to a viewer or in a remote view. */
function canKeep(it: ReadyItem): boolean {
  return !!it.keepable && !!props.teamId && !readOnly.value && !props.api?.remote;
}
async function keepValue(it: ReadyItem) {
  if (!props.teamId || keeping.value !== null) return;
  keeping.value = it.name;
  keepRefused.value = null;
  try {
    await resolveApi(props.api).call('teams.readyKeepValue', { teamId: props.teamId, name: it.name });
    emit('linked');
  } catch (e) {
    keepRefused.value = { name: it.name, text: errorText(e) };
  } finally { keeping.value = null; }
}
</script>

<template>
  <div v-if="teamId && readyNotes(teamId).length" class="ready notes" role="status" data-test="ready-notes">
    <div class="said"><p v-for="n in readyNotes(teamId)" :key="n" class="small warn"><bdi>{{ n }}</bdi></p></div>
    <button type="button" class="close" aria-label="Close this note" title="Close" data-test="ready-notes-close" @click="closeReadyNotes(teamId)">✕</button>
  </div>
  <button v-if="items.length && teamId && readyClosed(teamId, items)" type="button" class="reopen small muted" data-test="ready-reopen" @click="reopenReady(teamId)">Ready on this computer: {{ items.length === 1 ? '1 thing' : `${items.length} things` }} to do</button>
  <section v-else-if="items.length" class="ready" role="region" aria-label="Ready on this computer" data-test="ready-checklist">
    <p class="title"><strong>Ready on this computer</strong> <span class="muted small">{{ items.length === 1 ? '1 thing' : `${items.length} things` }} to do</span><button v-if="teamId" type="button" class="close" aria-label="Close Ready on this computer" title="Close" data-test="ready-close" @click="closeReady(teamId, items)">✕</button></p>
    <p class="small muted" data-test="ready-intro">This team was imported or moved here. It can work now; <template v-if="items.some(i => i.unchecked)">what is listed here needs your attention, and what could be checked{{ items.some(toCheck) ? ' and is not marked "To check"' : '' }} fails until you fix it.</template><template v-else-if="items.some(toCheck)">what is listed here needs your attention, and what is not marked "To check" fails until you fix it.</template><template v-else>what is listed here fails until you fix it.</template></p>
    <ul>
      <li v-for="(it, i) in items" :key="readyKey(it, i)" data-test="ready-item" :data-kind="it.kind" :data-what="it.what">
        <span class="muted">{{ notOfferedItem(it, notOffered) ? NOT_OFFERED_WORDS : readyKindWords(it.kind) }}:</span> <b data-test="ready-name">{{ notOfferedItem(it, notOffered)?.name ?? it.name }}</b>
        <div class="small" data-test="ready-fails"><template v-if="it.unchecked || saysItAll(it)">{{ it.fails }}</template><template v-else><span class="warn">{{ toCheck(it) ? 'To check:' : 'Fails until done:' }}</span> {{ it.fails }}</template></div>
        <ReadyValues v-if="it.what === 'connection' || it.what === 'mcpEnv' || it.what === 'signIn'" :item="it" :api="api" @saved="emit('linked')" />
        <ReadyAllow v-if="it.what === 'integration' || it.what === 'program'" :item="it" :team-id="teamId" :api="api" @allowed="emit('linked')" />
        <div v-if="!saysItAll(it) && !(!readOnly && (fieldsTypable(it) || it.what === 'integration' || it.what === 'program'))" class="small" data-test="ready-fix"><span class="muted">Fix:</span> {{ fixText(it) }}</div>
        <div v-if="canKeep(it)" class="small keep">
          <button type="button" data-test="ready-keep" :disabled="keeping !== null" @click="keepValue(it)"><BusyLabel :busy="keeping === it.name" text="Keeping...">Keep this value</BusyLabel></button>
          <p v-if="keepRefused?.name === it.name" class="error small" role="alert" data-test="ready-keep-refused">{{ keepRefused.text }}</p>
        </div>
        <LinkChoiceRow v-if="it.link && !readOnly" class="link" :link="it.link" :pick="choices.pickOf(it.link)" :disabled="linking !== null" :missing-said="it.link.state === 'missing'" @pick="pick(it.link, $event)" @set-up="setting = it.link">
          <div v-if="hasChoice(it.link)">
            <button type="button" data-test="ready-link" :disabled="linking !== null || !choices.chosenOf(it.link)" :aria-label="linkLabel(it.link)" @click="doLink(it.link)"><BusyLabel :busy="linking === it.link.key" text="Linking…">Link</BusyLabel></button>
          </div>
          <p v-if="refused?.key === it.link.key" class="error small" role="alert" data-test="ready-link-refused">{{ refused.text }}</p>
        </LinkChoiceRow>
      </li>
    </ul>
  </section>
  <SetupEntryDialog v-if="setting && teamId" :key="setting.key" :api="api" :link="setting" linked-text="linked to this team." :next="nextSetUp"
    :link-it="(target, service, withRules) => setUpDone(setting!, target, service, withRules)" :offer-rules="(target) => offerRules(setting!, target)" @next="setting = $event" @close="setUpClosed" />
</template>

<style scoped>
.ready { border: 1px solid var(--line); border-left: 3px solid var(--warn); border-radius: 8px; padding: 6px 12px; margin: 8px 0; background: var(--surface); }
.notes { display: flex; align-items: flex-start; gap: 6px; overflow-wrap: anywhere; }
.said { flex: 1; min-width: 0; align-self: center; }
.notes .close { flex: none; }
.title { display: flex; align-items: baseline; gap: 6px; margin: 2px 0; font-size: 13px; }
.close { margin-left: auto; border: 0; background: none; color: var(--muted); padding: 2px 6px; cursor: pointer; }
.close:hover { color: inherit; }
.reopen { border: 0; background: none; padding: 2px 0; margin: 4px 0; cursor: pointer; text-decoration: underline; }
ul { margin: 4px 0; padding-left: 18px; font-size: 12.5px; }
li { margin: 4px 0; overflow-wrap: anywhere; }
.small { font-size: 12px; margin: 1px 0; }
.muted { color: var(--muted); }
.warn { color: var(--warn); }
.link { margin: 4px 0; padding: 6px 8px; border: 1px solid var(--line); border-radius: 8px; }
</style>
