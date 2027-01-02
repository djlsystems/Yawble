<script setup lang="ts">
import { linkParts } from '../links';
import { appInstallHelp, cliVariantLabel, installable, installedByApp, needsSignInPermission, signInDetailText, signInModeLabel, signInOffer, wrongBuildLabel } from '../agentClis';
import { computed } from 'vue';
import BusyLabel from './BusyLabel.vue';
import CliSignInAction from './CliSignInAction.vue';
import CopilotAllowAccess from './CopilotAllowAccess.vue';
import InfoTip from './InfoTip.vue';
import { agentsTips } from '../settingsTips';
import type { AgentTestSession, AgentVersionStatus, DetectedCli, NotOfferedAgent, YawbleAgentCredentials } from '../../../shared/coreTypes';
import { vChange } from '../remoteAccess';
import AgentModelPicker from './AgentModelPicker.vue';
import type { ModelOption } from '../modelOptions';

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
  /** A cloud viewer (what it may do comes in the three props below, from its org role). */
  remote?: boolean;
  /** Terminal / Test may be used here (a cloud viewer: with full access, not a read-only Workgroup Visitor). Default: yes. */
  mayTerminal?: boolean;
  /** Install / Update may be used here (a cloud viewer: with full access, not a read-only Workgroup Visitor). Default: yes. */
  mayInstall?: boolean;
  /** The agent's model and the person's own agents may be changed here (a cloud viewer: with full access, not a read-only Workgroup Visitor). Default: yes. */
  mayChange?: boolean;
  /** The default model / version status are still loading: their line is kept (a faint "…"), so nothing jumps. */
  loading?: boolean;
  /** This agent's Terminal / Test session, while it runs (agents.testSessions): a pulsing chip with Open and Stop. */
  running?: AgentTestSession | null;
  /** Terminal / Test was clicked and the session is starting (detection, sandbox): that button shows a spinner. */
  starting?: 'terminal' | 'test' | null;
  /** Install or Update was clicked and the core is opening the CLI's terminal (Yawble Agent: installing or updating it): that button shows a spinner. */
  updating?: boolean;
  /** Sign in was clicked and the core is opening its terminal: that button shows a spinner. */
  signingIn?: boolean;
  /** Allow access was pressed and macOS is being asked (up to two minutes): its button is disabled and says so. */
  allowing?: boolean;
  /** The sentence for the last answer of Allow access (denied, no answer, not found, still asking); none: nothing to say. */
  allowAnswer?: string | null;
  /** agents.commandLine's signInMode for this agent ("held" or "copied"); none (an older core, or not loaded): no line. */
  signInMode?: string | null;
  /** The computer's operating system (win32, linux, darwin) for a CLI's own install steps; none (a cloud viewer): all of them. */
  platform?: string | null;
  /** Yawble Agent: its access over the Cloud Link (credentials.status yawbleAgent); null while loading or from an older core. */
  modelSource?: YawbleAgentCredentials | null;
  /** credentials.status is still being read: the Yawble Cloud line shows a faint "…". */
  modelSourceLoading?: boolean;
  /** The models Terminal / Test may run (agents.models' list for its CLI): a picker for the session's model. None: no picker. */
  sessionModels?: ModelOption[] | null;
  /** The model picked for the next Terminal / Test ("" = the agent's default). */
  sessionModel?: string;
  /** A custom agent based on a built-in that is not offered: its notice is in the slot, and no copy of it is made. */
  notOffered?: NotOfferedAgent | null;
}>(), { mayTerminal: true, mayInstall: true, mayChange: true, sessionModels: null, sessionModel: '' });
const emit = defineEmits<{
  terminal: []; test: []; commandLine: []; model: []; update: []; install: []; duplicate: []; edit: []; remove: []; open: []; stop: [];
  /** Sign in: a terminal on this computer with the CLI's own sign-in. */
  signIn: [];
  /** Allow access: macOS asks whether Yawble may read GitHub Copilot's sign-in (only from this press). */
  allowAccess: [];
  /** Settings → Cloud Link: to link this computer, or to turn its yawble-agent allowance back on. */
  openLink: [];
  /** The model picked for the next Terminal / Test ("" = the default). */
  'update:sessionModel': [string];
  /** That picker is focused or opened: its list may be asked for again. */
  sessionModelOpen: [];
}>();
const sessionDefault = computed(() => (props.defaultModel ? `Its default (${props.defaultModel})` : 'Its default'));

const kinds: Record<string, string> = { native: 'official installer', npm: 'npm', homebrew: 'Homebrew', winget: 'WinGet', other: 'other' };
const found = computed(() => !!props.detected?.found);
// Installed, but the other build of its command (Grok 2.x for Grok Build (xAI)): no Terminal or Test, its runs stop.
const wrongBuild = computed(() => found.value && !!props.detected?.wrongAgent);
const runnable = computed(() => found.value && !wrongBuild.value);
// The core's reason for a wrong build is among the problems; it is shown even when it is not. The notice's sentence is
// not repeated, also where the reason ends with it.
const problems = computed(() => {
  const list = props.detected?.problems ?? [];
  const why = wrongBuild.value ? props.detected?.wrongAgent : null;
  const all = why && !list.includes(why) ? [why, ...list] : list;
  const said = props.notOffered?.notice;
  return said ? all.map((p) => p.replace(said, '').trim()).filter(Boolean) : all;
});
// Not signed in, and the app can start the sign-in (Grok (unified)): Sign in, or in a remote view the command to run.
const offer = computed(() => (props.custom ? null : signInOffer(props.detected)));
const terminalOk = computed(() => props.mayTerminal);
const installOk = computed(() => props.mayInstall);
const changeOk = computed(() => props.mayChange);
const signInMode = computed(() => signInModeLabel(props.signInMode));
const variant = computed(() => cliVariantLabel(props.detected?.variant));
// A CLI the core installs and updates itself (Yawble Agent): no terminal, its own busy words, and its model calls go to
// Yawble Cloud only, so the tile shows its access over the Cloud Link.
const byApp = computed(() => installedByApp.includes(props.cliId));
const source = computed(() => props.modelSource ?? null);
// The access, from a core that tells of it: one line for each state, saying why. There is no sign-in of its own: the
// access comes with the Cloud Link, so the only button leads there (not linked, or turned off for this computer).
const cloud = computed(() => source.value?.cloud ?? null);
const message = computed(() => cloud.value?.message || source.value?.message || null);
const cloudSite = computed(() => cloud.value?.siteHost || 'Yawble Cloud');
const billedTo = computed(() => cloud.value?.orgName || 'your organization');

/** The line for a state, and its style (warn, error or muted); the fixed states keep their words whatever the core adds. */
const line = computed((): { text: string; tone: 'muted' | 'warn' | 'error' } | null => {
  const c = cloud.value;
  if (!c) return message.value ? { text: message.value, tone: 'warn' } : null;
  switch (c.state) {
    case 'notLinked': return { text: 'Connect this computer to Yawble Cloud to use yawble-agent', tone: 'warn' };
    case 'off': return { text: 'Turned off for this computer', tone: 'warn' };
    case 'orgOff': return { text: 'Turned off by your organization', tone: 'warn' };
    case 'ended': return { text: message.value || 'Its access from Yawble Cloud has ended.', tone: 'warn' };
    case 'waiting': return { text: message.value || `Waiting for its access from ${cloudSite.value}…`, tone: 'muted' };
    case 'ready': return { text: `Ready on ${cloudSite.value}: model calls are billed to ${billedTo.value}`, tone: 'muted' };
    case 'refused': return { text: message.value || 'Yawble Cloud refused its access.', tone: 'error' };
    default: return message.value ? { text: message.value, tone: 'muted' } : null;
  }
});
/** Not linked, or turned off here: the way to Settings → Cloud Link (the window only; a cloud viewer cannot open it). */
const linkButton = computed(() => !props.remote && (cloud.value?.state === 'notLinked' || cloud.value?.state === 'off'));
</script>

<template>
  <article class="tile" :class="{ custom }">
    <header class="bar">
      <h3>{{ title }}</h3>
      <span v-if="custom" class="chip mine" data-test="tile-chip">My agent · based on {{ baseTitle }}</span>
      <span v-if="!custom" class="chip" :class="runnable ? 'ok' : 'missing'" data-test="cli-found" :data-wrong-build="wrongBuild || undefined">{{ wrongBuild ? wrongBuildLabel(cliId) : found ? 'Found' : 'Not found' }}</span>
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
      <button v-if="!custom && found" class="small-btn" data-test="tile-update" v-change :disabled="updating || !installOk" :aria-busy="updating"
        :title="byApp ? 'Downloads the newest release from Yawble Cloud when it is newer than this one' : undefined"
        @click="emit('update')"><BusyLabel :busy="!!updating" :text="byApp ? 'Updating…' : 'Opening…'">Update</BusyLabel></button>
      <button v-if="!custom && !found && !loading && installable.includes(cliId)" class="primary small-btn" data-test="tile-install-btn" v-change :disabled="updating || !installOk" :aria-busy="updating"
        :title="byApp ? 'Downloads it from Yawble Cloud, checks it and installs it' : 'Opens a terminal that runs the maker\'s own install command'"
        @click="emit('install')"><BusyLabel :busy="!!updating" :text="byApp ? 'Installing…' : 'Opening…'">Install</BusyLabel></button>
      <button v-if="!notOffered" class="small-btn" data-test="tile-duplicate" v-change :disabled="!changeOk" @click="emit('duplicate')">Duplicate</button>
      <button v-if="custom" class="small-btn" data-test="tile-edit" v-change :disabled="!changeOk" @click="emit('edit')">Edit</button>
      <button v-if="custom" class="small-btn danger" data-test="tile-delete" v-change :disabled="!changeOk" @click="emit('remove')">Delete</button>
    </header>
    <div class="body small">
      <slot />
      <div v-if="found && detected" class="muted" data-test="tile-install">
        <span class="mono" data-test="cli-path" :title="detected.launcherPath ?? ''">{{ detected.executablePath }}</span>
        · version <strong data-test="cli-version">{{ detected.version ?? 'unknown' }}</strong>
        · installed with <span data-test="cli-kind">{{ kinds[detected.installKind] ?? detected.installKind }}</span>
        <template v-if="variant"> · installed: <span data-test="cli-variant" :data-variant="detected.variant">{{ variant }}</span></template>
        <template v-if="detected.launcherPath && detected.launcherPath !== detected.executablePath"> · started as <span class="mono">{{ detected.launcherPath }}</span></template>
      </div>
      <!-- The core's sign-in check, in its own words: signed in (and how agents use it), or how to sign in. -->
      <div v-if="found && !custom && detected?.signIn?.detail" :class="detected.signIn.status === 'signed-in' ? 'muted' : 'warn'"
        :data-status="detected.signIn.status" data-test="cli-signin">{{ signInDetailText(detected.signIn) }}</div>
      <div v-else-if="detected && !found && byApp && !custom" data-test="cli-install-help">{{ appInstallHelp }}</div>
      <div v-else-if="detected && !found && !notOffered" data-test="cli-install-help">{{ custom ? `${baseTitle} is not installed: ` : '' }}<template v-for="(part, i) in linkParts(detected.installHelp)" :key="i"><a v-if="part.href" :href="part.href" target="_blank" rel="noopener">{{ part.text }}</a><template v-else>{{ part.text }}</template></template></div>
      <CliSignInAction v-if="offer" :offer="offer" :remote="remote" :busy="signingIn" @sign-in="emit('signIn')" />
      <CopilotAllowAccess v-else-if="!custom && needsSignInPermission(detected)" :remote="remote" :busy="allowing" :answer="allowAnswer" @allow="emit('allowAccess')" />
      <!-- Yawble Agent's model calls go to Yawble Cloud only, with the access the Cloud Link gives: one line saying where
           that stands and why, and for not linked / turned off here the way to Settings → Cloud Link. -->
      <div v-if="byApp && !custom" class="key-row" data-test="yawble-model" :data-state="cloud?.state ?? (modelSourceLoading && !source ? 'loading' : 'unknown')">
        <span class="choice">Yawble Cloud</span>
        <InfoTip :text="agentsTips.yawbleAgentModel" label="Yawble Cloud" test="tip-agents-yawble-model" />
        <span v-if="!source && modelSourceLoading" class="muted faint" data-test="yawble-cloud-status">…</span>
        <span v-else-if="line" :class="line.tone" data-test="yawble-cloud-status">{{ line.text }}</span>
        <button v-if="linkButton" class="small-btn" data-test="yawble-cloud-link" @click="emit('openLink')">Open Settings → Cloud Link</button>
      </div>
      <!-- The model Terminal and Test run (this session only; the agent's own model stays as it is). -->
      <div v-if="runnable && sessionModels && terminalOk" class="key-row" data-test="tile-session-model"
        title="The model the next Terminal or Test session runs; the agent's default model is not changed">
        <span class="muted">Terminal / Test model</span>
        <AgentModelPicker :model-value="sessionModel" :models="sessionModels" :test-id="`session-model-${cliId}`"
          :default-label="sessionDefault" :note="false" @open="emit('sessionModelOpen')" @update:model-value="(m: string) => emit('update:sessionModel', m)" />
      </div>
      <div v-if="signInMode" class="muted" :data-mode="props.signInMode" data-test="tile-signin-mode">{{ signInMode }}</div>
      <div v-if="loading" class="muted faint" data-test="tile-default-model-loading" aria-label="Loading the default model">Default model: …</div>
      <div v-else class="muted" data-test="tile-default-model">Default model: {{ defaultModel || "the CLI's default" }}</div>
      <ul v-if="problems.length" class="problems" data-test="cli-problems">
        <li v-for="p in problems" :key="p" class="warn">{{ p }}</li>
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
.key-row { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
.choice { display: inline-flex; align-items: center; gap: 4px; font-weight: 600; }
.small { font-size: 12px; }
.faint { opacity: 0.6; }
.mono { font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; word-break: break-all; }
/* A phone: the buttons wrap onto their own rows at 44 px; a custom agent is not indented. */
@media (max-width: 759.98px) {
  .tile.custom { margin-left: 0; }
  .grow { flex-basis: 100%; height: 0; }
  .small-btn { min-height: 44px; padding: 0 12px; font-size: 13px; }
}
</style>
