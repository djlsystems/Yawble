<script setup lang="ts">
import { linkParts } from '../links';
import { cliGuides, cliVariantLabel, installable, installSteps, signInModeLabel, wrongBuildLabel } from '../agentClis';
import { computed, ref } from 'vue';
import BusyLabel from './BusyLabel.vue';
import InfoTip from './InfoTip.vue';
import { agentsTips } from '../settingsTips';
import type { AgentTestSession, AgentVersionStatus, DetectedCli, YawbleAgentCredentials } from '../../../shared/coreTypes';
import { vChange } from '../remoteAccess';

// One agent on Settings > Agents: a built-in CLI (as detected on this computer) or one of the person's own agents
// (shown right after the built-in it is based on). Everything the agent has is here; every action opens a dialog.
const props = withDefaults(defineProps<{
  title: string;
  cliId: string;
  custom: boolean;
  baseTitle?: string;
  detected: DetectedCli | null;
  version?: AgentVersionStatus | null;
  defaultModel?: string | null;
  /** A cloud viewer (what it may do comes in the three props below). */
  remote?: boolean;
  /** Terminal / Test may be used here (a cloud viewer: under "Agent terminals and Debug runs"). Default: yes. */
  mayTerminal?: boolean;
  /** Install / Update may be used here (a cloud viewer: under "Installs and updates"). Default: yes. */
  mayInstall?: boolean;
  /** The agent's model and the person's own agents may be changed here (a cloud viewer: under "Host terminals and programs"). Default: yes. */
  mayChange?: boolean;
  /** The default model / version status are still loading: their line is kept (a faint "…"), so nothing jumps. */
  loading?: boolean;
  /** This agent's Terminal / Test session, while it runs (agents.testSessions): a pulsing chip with Open and Stop. */
  running?: AgentTestSession | null;
  /** Terminal / Test was clicked and the session is starting (detection, sandbox): that button shows a spinner. */
  starting?: 'terminal' | 'test' | null;
  /** Update was clicked and the core is opening the CLI's update terminal: that button shows a spinner. */
  updating?: boolean;
  /** agents.commandLine's signInMode for this agent ("held" or "copied"); none (an older core, or not loaded): no line. */
  signInMode?: string | null;
  /** The computer's operating system (win32, linux, darwin) for a CLI's own install steps; none (a cloud viewer): all of them. */
  platform?: string | null;
  /** Yawble Agent: where its model calls go (credentials.status yawbleAgent); null while loading or from an older core. */
  modelKey?: YawbleAgentCredentials | null;
  /** credentials.status is still being read: the endpoint line shows a faint "…". */
  modelKeyLoading?: boolean;
  /** The endpoint and key may be set or removed here (a cloud viewer: under "Credentials, connections and sign-ins"). Default: yes. */
  mayCredentials?: boolean;
  /** Remove was clicked and the core is removing the endpoint and key. */
  removingKey?: boolean;
  /** Yawble Agent's Yawble Cloud action the core is doing: its button spins and the source's buttons wait. */
  cloudBusy?: 'mode' | 'signIn' | 'cancel' | 'signOut' | null;
}>(), { mayTerminal: true, mayInstall: true, mayChange: true, mayCredentials: true });
const emit = defineEmits<{
  terminal: []; test: []; commandLine: []; model: []; update: []; install: []; duplicate: []; edit: []; remove: []; open: []; stop: []; setKey: []; removeKey: [];
  /** Yawble Agent: the person chose where its model calls go. */
  source: [mode: 'ownKey' | 'yawbleCloud'];
  cloudSignIn: []; cloudCancel: []; cloudSignOut: [];
  /** Settings → Cloud Link, to link this computer. */
  openLink: [];
}>();

const kinds: Record<string, string> = { native: 'official installer', npm: 'npm', homebrew: 'Homebrew', winget: 'WinGet', other: 'other' };
const found = computed(() => !!props.detected?.found);
// Installed, but the other build of its command (Grok 1.0.x for the unified agent): no Terminal or Test, its runs stop.
const wrongBuild = computed(() => found.value && !!props.detected?.wrongAgent);
const runnable = computed(() => found.value && !wrongBuild.value);
const terminalOk = computed(() => props.mayTerminal);
const installOk = computed(() => props.mayInstall);
const changeOk = computed(() => props.mayChange);
const signInMode = computed(() => signInModeLabel(props.signInMode, props.cliId));
const variant = computed(() => cliVariantLabel(props.detected?.variant));
// A CLI the app neither installs nor updates (Yawble Agent): its own install command per system, how to update, and the
// model endpoint and key its runs use.
const guide = computed(() => cliGuides[props.cliId] ?? null);
const steps = computed(() => installSteps(props.cliId, props.platform));
const keyStatus = computed(() => props.modelKey ?? null);
const keyOk = computed(() => props.mayCredentials);
// The Yawble Cloud source, from a core that tells of it: one line in plain words for each state of its sign-in.
const cloud = computed(() => keyStatus.value?.cloud ?? null);
const cloudSite = computed(() => cloud.value?.siteHost || 'Yawble Cloud');
const cloudWait = computed(() => !keyOk.value || !!props.cloudBusy);
// Only an https address is opened, the way the app opens any external link: the desktop's window-open handler, or a
// browser's new tab; noopener so the site cannot reach this window.
const approveUrl = computed(() => { const url = cloud.value?.verificationUrl ?? ''; return /^https:\/\//i.test(url) ? url : null; });
function openApprove() { if (approveUrl.value) window.open(approveUrl.value, '_blank', 'noopener,noreferrer'); }

/** A source radio: says the choice, and both radios show the source in effect until the core's answer moves them. */
const ownRadio = ref<HTMLInputElement | null>(null);
const cloudRadio = ref<HTMLInputElement | null>(null);
function chooseSource(mode: 'ownKey' | 'yawbleCloud') {
  const now = keyStatus.value?.mode;
  if (ownRadio.value) ownRadio.value.checked = now === 'ownKey';
  if (cloudRadio.value) cloudRadio.value.checked = now === 'yawbleCloud';
  if (now !== mode) emit('source', mode);
}
</script>

<template>
  <article class="tile" :class="{ custom }">
    <header class="bar">
      <h3>{{ title }}</h3>
      <span v-if="custom" class="chip mine" data-test="tile-chip">My agent · based on {{ baseTitle }}</span>
      <span v-else class="chip" :class="runnable ? 'ok' : 'missing'" data-test="cli-found" :data-wrong-build="wrongBuild || undefined">{{ wrongBuild ? wrongBuildLabel(cliId) : found ? 'Found' : 'Not found' }}</span>
      <span v-if="version?.changed" class="warn small" data-test="version-changed">
        Version changed since the last run: {{ version.lastRun }} → {{ version.detected }}
      </span>
      <span v-if="running" class="running" data-test="tile-running">
        <span class="chip live" data-test="tile-running-chip"><span class="dot"></span>Running · {{ running.kind === 'test' ? 'Test' : 'Terminal' }}</span>
        <button class="small-btn" data-test="tile-running-open" title="Show this session in the terminal pane" :disabled="!terminalOk" @click="emit('open')">Open</button>
        <button class="small-btn" data-test="tile-running-stop" title="End this session" :disabled="!terminalOk" @click="emit('stop')">Stop</button>
      </span>
      <span class="grow"></span>
      <!-- Terminal: the agent's own TUI, no prompt; Test: the same with the diagnostic prompt (version, cwd, HOME, read/write checks). -->
      <template v-if="runnable">
        <button class="small-btn" :data-test="`terminal-${cliId}`" v-change :disabled="!!starting || !terminalOk" :aria-busy="starting === 'terminal'"
          title="Open this agent's interactive session in the terminal pane (no prompt)" @click="emit('terminal')">
          <BusyLabel :busy="starting === 'terminal'" text="Starting…">Terminal</BusyLabel></button>
        <button class="primary small-btn" :data-test="`test-${cliId}`" v-change :disabled="!!starting || !terminalOk" :aria-busy="starting === 'test'"
          title="Open it with a diagnostic prompt: version, cwd, HOME and read/write checks" @click="emit('test')">
          <BusyLabel :busy="starting === 'test'" text="Starting…">Test ▶</BusyLabel></button>
      </template>
      <button class="small-btn" data-test="tile-cmd" @click="emit('commandLine')">Command line</button>
      <button class="small-btn" data-test="tile-model" v-change :disabled="!changeOk" @click="emit('model')">Model</button>
      <button v-if="!custom && found && !guide" class="small-btn" data-test="tile-update" v-change :disabled="updating || !installOk" :aria-busy="updating" @click="emit('update')"><BusyLabel :busy="!!updating" text="Opening…">Update</BusyLabel></button>
      <button v-if="!custom && !found && !loading && installable.includes(cliId)" class="primary small-btn" data-test="tile-install-btn" v-change :disabled="updating || !installOk" :aria-busy="updating"
        title="Opens a terminal that runs the maker's own install command" @click="emit('install')"><BusyLabel :busy="!!updating" text="Opening…">Install</BusyLabel></button>
      <button class="small-btn" data-test="tile-duplicate" v-change :disabled="!changeOk" @click="emit('duplicate')">Duplicate</button>
      <button v-if="custom" class="small-btn" data-test="tile-edit" v-change :disabled="!changeOk" @click="emit('edit')">Edit</button>
      <button v-if="custom" class="small-btn danger" data-test="tile-delete" v-change :disabled="!changeOk" @click="emit('remove')">Delete</button>
    </header>
    <div class="body small">
      <div v-if="found && detected" class="muted" data-test="tile-install">
        <span class="mono" data-test="cli-path" :title="detected.launcherPath ?? ''">{{ detected.executablePath }}</span>
        · version <strong data-test="cli-version">{{ detected.version ?? 'unknown' }}</strong>
        · installed with <span data-test="cli-kind">{{ kinds[detected.installKind] ?? detected.installKind }}</span>
        <template v-if="variant"> · installed: <span data-test="cli-variant" :data-variant="detected.variant">{{ variant }}</span></template>
        <template v-if="detected.launcherPath && detected.launcherPath !== detected.executablePath"> · started as <span class="mono">{{ detected.launcherPath }}</span></template>
      </div>
      <!-- The core's sign-in check, in its own words: signed in (and how agents use it), or how to sign in. -->
      <div v-if="found && !custom && detected?.signIn?.detail" :class="detected.signIn.status === 'signed-in' ? 'muted' : 'warn'"
        :data-status="detected.signIn.status" data-test="cli-signin">{{ detected.signIn.detail }}</div>
      <div v-else-if="detected && !found && guide && !custom" data-test="cli-install-help">
        Not installed. Install it yourself with its own install command:
        <ul class="steps" data-test="cli-install-steps">
          <li v-for="s in steps" :key="s.os" :data-os="s.os" data-test="cli-install-step"><b>{{ s.os }}:</b> <code class="mono">{{ s.command }}</code> <span class="muted">{{ s.note }}</span></li>
        </ul>
      </div>
      <div v-else-if="detected && !found" data-test="cli-install-help">{{ custom ? `${baseTitle} is not installed: ` : '' }}<template v-for="(part, i) in linkParts(detected.installHelp)" :key="i"><a v-if="part.href" :href="part.href" target="_blank" rel="noopener">{{ part.text }}</a><template v-else>{{ part.text }}</template></template></div>
      <!-- Where Yawble Agent's model calls go (credentials.status): the endpoint's host only, never the key; or Yawble
           Cloud, with its sign-in in one line (its state, code and site only). -->
      <div v-if="guide && !custom" class="model-source" data-test="yawble-model" :role="cloud ? 'radiogroup' : undefined" :aria-label="cloud ? 'Where Yawble Agent\'s model calls go' : undefined">
      <div class="key-row">
        <label v-if="cloud" class="choice"><input ref="ownRadio" type="radio" name="yawble-agent-source" data-test="yawble-source-own" :checked="keyStatus?.mode === 'ownKey'"
          :disabled="cloudWait" @change="chooseSource('ownKey')" />Your own endpoint</label>
        <span v-if="!keyStatus && modelKeyLoading" class="muted faint" data-test="yawble-model-status" data-state="loading">Model endpoint: …</span>
        <span v-else-if="!keyStatus" class="muted" data-test="yawble-model-status" data-state="unknown">Model endpoint</span>
        <span v-else-if="keyStatus.configured" class="muted" data-test="yawble-model-status" data-state="configured">
          Model endpoint: <span class="mono" data-test="yawble-model-host">{{ keyStatus.endpointHost }}</span> · key saved
        </span>
        <span v-else class="warn" data-test="yawble-model-status" data-state="not-configured">Model endpoint: not configured</span>
        <InfoTip :text="agentsTips.yawbleAgentModel" label="Model endpoint" test="tip-agents-yawble-model" />
        <button class="small-btn" data-test="yawble-model-set" v-change :disabled="!keyOk || removingKey" @click="emit('setKey')">{{ keyStatus?.configured ? 'Change endpoint and key' : 'Set endpoint and key' }}</button>
        <button v-if="keyStatus?.configured || keyStatus?.key.connected" class="small-btn danger" data-test="yawble-model-remove" v-change :disabled="!keyOk || removingKey" :aria-busy="removingKey"
          @click="emit('removeKey')"><BusyLabel :busy="!!removingKey" text="Removing…">Remove</BusyLabel></button>
      </div>
      <div v-if="cloud" class="key-row" data-test="yawble-cloud" :data-state="cloud.state">
        <label class="choice"><input ref="cloudRadio" type="radio" name="yawble-agent-source" data-test="yawble-source-cloud" :checked="keyStatus?.mode === 'yawbleCloud'"
          :disabled="cloudWait" :aria-busy="cloudBusy === 'mode'" @change="chooseSource('yawbleCloud')" />Yawble Cloud</label>
        <template v-if="cloud.state === 'notLinked'">
          <span class="warn" data-test="yawble-cloud-status">This computer is not linked to Yawble Cloud</span>
          <button v-if="!remote" class="small-btn" data-test="yawble-cloud-link" @click="emit('openLink')">Open Settings → Cloud Link</button>
        </template>
        <template v-else-if="cloud.state === 'notSignedIn'">
          <span class="muted" data-test="yawble-cloud-status">Not signed in</span>
          <button class="small-btn" data-test="yawble-cloud-signin" v-change :disabled="cloudWait" :aria-busy="cloudBusy === 'signIn'"
            @click="emit('cloudSignIn')"><BusyLabel :busy="cloudBusy === 'signIn'" text="Starting…">Sign in</BusyLabel></button>
        </template>
        <template v-else-if="cloud.state === 'signingIn'">
          <span data-test="yawble-cloud-status">Code <strong class="mono" data-test="yawble-cloud-code">{{ cloud.userCode }}</strong> · Approve it on {{ cloudSite }}</span>
          <button v-if="approveUrl" class="small-btn primary" data-test="yawble-cloud-open" :title="`Opens ${cloudSite} in your browser`" @click="openApprove">Open</button>
          <button class="small-btn" data-test="yawble-cloud-cancel" v-change :disabled="cloudWait" :aria-busy="cloudBusy === 'cancel'"
            @click="emit('cloudCancel')"><BusyLabel :busy="cloudBusy === 'cancel'" text="Cancelling…">Cancel</BusyLabel></button>
        </template>
        <template v-else-if="cloud.state === 'signedIn'">
          <span class="muted" data-test="yawble-cloud-status">Signed in on {{ cloudSite }}: model calls are billed to your organization</span>
        </template>
        <!-- Refused: the core's own sentence (credit, plan or limit), as it is. -->
        <span v-else-if="cloud.state === 'refused'" class="error" data-test="yawble-cloud-status">{{ cloud.message || 'Yawble Cloud refused the sign-in.' }}</span>
        <span v-else-if="cloud.message" class="muted" data-test="yawble-cloud-status">{{ cloud.message }}</span>
        <button v-if="cloud.state === 'signedIn' || cloud.state === 'refused'" class="small-btn" data-test="yawble-cloud-signout" v-change :disabled="cloudWait"
          :aria-busy="cloudBusy === 'signOut'" @click="emit('cloudSignOut')"><BusyLabel :busy="cloudBusy === 'signOut'" text="Signing out…">Sign out</BusyLabel></button>
      </div>
      </div>
      <div v-if="guide && !custom && found" class="muted" data-test="cli-guide-update">{{ guide.update }}</div>
      <div v-if="signInMode" class="muted" :data-mode="props.signInMode" data-test="tile-signin-mode">{{ signInMode }}</div>
      <div v-if="loading" class="muted faint" data-test="tile-default-model-loading" aria-label="Loading the default model">Default model: …</div>
      <div v-else class="muted" data-test="tile-default-model">Default model: {{ defaultModel || "the CLI's default" }}</div>
      <ul v-if="detected?.problems.length" class="problems" data-test="cli-problems">
        <li v-for="p in detected.problems" :key="p" class="warn">{{ p }}</li>
      </ul>
    </div>
  </article>
</template>

<style scoped>
.tile { border: 1px solid var(--line); border-radius: 6px; padding: 6px 10px; }
.tile.custom { margin-left: 18px; border-style: dashed; }
.bar { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
h3 { margin: 0; font-size: 14px; }
.chip { margin-left: 0; }
.chip.ok { background: var(--pill-green-bg); color: var(--pill-green-ink); }
.chip.missing { background: var(--pill-red-bg); color: var(--pill-red-ink); }
.chip.mine { background: var(--chip); color: var(--ink-soft); }
.running { display: inline-flex; align-items: center; gap: 4px; }
.chip.live { background: var(--pill-blue-bg); color: var(--pill-blue-ink); display: inline-flex; align-items: center; gap: 5px; }
.dot { width: 7px; height: 7px; border-radius: 50%; background: currentColor; animation: pulse 1.4s ease-in-out infinite; }
@keyframes pulse { 0%, 100% { opacity: 1; } 50% { opacity: .25; } }
@media (prefers-reduced-motion: reduce) { .dot { animation: none; } }
.small-btn { padding: 2px 8px; font-size: 12px; }
.body { margin-top: 3px; display: flex; flex-direction: column; gap: 1px; }
.problems { margin: 2px 0 0; padding-left: 18px; }
.steps { margin: 2px 0 0; padding-left: 18px; }
.key-row { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
.model-source { display: flex; flex-direction: column; gap: 2px; }
.choice { display: inline-flex; align-items: center; gap: 4px; font-weight: 600; }
.small { font-size: 12px; }
.faint { opacity: 0.6; }
.mono { font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; word-break: break-all; }
/* A phone: the buttons wrap onto their own rows at 44 px; a custom agent is not indented. */
@media (max-width: 759.98px) {
  .tile.custom { margin-left: 0; }
  .grow { flex-basis: 100%; height: 0; }
  .small-btn { min-height: 44px; padding: 0 12px; font-size: 13px; }
  .choice { min-height: 44px; padding-right: 8px; }
}
</style>
