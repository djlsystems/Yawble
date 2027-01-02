<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue';
import BusyLabel from './BusyLabel.vue';
import ChooseCliFile from './ChooseCliFile.vue';
import { errorCode, errorText } from '../api';
import { READ_ONLY_TITLE, readOnly } from '../remoteAccess';
import type { SetupDone, SetupMade, SetupStepProps } from '../setupEntry';
import type { CliDetectResult, SetupLookResult } from '../../../shared/coreTypes';

/**
 * The guided setup's step for a command-line tool: which file the name would start (looked up, nothing is started), the
 * person's approval of exactly that file, then its sign-in state. Before "Approve and run" only integrations.setupLook is
 * called. A file picked with "Choose file…" is shown, and started by that button like a found one. (See setupEntry.ts.)
 */
const props = defineProps<SetupStepProps>();
const emit = defineEmits<{ busy: [on: boolean]; made: [made: SetupMade]; done: [done: SetupDone]; close: [] }>();
const name = props.service.command!;

const look = ref<SetupLookResult | null>(null);
const looking = ref(false);
const chosen = ref('');
const choosing = ref(false);
const running = ref(false);
const opening = ref(false);
watch([running, opening, choosing], (all) => emit('busy', all.some(Boolean)));
const failure = ref('');
/** The core refused the approval: what would run is another file now. */
const changed = ref(false);
/** What the approved file answered, and the command that signs it in. */
const result = ref<CliDetectResult | null>(null);
const login = ref<string | null>(null);
const note = ref('');
/** A terminal was opened for this program: "Check again" is what is next. */
const opened = ref(false);

const file = computed(() => chosen.value || (look.value?.path ?? ''));
const signedIn = computed(() => !!result.value?.status.startsWith('signed in'));
const busy = computed(() => looking.value || running.value || opening.value || choosing.value);

async function lookUp() {
  if (looking.value || readOnly.value) return;
  looking.value = true;
  failure.value = '';
  try { look.value = await props.api.call('integrations.setupLook', { kind: 'cli', command: name }); }
  catch (e) { look.value = null; failure.value = errorText(e); }
  finally { looking.value = false; }
}
onMounted(lookUp);

/** Another file: the approval and what it answered go with the old one. */
function picked(path: string) {
  chosen.value = path;
  result.value = null;
  changed.value = false;
  failure.value = '';
  opened.value = false;
}

const done = (tested: SetupDone['tested'], id: number) => {
  const answered = result.value!.name;
  emit('done', { type: 'cli', id, tested, saved: { command: answered.toLowerCase() === name.toLowerCase() ? name : answered } });
};
let id: number | null = null;

/** Starts the approved file: the one chosen (choosePath takes exactly that one), or the one found, and no other. */
async function start(approved: string, choose: boolean) {
  if (running.value) return;
  running.value = true;
  failure.value = '';
  changed.value = false;
  note.value = '';
  try {
    result.value = choose
      ? await props.api.call('integrations.choosePath', { name, path: approved })
      : await props.api.call('integrations.detect', { name, expectPath: approved });
    const row = (await props.api.call('integrations.list', {})).integrations.find((i) => i.name.toLowerCase() === name.toLowerCase());
    if (row?.id == null) throw new Error('It ran, but it is not in the list of integrations here.');
    id = row.id;
    login.value = row.login;
    emit('made', { id });
    if (signedIn.value) done('works', id);
  } catch (e) {
    result.value = null;
    if (errorCode(e) === 'program_changed') {
      changed.value = true;
      await lookUp();
    } else failure.value = errorText(e);
  } finally { running.value = false; }
}
const approve = () => { opened.value = false; return start(file.value, !!chosen.value); };
/** After a sign-in in the terminal: the same file again, which is the stored one now. */
const checkAgain = () => start(result.value!.path, false);

async function openLogin() {
  if (opening.value) return;
  opening.value = true;
  failure.value = '';
  try {
    const r = await props.api.call('integrations.openLogin', { name });
    opened.value = true;
    note.value = `A terminal opened. Sign in there${r.command ? ` (${r.command})` : ''}, then press Check again.`;
  } catch (e) { failure.value = errorText(e); }
  finally { opening.value = false; }
}
async function copy(text: string) { try { await navigator.clipboard.writeText(text); } catch { /* the text is on screen */ } }
</script>

<template>
  <div class="cli-step" data-test="setup-cli-step">
    <p v-if="readOnly" class="small muted" data-test="setup-cli-read-only">{{ READ_ONLY_TITLE }}</p>
    <p v-if="looking" class="small" data-test="setup-cli-looking">Looking for the program…</p>
    <dl v-if="file" class="small what" data-test="setup-program">
      <dt>File</dt><dd class="mono" data-test="setup-file"><bdi>{{ file }}</bdi></dd>
      <template v-if="look"><dt>Starts in</dt><dd class="mono" data-test="setup-folder"><bdi>{{ look.folder }}</bdi></dd></template>
    </dl>
    <div v-if="look && !file" class="small" data-test="setup-not-found">
      <p class="warn"><bdi>{{ name }}</bdi> was not found on this computer. If it is installed, give its name above without an ending such as .exe<template v-if="!api.remote">, or choose its file</template>.</p>
      <template v-if="look.install">
        <p>Install it yourself, then press Look again. Instructions: <span class="mono" data-test="setup-install-page">{{ look.install.page }}</span></p>
        <div v-if="look.install.command" class="row">
          <code class="mono grow" data-test="setup-install-command">{{ look.install.command }}</code>
          <button type="button" data-test="setup-install-copy" @click="copy(look.install.command)">Copy</button>
        </div>
      </template>
    </div>
    <ChooseCliFile v-if="look && !result" :api="api" :name="name" :disabled="busy" hint :pick="picked" :hold="(on: boolean) => (choosing = on)" />
    <p v-if="changed" class="small warn" role="alert" data-test="setup-program-changed">What would run changed since you approved it, so it was not run. Check the file above and approve it again.</p>
    <p v-if="failure" class="error small" role="alert" data-test="setup-cli-failed">{{ failure }}</p>
    <template v-if="result">
      <p class="small" data-test="setup-cli-state"><bdi>{{ result.version }}</bdi> · <bdi>{{ result.status }}</bdi></p>
      <template v-if="!signedIn">
        <p v-if="api.remote" class="small" data-test="setup-login-at-computer">Sign in on the computer<template v-if="login">: <code class="mono">{{ login }}</code></template>, then press Check again.</p>
        <p v-if="note" class="small" data-test="setup-login-note">{{ note }}</p>
      </template>
    </template>
    <div v-if="!readOnly" class="row buttons">
      <span class="grow" />
      <button type="button" data-test="setup-cancel" :disabled="running || opening || choosing" @click="emit('close')">Cancel</button>
      <template v-if="!result">
        <button v-if="look && !file" type="button" data-test="setup-look-again" :disabled="busy" @click="lookUp">Look again</button>
        <button v-if="!look && !looking" type="button" data-test="setup-look-again" @click="lookUp">Look again</button>
        <button type="button" class="primary" data-test="setup-approve" :disabled="!file || busy" @click="approve"><BusyLabel :busy="running" text="Running…">Approve and run</BusyLabel></button>
      </template>
      <template v-else-if="!signedIn">
        <button type="button" data-test="setup-link-anyway" :disabled="busy" @click="done('unproven', id!)">Link it as it is</button>
        <button type="button" :class="{ primary: opened }" data-test="setup-check-again" :disabled="busy" @click="checkAgain"><BusyLabel :busy="running" text="Checking…">Check again</BusyLabel></button>
        <button v-if="!api.remote" type="button" :class="{ primary: !opened }" data-test="setup-open-login" :disabled="busy" @click="openLogin">Sign in in a terminal</button>
      </template>
    </div>
  </div>
</template>

<style scoped>
.cli-step { display: flex; flex-direction: column; gap: 6px; min-width: 0; overflow-wrap: anywhere; }
.cli-step p { margin: 0; }
.what { display: grid; grid-template-columns: auto minmax(0, 1fr); gap: 2px 10px; margin: 0; }
.what dt { color: var(--muted); }
.what dd { margin: 0; white-space: pre-wrap; }
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
/* a second row of buttons stands on the right, like the first */
.buttons { justify-content: flex-end; }
.grow { flex: 1; min-width: 0; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.small { font-size: 12px; }
.muted { color: var(--muted); }
.warn { color: var(--warn); }
.error { color: var(--bad); }
</style>
