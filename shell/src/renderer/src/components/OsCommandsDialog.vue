<script setup lang="ts">
import { ref } from 'vue';
import type { OsCommand } from '../../../shared/coreTypes';
import Modal from './Modal.vue';

// "Different command on...": a program's own command on Windows, Linux or macOS. A system left empty runs the program
// and arguments of the main form; with those empty too, the program says "not set up for <system>" there. Nothing is saved
// until the program itself is saved.
const props = defineProps<{ commands: Record<string, OsCommand> }>();
const emit = defineEmits<{ close: []; apply: [Record<string, OsCommand>] }>();

const SYSTEMS = [{ key: 'windows', label: 'Windows' }, { key: 'linux', label: 'Linux' }, { key: 'macos', label: 'macOS' }] as const;
interface Row { program: string; args: string }
const rows = ref<Record<string, Row>>(Object.fromEntries(SYSTEMS.map((s) => [s.key, {
  program: props.commands[s.key]?.program ?? '', args: (props.commands[s.key]?.args ?? []).join('\n'),
}])));

const lines = (s: string) => s.split(/\r?\n/).map((x) => x.trim()).filter((x) => x.length > 0);
/** Arguments given with no program for that system. */
const problem = (key: string) => (!rows.value[key].program.trim() && lines(rows.value[key].args).length > 0 ? 'Give the program, or clear the arguments.' : null);
const anyProblem = () => SYSTEMS.some((s) => problem(s.key) !== null);

function apply() {
  const out: Record<string, OsCommand> = {};
  for (const s of SYSTEMS) {
    const r = rows.value[s.key];
    if (r.program.trim()) out[s.key] = { program: r.program.trim(), args: lines(r.args) };
  }
  emit('apply', out);
}
</script>

<template>
  <Modal title="Different command on…" @close="emit('close')">
    <div data-test="os-commands-dialog">
      <p class="muted small">A system you fill in runs its own command there. A system left empty runs the program and arguments of the main form; with those empty too, the program says it is not set up for that system. Always allow remembers every system's command.</p>
      <div v-for="s in SYSTEMS" :key="s.key" class="sys" :data-test="`os-${s.key}`">
        <h3>{{ s.label }}</h3>
        <label class="field">Program
          <input v-model="rows[s.key].program" class="mono" :data-test="`os-${s.key}-program`" />
        </label>
        <label class="field">Arguments (one per line)
          <textarea v-model="rows[s.key].args" rows="2" class="mono" :data-test="`os-${s.key}-args`"></textarea>
        </label>
        <p v-if="problem(s.key)" class="error small" :data-test="`os-${s.key}-problem`">{{ problem(s.key) }}</p>
      </div>
      <div class="row actions">
        <span class="grow"></span>
        <button data-test="os-cancel" @click="emit('close')">Cancel</button>
        <button class="primary" data-test="os-apply" :disabled="anyProblem()" @click="apply">Done</button>
      </div>
    </div>
  </Modal>
</template>

<style scoped>
.sys { margin-top: 10px; }
.sys h3 { margin: 0 0 4px; font-size: 13px; }
.field { display: flex; flex-direction: column; gap: 2px; font-size: 12.5px; margin-top: 4px; }
input, textarea { font: inherit; font-size: 13px; padding: 4px 7px; border: 1px solid var(--line); border-radius: 6px; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.muted { color: var(--muted); }
.small { font-size: 12px; margin: 2px 0; }
.error { color: var(--bad); }
.row { display: flex; gap: 8px; align-items: center; }
.actions { margin-top: 12px; }
</style>
