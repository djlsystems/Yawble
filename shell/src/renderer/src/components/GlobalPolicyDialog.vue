<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue';
import type { GlobalPolicyDoc, PolicyGlobalInput } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { CLIPBOARD } from '../policyFields';
import { fromSeconds, toSeconds, UNIT_SECONDS, type TimeUnit } from '../timeUnits';
import {
  fieldToMb, memoryToField, MemoryUnits, runMemoryPlaceholder, runMemoryProblem, switchUnit, type MemoryUnit,
} from '../runMemory';
import { kernelPoolProblem, KernelPoolHoldDefault, KernelPoolWarnDefault } from '../kernelMemory';
import { addEntries, hasEntries } from '../listEntries';
import { useHostProblems } from '../hostChecks';
import GuardrailPanel from './GuardrailPanel.vue';
import ListEditor from './ListEditor.vue';
import NetworkSettings from './NetworkSettings.vue';
import Modal from './Modal.vue';
import LoadingNote from './LoadingNote.vue';
import BusyLabel from './BusyLabel.vue';
import InfoTip from './InfoTip.vue';
import { guardrailsTips } from '../settingsTips';

// The global policy editor, including the one global run limit (app.maxConcurrentAgents).
// One column of section cards (Limits, Network, Files and folders, Desktop, Sandbox, Guardrail check) and a footer
// that stays in view with Save. Every field is saved with policy.saveGlobal. The disk quota is not edited here: a value
// already stored is sent back exactly as loaded. Memory for agent runs shows only for a core that answers its default.
const props = defineProps<{ api?: YawbleApi; pollMs?: number; inline?: boolean }>();
const emit = defineEmits<{ close: []; changed: [] }>();
const api = resolveApi(props.api);

const loadError = ref<string | null>(null);
const error = ref<string | null>(null);
const saved = ref(false);
const saving = ref(false);
const activeTab = ref<'limits' | 'network' | 'files' | 'desktop' | 'sandbox'>('limits');
const doc = ref<GlobalPolicyDoc | null>(null);
const f = reactive({
  maxConcurrentAgents: '', heavyWorkAtOnce: '1', runMemory: '', runMemoryUnit: 'GB' as MemoryUnit,
  kernelPoolWarn: '', kernelPoolHold: '',
  allowHosts: [] as string[], grantableRoots: [] as string[], readonly: [] as string[], readwrite: [] as string[], denied: [] as string[],
  wallTimeout: '', wallUnit: 'minutes' as TimeUnit, idleTimeout: '', idleUnit: 'minutes' as TimeUnit,
  clipboard: 'none',
});
/** Seconds is offered as a unit only for a timeout that was saved as a number of seconds no minute count gives. */
const secondsUnit = reactive({ wall: false, idle: false });
/** Text typed in a list editor's Add field and not added yet: a change too, added by Save before it saves. */
type ListKey = 'allowHosts' | 'grantableRoots' | 'readonly' | 'readwrite' | 'denied';
const LIST_KEYS: ListKey[] = ['allowHosts', 'grantableRoots', 'readonly', 'readwrite', 'denied'];
const pending = reactive<Record<ListKey, string>>({ allowHosts: '', grantableRoots: '', readonly: '', readwrite: '', denied: '' });
/** A timeout as the duration it stands for (seconds), so a unit switch that keeps the duration is no change. */
const duration = (t: string, unit: TimeUnit) => {
  const s = t.trim() === '' ? NaN : toSeconds(Number(t), unit);
  return Number.isFinite(s) ? s : `${t}|${unit}`;
};
/** The form as last loaded or saved: Save is offered only when something differs from it. */
const pristine = ref('');
/** Memory for agent runs as the amount it stands for (MB), so a unit switch that keeps it is no change. */
const memoryAmount = () => {
  const mb = fieldToMb(f.runMemory, f.runMemoryUnit);
  return mb === null || !Number.isNaN(mb) ? mb : `${f.runMemory}|${f.runMemoryUnit}`;
};
const snapshot = () => JSON.stringify({
  ...f, wallTimeout: duration(f.wallTimeout, f.wallUnit), wallUnit: null, idleTimeout: duration(f.idleTimeout, f.idleUnit), idleUnit: null,
  runMemory: memoryAmount(), runMemoryUnit: null,
});
/** The core keeps Memory for agent runs: it answers the default (an older core does not, and refuses the key on save). */
const hasRunMemory = computed(() => typeof doc.value?.app.runMemoryDefaultMb === 'number');
const runMemoryHint = computed(() => runMemoryPlaceholder(doc.value?.app.runMemoryDefaultMb));
/** The core keeps the kernel memory watchdog's thresholds: it answers both (an older core does not, and refuses the keys). */
const hasKernelPool = computed(() => typeof doc.value?.app.kernelPoolWarnPercent === 'number' && typeof doc.value?.app.kernelPoolHoldPercent === 'number');
function changeMemoryUnit(unit: MemoryUnit) {
  f.runMemory = switchUnit(f.runMemory, f.runMemoryUnit, unit);
  f.runMemoryUnit = unit;
}
const dirty = computed(() => doc.value !== null && (snapshot() !== pristine.value || LIST_KEYS.some((k) => hasEntries(pending[k]))));
watch(dirty, (d) => { if (d) saved.value = false; });
/** The save bar shows only with something to save, while a save runs, or with a save's error. */
const showBar = computed(() => dirty.value || saving.value || !!error.value);

/** The allowed hosts the core refuses (FloorRules.HostProblem), in its words: shown under the list before Save. */
const hostProblems = useHostProblems(api, () => f.allowHosts);

/** The hosts package managers download from: NuGet (api + its CDN), npm, and PyPI (index + files). */
const PackageRegistries = ['api.nuget.org', 'globalcdn.nuget.org', 'registry.npmjs.org', 'pypi.org', 'files.pythonhosted.org'];
function addHosts(hosts: string[]) {
  f.allowHosts = [...f.allowHosts, ...hosts.filter((h) => !f.allowHosts.includes(h))];
}
const num = (t: string, label: string, optional = false): number | undefined => {
  if (t.trim() === '' && optional) return undefined;
  const n = Number(t);
  if (!Number.isInteger(n)) throw new Error(`${label}: a whole number`);
  return n;
};
/** A unit switch keeps the duration: 2 hours → 120 minutes; 90 seconds → 1.5 minutes (saved back as 90 s). */
function changeUnit(which: 'wall' | 'idle', unit: TimeUnit) {
  const valueKey = which === 'wall' ? 'wallTimeout' : 'idleTimeout';
  const unitKey = which === 'wall' ? 'wallUnit' : 'idleUnit';
  const t = f[valueKey];
  const s = t.trim() === '' ? NaN : toSeconds(Number(t), f[unitKey]);
  if (Number.isFinite(s)) f[valueKey] = String(s / UNIT_SECONDS[unit]);
  f[unitKey] = unit;
}
const seconds = (t: string, unit: TimeUnit, label: string): number => {
  const s = t.trim() === '' ? NaN : toSeconds(Number(t), unit);
  if (!Number.isInteger(s)) throw new Error(`${label}: a whole number of seconds`);
  return s;
};

function fill(d: GlobalPolicyDoc) {
  doc.value = d;
  const wall = fromSeconds(d.compute.wallTimeoutSec);
  const idle = fromSeconds(d.compute.idleTimeoutSec);
  secondsUnit.wall = wall.unit === 'seconds';
  secondsUnit.idle = idle.unit === 'seconds';
  const mem = memoryToField(d.app.runMemoryMb);
  Object.assign(f, {
    maxConcurrentAgents: String(d.app.maxConcurrentAgents), heavyWorkAtOnce: String(d.app.heavyWorkAtOnce ?? 1),
    runMemory: mem.value, runMemoryUnit: mem.unit,
    kernelPoolWarn: String(d.app.kernelPoolWarnPercent ?? ''), kernelPoolHold: String(d.app.kernelPoolHoldPercent ?? ''),
    allowHosts: [...d.network.allowHosts], grantableRoots: [...d.filesystem.grantableRoots],
    readonly: [...d.filesystem.readonly], readwrite: [...d.filesystem.readwrite], denied: [...d.filesystem.denied],
    wallTimeout: String(wall.value), wallUnit: wall.unit, idleTimeout: String(idle.value), idleUnit: idle.unit,
    clipboard: d.ui.clipboard,
  });
  for (const k of LIST_KEYS) pending[k] = '';
  pristine.value = snapshot();
}

onMounted(async () => {
  try { fill(await api.call('policy.getGlobal')); } catch (e) { loadError.value = errorText(e); }
});

// The disk quota: not shown or edited here; a stored value goes back unchanged.
const CAPS = ['diskMb'] as const;

async function save() {
  error.value = null;
  saved.value = false;
  saving.value = true;
  for (const k of LIST_KEYS) {
    f[k] = addEntries(f[k], pending[k]);
    pending[k] = '';
  }
  try {
    const compute: NonNullable<PolicyGlobalInput['compute']> = {
      wallTimeoutSec: seconds(f.wallTimeout, f.wallUnit, 'Wall-clock timeout'),
      idleTimeoutSec: seconds(f.idleTimeout, f.idleUnit, 'Idle timeout'),
    };
    for (const k of CAPS) {
      const v = doc.value?.compute[k];
      if (v != null) compute[k] = v;
    }
    const app: NonNullable<PolicyGlobalInput['app']> = {
      maxConcurrentAgents: num(f.maxConcurrentAgents, 'Global run limit')!, backend: doc.value?.app.backend ?? 'default',
      heavyWorkAtOnce: num(f.heavyWorkAtOnce, 'Heavy work at once')!,
    };
    if (hasRunMemory.value) {
      const mb = fieldToMb(f.runMemory, f.runMemoryUnit);
      const problem = runMemoryProblem(mb, doc.value?.app.machineMemoryMb);
      if (problem) throw new Error(problem);
      app.runMemoryMb = mb;
    }
    if (hasKernelPool.value) {
      const problem = kernelPoolProblem(f.kernelPoolWarn, f.kernelPoolHold);
      if (problem) throw new Error(problem);
      app.kernelPoolWarnPercent = Number(f.kernelPoolWarn);
      app.kernelPoolHoldPercent = Number(f.kernelPoolHold);
    }
    const policy: PolicyGlobalInput = {
      filesystem: { grantableRoots: [...f.grantableRoots], readonly: [...f.readonly], readwrite: [...f.readwrite], denied: [...f.denied] },
      network: { allowHosts: [...f.allowHosts] },
      compute,
      ui: { clipboard: f.clipboard },
      app,
    };
    fill(await api.call('policy.saveGlobal', { policy }));
    saved.value = true;
    emit('changed');
  } catch (e) {
    error.value = errorText(e);
  } finally {
    saving.value = false;
  }
}

const units = (offerSeconds: boolean): TimeUnit[] => (offerSeconds ? ['seconds', 'minutes', 'hours'] : ['minutes', 'hours']);
</script>

<template>
  <Modal :inline="inline" title="Global policy" wide @close="emit('close')">
    <p v-if="loadError" class="error" data-test="global-error">{{ loadError }}</p>
    <LoadingNote v-if="!doc && !loadError" text="Loading the global policy…" />
    <div v-if="doc" class="gp" data-test="global-form">
      <nav class="subtabs" role="tablist" aria-label="Guardrails sections">
        <button role="tab" data-test="guardrails-tab-limits" :aria-selected="activeTab === 'limits'" :class="{ on: activeTab === 'limits' }" @click="activeTab = 'limits'">Limits</button>
        <button role="tab" data-test="guardrails-tab-network" :aria-selected="activeTab === 'network'" :class="{ on: activeTab === 'network' }" @click="activeTab = 'network'">Network</button>
        <button role="tab" data-test="guardrails-tab-files" :aria-selected="activeTab === 'files'" :class="{ on: activeTab === 'files' }" @click="activeTab = 'files'">Files and folders</button>
        <button role="tab" data-test="guardrails-tab-desktop" :aria-selected="activeTab === 'desktop'" :class="{ on: activeTab === 'desktop' }" @click="activeTab = 'desktop'">Desktop</button>
        <button role="tab" data-test="guardrails-tab-sandbox" :aria-selected="activeTab === 'sandbox'" :class="{ on: activeTab === 'sandbox' }" @click="activeTab = 'sandbox'">Sandbox</button>
      </nav>
      <section v-if="activeTab === 'limits'" class="card rows" data-test="global-section-limits">
        <h3>Limits</h3>
        <p class="lead">How many agents run at once, and how long a run may take.</p>
        <div class="prow">
          <label class="plabel" for="gp-max"><span class="ptitle">Global run limit <InfoTip :text="guardrailsTips.maxConcurrent" label="Global run limit" test="tip-guardrails-max-concurrent" /></span>
            <span class="hint">most sandboxes at once across all teams: member runs, Manager runs and interactive sessions</span></label>
          <div class="pctl"><input id="gp-max" v-model="f.maxConcurrentAgents" class="num" inputmode="numeric" data-test="global-maxConcurrentAgents" /></div>
        </div>
        <div class="prow">
          <label class="plabel" for="gp-heavy"><span class="ptitle">Heavy work at once <InfoTip :text="guardrailsTips.heavyWork" label="Heavy work at once" test="tip-guardrails-heavy-work" /></span>
            <span class="hint">how many agents may run a full test suite, a full build or an image build at the same time (1-8); the others wait their turn</span></label>
          <div class="pctl"><input id="gp-heavy" v-model="f.heavyWorkAtOnce" class="num" inputmode="numeric" data-test="global-heavyWorkAtOnce" /></div>
        </div>
        <div v-if="hasRunMemory" class="prow" data-test="global-runMemory-row">
          <label class="plabel" for="gp-run-memory"><span class="ptitle">Memory for agent runs <InfoTip :text="guardrailsTips.runMemory" label="Memory for agent runs" test="tip-guardrails-run-memory" /></span>
            <span class="hint">a run waits to start while agent runs use this much memory; a running run is never stopped</span></label>
          <div class="pctl">
            <input id="gp-run-memory" v-model="f.runMemory" class="mem" inputmode="decimal" :placeholder="runMemoryHint" data-test="global-runMemoryMb" />
            <select :value="f.runMemoryUnit" aria-label="Memory for agent runs unit" data-test="global-runMemoryMb-unit"
              @change="changeMemoryUnit(($event.target as HTMLSelectElement).value as MemoryUnit)">
              <option v-for="u in MemoryUnits" :key="u" :value="u">{{ u }}</option>
            </select>
          </div>
        </div>
        <div v-if="hasKernelPool" class="prow" data-test="global-kernelPoolWarn-row">
          <label class="plabel" for="gp-kernel-warn"><span class="ptitle">Kernel memory warning <InfoTip :text="guardrailsTips.kernelPoolWarn" label="Kernel memory warning" test="tip-guardrails-kernel-pool-warn" /></span>
            <span class="hint">Health warns when the kernel paged pool reaches this share of the computer's memory</span></label>
          <div class="pctl"><input id="gp-kernel-warn" v-model="f.kernelPoolWarn" class="num" inputmode="numeric" :placeholder="`default: ${KernelPoolWarnDefault}`" data-test="global-kernelPoolWarnPercent" /><span>% of RAM</span></div>
        </div>
        <div v-if="hasKernelPool" class="prow" data-test="global-kernelPoolHold-row">
          <label class="plabel" for="gp-kernel-hold"><span class="ptitle">Kernel memory hold <InfoTip :text="guardrailsTips.kernelPoolHold" label="Kernel memory hold" test="tip-guardrails-kernel-pool-hold" /></span>
            <span class="hint">new runs are held while the kernel paged pool reaches this share of the computer's memory</span></label>
          <div class="pctl"><input id="gp-kernel-hold" v-model="f.kernelPoolHold" class="num" inputmode="numeric" :placeholder="`default: ${KernelPoolHoldDefault}`" data-test="global-kernelPoolHoldPercent" /><span>% of RAM</span></div>
        </div>
        <div class="prow">
          <label class="plabel" for="gp-wall"><span class="ptitle">Wall-clock timeout <InfoTip :text="guardrailsTips.wallTimeout" label="Wall-clock timeout" test="tip-guardrails-wall-timeout" /></span>
            <span class="hint">a run is stopped after this long</span></label>
          <div class="pctl">
            <input id="gp-wall" v-model="f.wallTimeout" class="num" inputmode="numeric" data-test="global-wallTimeoutSec" />
            <select :value="f.wallUnit" aria-label="Wall-clock timeout unit" data-test="global-wallTimeoutSec-unit"
              @change="changeUnit('wall', ($event.target as HTMLSelectElement).value as TimeUnit)">
              <option v-for="u in units(secondsUnit.wall)" :key="u" :value="u">{{ u }}</option>
            </select>
          </div>
        </div>
        <div class="prow">
          <label class="plabel" for="gp-idle"><span class="ptitle">Idle timeout <InfoTip :text="guardrailsTips.idleTimeout" label="Idle timeout" test="tip-guardrails-idle-timeout" /></span>
            <span class="hint">a headless run with no progress for this long is stopped</span></label>
          <div class="pctl">
            <input id="gp-idle" v-model="f.idleTimeout" class="num" inputmode="numeric" data-test="global-idleTimeoutSec" />
            <select :value="f.idleUnit" aria-label="Idle timeout unit" data-test="global-idleTimeoutSec-unit"
              @change="changeUnit('idle', ($event.target as HTMLSelectElement).value as TimeUnit)">
              <option v-for="u in units(secondsUnit.idle)" :key="u" :value="u">{{ u }}</option>
            </select>
          </div>
        </div>
      </section>

      <section v-if="activeTab === 'network'" class="card rows" data-test="global-section-network">
        <h3>Network</h3>
        <p class="lead">The hosts every agent's sandbox may connect to (the CONNECT allowlist).</p>
        <div class="prow">
          <div class="plabel"><span class="ptitle">Allowed hosts <InfoTip :text="guardrailsTips.allowHosts" label="Allowed hosts" test="tip-guardrails-allow-hosts" /></span>
            <span class="hint">beyond the model API and the team bus</span></div>
          <div class="pctl col">
            <ListEditor v-model="f.allowHosts" v-model:draft="pending.allowHosts" sorted add-label="Add host" placeholder="Add host, e.g. api.github.com or *.digicert.com" data-test="global-allowHosts" />
            <NetworkSettings :api="api" />
            <span class="hint">A host, or a domain allow: <code>*.digicert.com</code> is every subdomain of digicert.com (list digicert.com itself separately).</span>
            <p v-for="p in hostProblems" :key="p.host" class="problem" data-test="global-allowHosts-problem">{{ p.problem }}</p>
            <div class="presets">
              <button type="button" data-test="global-add-registries" title="Lets agents restore .NET, npm and Python packages (dotnet restore, npm ci, pip install)" @click="addHosts(PackageRegistries)">
                + Package registries (NuGet, npm, PyPI)</button>
              <span class="hint">Teams that build code need these to restore packages.</span>
            </div>
          </div>
        </div>
      </section>

      <section v-if="activeTab === 'files'" class="card rows" data-test="global-section-files">
        <h3>Files and folders</h3>
        <p class="lead">What every agent may read and write on this computer, on top of its team's own folders.</p>
        <div class="prow">
          <div class="plabel"><span class="ptitle">Folders agents may be granted <InfoTip :text="guardrailsTips.grantableRoots" label="Folders agents may be granted" test="tip-guardrails-grantable-roots" /></span>
            <span class="hint">a team's settings can grant folders inside these</span></div>
          <div class="pctl col"><ListEditor v-model="f.grantableRoots" v-model:draft="pending.grantableRoots" mono add-label="Add folder" placeholder="Add folder" data-test="global-grantableRoots" /></div>
        </div>
        <div class="prow">
          <div class="plabel"><span class="ptitle">Read-only for every agent <InfoTip :text="guardrailsTips.readonly" label="Read-only for every agent" test="tip-guardrails-readonly" /></span></div>
          <div class="pctl col"><ListEditor v-model="f.readonly" v-model:draft="pending.readonly" mono add-label="Add folder" placeholder="Add folder" data-test="global-readonly" /></div>
        </div>
        <div class="prow">
          <div class="plabel"><span class="ptitle">Read/write for every agent <InfoTip :text="guardrailsTips.readwrite" label="Read/write for every agent" test="tip-guardrails-readwrite" /></span></div>
          <div class="pctl col"><ListEditor v-model="f.readwrite" v-model:draft="pending.readwrite" mono add-label="Add folder" placeholder="Add folder" data-test="global-readwrite" /></div>
        </div>
        <div class="prow">
          <div class="plabel"><span class="ptitle">Denied for every agent <InfoTip :text="guardrailsTips.denied" label="Denied for every agent" test="tip-guardrails-denied" /></span></div>
          <div class="pctl col"><ListEditor v-model="f.denied" v-model:draft="pending.denied" mono add-label="Add folder" placeholder="Add folder" data-test="global-denied" /></div>
        </div>
      </section>

      <section v-if="activeTab === 'desktop'" class="card rows" data-test="global-section-desktop">
        <h3>Desktop</h3>
        <p class="lead">What an agent's sandbox may share with your desktop session.</p>
        <div class="prow">
          <label class="plabel" for="gp-clip"><span class="ptitle">Clipboard <InfoTip :text="guardrailsTips.clipboard" label="Clipboard" test="tip-guardrails-clipboard" /></span>
            <span class="hint">GUI access is always off in the MVP.</span></label>
          <div class="pctl">
            <select id="gp-clip" v-model="f.clipboard" data-test="global-clipboard"><option v-for="c in CLIPBOARD" :key="c">{{ c }}</option></select>
          </div>
        </div>
      </section>

      <section v-if="activeTab === 'sandbox'" class="card rows" data-test="global-section-sandbox">
        <h3>Sandbox</h3>
        <p class="lead">How runs are isolated on this computer.</p>
        <div class="prow">
          <div class="plabel"><span class="ptitle">Backend <InfoTip :text="guardrailsTips.backend" label="Backend" test="tip-guardrails-backend" /></span></div>
          <div class="pctl"><span data-test="global-backend">{{ doc.app.backend }}: this OS's default sandbox backend (ProcessContainer, bubblewrap or Seatbelt).</span></div>
        </div>
      </section>

      <section class="card" data-test="global-guardrail">
        <h3>Guardrail check <InfoTip :text="guardrailsTips.guardrailCheck" label="Guardrail check" test="tip-guardrails-check" /></h3>
        <p class="lead">Runs the global policy alone as a synthetic agent.</p>
        <GuardrailPanel :api="api" :poll-ms="pollMs" run-label="Run check" />
      </section>

      <!-- The save bar ends the page in its own place (never over a field), and only while there is something to save,
           a save runs, or a save was refused. -->
      <footer v-show="showBar" class="savebar" data-test="global-savebar">
        <span class="hint grow">Saving is refused if any rule breaks a floor (vendor hosts, IP literals, app folders) or the sandbox rejects the compiled request.</span>
        <span class="status">
          <span v-if="error" class="error" data-test="global-error">{{ error }}</span>
          <span v-else-if="dirty" class="hint" data-test="global-dirty">Unsaved changes</span>
        </span>
        <button class="primary" data-test="save-global" :disabled="!dirty || saving" :aria-busy="saving" @click="save"><BusyLabel :busy="saving" text="Saving…">Save global policy</BusyLabel></button>
      </footer>
      <p v-if="saved && !showBar" class="ok saved" data-test="global-saved"
        title="The run limit applies to the next admission at once; other changes apply from each agent's next run.">Saved</p>
    </div>
  </Modal>
</template>

<style scoped>
.gp { display: flex; flex-direction: column; gap: 12px; }
.subtabs { display: flex; flex-wrap: wrap; gap: 6px; }
.subtabs button { border: 1px solid var(--line); border-radius: 16px; background: var(--surface); color: var(--ink-soft); padding: 5px 10px; font-weight: 600; }
.subtabs button.on { border-color: var(--accent); background: var(--accent-soft); color: var(--accent); }
/* Only the cards of rows are size containers (for the narrow rule below): none holds a Modal, whose position: fixed
   would otherwise be placed against the card instead of the window. */
.card.rows { container-type: inline-size; }
.card { border: 1px solid var(--line); border-radius: 8px; background: var(--surface); padding: 12px 16px 6px; }
.card h3 { margin: 0; font-size: 14px; }
.lead { margin: 2px 0 6px; font-size: 12.5px; color: var(--muted); }
.prow { display: grid; grid-template-columns: minmax(180px, 2fr) 3fr; gap: 6px 20px; align-items: start; padding: 10px 0; border-top: 1px solid var(--line-soft); }
.ptitle { display: inline-flex; align-items: center; gap: 5px; }
.plabel { display: flex; flex-direction: column; gap: 2px; font-size: 13px; font-weight: 600; color: var(--ink); }
.hint { font-size: 12px; font-weight: 400; color: var(--muted); }
.problem { margin: 0; font-size: 12px; color: var(--bad); }
.pctl { display: flex; gap: 6px; align-items: center; flex-wrap: wrap; min-width: 0; font-size: 13px; }
.pctl.col { flex-direction: column; align-items: stretch; }
.num { width: 90px; }
/* Wide enough for its placeholder ("default: 9.6 GB (60% of this computer)"). */
.mem { width: 260px; max-width: 100%; }
.presets { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
/* In the page's flow after the last card: it never floats over a field. */
.savebar { display: flex; flex-wrap: wrap; gap: 12px; align-items: center; padding: 10px 16px; border: 1px solid var(--line); border-radius: 8px; background: var(--surface); }
.savebar .status:empty { display: none; }
.savebar .error { font-size: 12.5px; }
.saved { margin: 0; padding: 0 16px; font-weight: 600; font-size: 12.5px; color: var(--ok); }
/* Narrow: the control drops below its label. */
@container (max-width: 560px) {
  .prow { grid-template-columns: 1fr; }
}
</style>
