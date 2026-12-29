<script setup lang="ts">
import { computed, ref } from 'vue';
import BusyLabel from './BusyLabel.vue';
import ChooseCliFile from './ChooseCliFile.vue';
import { coverIntro, useAlwaysAllow } from '../alwaysAllow';
import { errorCode, errorText, resolveApi } from '../api';
import { allowLine, allowNow, readAgain, readyBusy } from '../readyAllow';
import { readOnly } from '../remoteAccess';
import type { ReadyItem, TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';

/**
 * What a Ready item about an MCP server, a CLI or a program that is off shows: the program's name on its own line, the whole
 * command line (or address), the folder of a program, "not found on this computer" when the lookup found nothing, then Allow.
 * An MCP server or CLI is allowed for this team only (never for all teams). A program takes the two steps of Always allow, as the
 * Programs page does: what it covers first, then on. Just before an Allow the checklist is read again; if the item is gone or
 * its command or address changed, nothing is allowed and the new one is shown. A viewer who may only read sees the text.
 * A CLI that was not found can have its file chosen here; the list is then read again, and the person still presses Allow.
 */
const props = defineProps<{ item: ReadyItem; teamId?: TeamUid; api?: YawbleApi }>();
const emit = defineEmits<{ allowed: [] }>();

const api = () => resolveApi(props.api);
const always = useAlwaysAllow(resolveApi(props.api), () => props.teamId ?? null);
const refused = ref<string | null>(null);
const working = ref<'allow' | 'cover' | 'on' | null>(null);

/** An Allow was refused because the CLI is not found: it was there when the list was read, and is gone since. */
const lost = ref(false);

const isCli = computed(() => props.item.what === 'integration' && props.item.sort === 'cli');
const isProgram = computed(() => props.item.what === 'program');
const name = computed(() => (isProgram.value ? props.item.program : props.item.sort === 'mcp' && props.item.transport === 'http' ? props.item.url : props.item.command) ?? props.item.name);
const line = computed(() => allowLine(props.item));
const covering = computed(() => (always.covering.value?.name === props.item.name ? always.covering.value : null));

/** The checks and the call of one change; false when nothing was allowed. */
async function run(kind: 'allow' | 'cover' | 'on', work: () => Promise<void>, again: boolean) {
  if (readyBusy.value || !props.teamId) return;
  readyBusy.value = true; working.value = kind; refused.value = null;
  try {
    if (again) {
      const r = await readAgain(api(), props.teamId, props.item);
      if (!r.same) {
        always.cancel();
        if (r.unchecked) {
          // The list is not read again here: the item would lose its Allow box, and the sentence with it.
          refused.value = 'This item could not be checked now, so nothing was allowed. Try again later.';
          return;
        }
        refused.value = r.gone
          ? 'This item is no longer on the list, so nothing was allowed.'
          : `It changed since you looked, so nothing was allowed. It now reads: ${allowNow(r.now!)}`;
        emit('allowed');
        return;
      }
    }
    await work();
  } catch (e) {
    refused.value = errorText(e);
    if (errorCode(e) === 'cli_not_found') lost.value = true;
  } finally { readyBusy.value = false; working.value = null; }
}

const hold = (on: boolean) => { readyBusy.value = on; };
/** The CLI's file is stored: the list is read again, and the item then says where it was found. */
function fileChosen() {
  refused.value = null;
  lost.value = false;
  emit('allowed');
}

const allow = () => run('allow', async () => {
  const method = props.item.sort === 'mcp' ? 'integrations.mcpEnable' : 'integrations.enable';
  await api().call(method, { name: props.item.name, teamId: props.teamId!, on: true });
  emit('allowed');
}, true);
const showCover = () => run('cover', () => always.show(props.item.name), false);
const turnOn = () => run('on', async () => {
  if (await always.confirm(props.item.name)) emit('allowed');
}, true);
</script>

<template>
  <div class="allow" data-test="ready-allow-box">
    <p class="small prog" data-test="ready-allow-name"><bdi>{{ name }}</bdi></p>
    <p v-if="line && line !== name" class="small line" data-test="ready-allow-line"><code><bdi>{{ line }}</bdi></code></p>
    <p v-if="isProgram && item.workdir" class="small" data-test="ready-allow-workdir">Folder: <bdi>{{ item.workdir }}</bdi></p>
    <p v-if="!isProgram && item.sort === 'cli' && item.path" class="small" data-test="ready-allow-path">Found at <bdi>{{ item.path }}</bdi></p>
    <p v-if="!isProgram && item.found === false" class="small warn" data-test="ready-allow-notfound">not found on this computer</p>
    <ChooseCliFile v-if="isCli && (item.found === false || lost)" :api="api()" :name="item.name" :disabled="readyBusy" :hint="item.found === false" :hold="hold" :chosen="fileChosen" />
    <template v-if="!readOnly">
      <div v-if="!isProgram" class="row">
        <button type="button" class="primary" data-test="ready-allow" :disabled="readyBusy" :aria-busy="working === 'allow'" @click="allow"><BusyLabel :busy="working === 'allow'" text="Allowing…">Allow</BusyLabel></button>
        <span class="small muted">for this team only</span>
      </div>
      <template v-else>
        <div v-if="!covering" class="row">
          <button type="button" class="primary" data-test="ready-allow" :disabled="readyBusy" :aria-busy="working === 'cover'" @click="showCover"><BusyLabel :busy="working === 'cover'" text="Reading…">Allow always</BusyLabel></button>
        </div>
        <div v-else class="cover" data-test="ready-allow-cover">
          <p class="small" data-test="ready-allow-cover-intro">{{ coverIntro(covering.answer) }}</p>
          <ul class="small"><li v-for="(l, i) in covering.answer.covers?.lines ?? []" :key="i" data-test="ready-allow-cover-line">{{ l }}</li></ul>
          <div class="row">
            <button type="button" class="primary" data-test="ready-allow-on" :disabled="readyBusy" :aria-busy="working === 'on'" @click="turnOn"><BusyLabel :busy="working === 'on'" text="Turning on…">Turn on Always allow</BusyLabel></button>
            <button type="button" data-test="ready-allow-cancel" :disabled="readyBusy" @click="always.cancel()">Cancel</button>
          </div>
        </div>
      </template>
    </template>
    <p v-if="refused" class="error small" role="alert" data-test="ready-allow-refused">{{ refused }}</p>
  </div>
</template>

<style scoped>
.allow { margin: 4px 0; min-width: 0; }
.allow p { margin: 1px 0; overflow-wrap: anywhere; word-break: break-word; }
.line code { white-space: pre-wrap; overflow-wrap: anywhere; word-break: break-word; }
.prog { font-weight: 600; }
.row { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin: 4px 0; }
.row button { min-height: 44px; min-width: 44px; }
.cover { margin: 4px 0; padding: 6px 10px; background: var(--surface-2); border-radius: 6px; overflow-wrap: anywhere; }
.cover ul { margin: 4px 0 6px; padding-left: 18px; }
.warn { color: var(--warn); }
.muted { color: var(--muted); }
.error { color: var(--bad); }
.small { font-size: 12px; }
</style>
