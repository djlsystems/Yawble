<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue';
import McpAddDialog from './McpAddDialog.vue';
import { errorText } from '../api';
import { readOnly } from '../remoteAccess';
import { argLines, isRemoteServer, type McpSetup, type SetupDone, type SetupMade, type SetupStepProps } from '../setupEntry';
import type { Connection, McpSaveParams, SetupLookResult } from '../../../shared/coreTypes';

/**
 * The guided setup's step for an MCP server: McpAddDialog's own form, embedded. A local server's program is looked up first
 * (nothing is started), shown as the exact file, arguments and folder, and "Approve and run" saves it and checks exactly
 * that. A remote server's address was confirmed before this step; its sign-in is the file's. (See setupEntry.ts.)
 */
const props = defineProps<SetupStepProps>();
const emit = defineEmits<{ busy: [on: boolean]; made: [made: SetupMade]; done: [done: SetupDone]; close: [] }>();
const remoteServer = isRemoteServer(props.link);
const command = props.service.command ?? '';
const args = argLines(props.service.args ?? '');

const look = ref<SetupLookResult | null>(null);
const looking = ref(false);
const lookFailed = ref('');
const changed = ref(false);
const formBusy = ref(false);
const reading = ref(false);
watch([formBusy, reading], (all) => emit('busy', all.some(Boolean)));
const failure = ref('');

async function lookUp() {
  if (remoteServer || looking.value || readOnly.value) return;
  looking.value = true;
  lookFailed.value = '';
  try { look.value = await props.api.call('integrations.setupLook', { kind: 'mcp', command }); }
  catch (e) { look.value = null; lookFailed.value = errorText(e); }
  finally { looking.value = false; }
}
onMounted(lookUp);
async function programChanged() { changed.value = true; await lookUp(); }

const about = props.link.setup!;
const setup = computed<McpSetup>(() => ({
  name: props.link.name,
  savedName: props.made?.name ?? null,
  remote: remoteServer,
  command, args,
  url: props.service.address ?? '',
  signIn: about.authType === 'oauth' ? 'oauth' : about.authType === 'bearer' || about.authType === 'header' ? 'token' : 'none',
  header: about.authType === 'header' ? about.authName ?? '' : '',
  headerMissing: about.authType === 'header' && !about.authName,
  env: remoteServer ? [] : props.link.fields.map((f) => ({ name: f.key, secret: f.secret })),
  uses: about.uses,
  connection: props.made?.connection ?? null,
  expectPath: looking.value ? null : look.value?.path ?? null,
}));

/** What was saved or made is kept by the frame: a retry edits it. */
let kept: SetupMade = { ...props.made };
function keep(more: SetupMade) { kept = { ...kept, ...more }; emit('made', kept); }

/** The server answered: it is read back, for its id and what is saved. */
async function finish(sent: McpSaveParams) {
  changed.value = false;
  failure.value = '';
  reading.value = true;
  try {
    const row = (await props.api.call('integrations.mcpList', {})).find((s) => s.name.toLowerCase() === sent.name.toLowerCase());
    if (row?.id == null) throw new Error('It answered, but it is not in the list of servers here.');
    keep({ id: row.id, name: row.name });
    const saved: Record<string, string> = remoteServer ? { address: row.url ?? '' } : { command: sent.command ?? '', args: (sent.args ?? []).join('\n') };
    emit('done', { type: 'mcp', id: row.id, tested: 'works', saved });
  } catch (e) {
    failure.value = errorText(e);
  } finally { reading.value = false; }
}
</script>

<template>
  <div class="mcp-step" data-test="setup-mcp-step">
    <McpAddDialog :api="api" :setup="setup" @saved="(name: string) => keep({ name })" @connection="(c: Connection) => keep({ connection: c })"
      @busy="formBusy = $event" @changed="programChanged" @done="finish" @close="emit('close')">
      <template #approval>
        <p v-if="looking" class="small" data-test="setup-mcp-looking">Looking for the program…</p>
        <template v-if="!remoteServer && look">
          <dl class="small what" data-test="setup-program">
            <dt>File</dt><dd class="mono" data-test="setup-file"><bdi v-if="look.path">{{ look.path }}</bdi><span v-else class="warn">not found</span></dd>
            <dt>Arguments</dt>
            <dd class="mono" data-test="setup-args"><template v-if="args.length"><div v-for="(a, i) in args" :key="i"><bdi>{{ a }}</bdi></div></template><template v-else>none</template></dd>
            <dt>Starts in</dt><dd class="mono" data-test="setup-folder"><bdi>{{ look.folder }}</bdi></dd>
          </dl>
          <p v-if="!look.path" class="small warn" data-test="setup-not-found">If the program is installed, give its name above without an ending such as .exe, or its full path.</p>
        </template>
        <button v-if="!remoteServer && !looking && !readOnly && !look?.path" type="button" class="again" data-test="setup-look-again" @click="lookUp">Look again</button>
        <p v-if="lookFailed" class="error small" role="alert" data-test="setup-mcp-look-failed">{{ lookFailed }}</p>
        <p v-if="changed" class="small warn" role="alert" data-test="setup-program-changed">What would run changed since you approved it, so it was not run. Check the file here and approve it again.</p>
        <p v-if="failure" class="error small" role="alert" data-test="setup-mcp-failed">{{ failure }}</p>
      </template>
    </McpAddDialog>
  </div>
</template>

<style scoped>
.mcp-step { min-width: 0; overflow-wrap: anywhere; }
p { margin: 0; }
.what { display: grid; grid-template-columns: auto minmax(0, 1fr); gap: 2px 10px; margin: 4px 0; }
.what dt { color: var(--muted); }
.what dd { margin: 0; white-space: pre-wrap; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.small { font-size: 12px; }
.warn { color: var(--warn); }
.error { color: var(--bad); }
</style>
