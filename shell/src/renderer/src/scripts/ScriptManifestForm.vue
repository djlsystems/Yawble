<script setup lang="ts">
// script.json as a form: the script's name and description, its main file, the trigger kinds it accepts, the settings
// it declares and the integrations it calls (picked from the app's). Every change is written back as script.json's text (what the form does
// not show is kept), which its owner writes to the working files like anything typed.
import { ref, watch } from 'vue';
import { vChange } from '../remoteAccess';
import { readManifest, settingTypes, triggerKinds, writeManifest, type ManifestForm, type SettingType } from './scripts';

/** `integrations`: the app's integrations to pick from (name and kind: api or email). */
const props = defineProps<{ modelValue: string; mainFiles: string[]; integrations?: { name: string; kind: string }[] }>();
const emit = defineEmits<{ 'update:modelValue': [text: string] }>();

const form = ref<ManifestForm | null>(null);
let base: Record<string, unknown> = {};
let written = '';

function load(text: string) {
  if (text === written && form.value) return; // the form's own change, back from its owner
  const read = readManifest(text);
  form.value = read?.form ?? null;
  base = read?.base ?? {};
  written = text;
}
watch(() => props.modelValue, load, { immediate: true });

function changed() {
  if (!form.value) return;
  written = writeManifest(form.value, base);
  emit('update:modelValue', written);
}

function toggleTrigger(id: string, on: boolean) {
  const f = form.value!;
  // Kept in the order the kinds are listed, whatever order they are ticked in.
  f.triggers = triggerKinds.map((k) => k.id).filter((k) => (k === id ? on : f.triggers.includes(k)));
  changed();
}
function addSetting() { form.value!.settings.push({ name: '', type: 'string', label: '', default: '' }); changed(); }
function removeSetting(i: number) { form.value!.settings.splice(i, 1); changed(); }
function setType(i: number, type: SettingType) {
  const s = form.value!.settings[i]!;
  s.type = type;
  s.default = type === 'bool' ? false : '';
  changed();
}
function addIntegration() { form.value!.integrations.push(''); }
/** Whether a name the script already lists is one of the app's integrations (any case). */
const known = (name: string) => (props.integrations ?? []).some((i) => i.name.toLowerCase() === name.trim().toLowerCase());
function removeIntegration(i: number) { form.value!.integrations.splice(i, 1); changed(); }
</script>

<template>
  <p v-if="!form" class="error" data-test="script-manifest-unreadable">script.json is not a JSON object, so it cannot be shown as a form. Edit as text to fix it.</p>
  <form v-else class="manifest" data-test="script-manifest-form" @submit.prevent @input="changed" @change="changed">
    <label>Name <input v-model="form.name" v-change data-test="manifest-name" maxlength="80" /></label>
    <label>What it does <input v-model="form.description" v-change data-test="manifest-description" /></label>
    <label>Main file
      <select v-model="form.main" v-change data-test="manifest-main">
        <option v-for="f in [...new Set([form.main, ...mainFiles])]" :key="f" :value="f">{{ f }}</option>
      </select>
    </label>
    <fieldset>
      <legend>What may start it</legend>
      <label v-for="k in triggerKinds" :key="k.id" class="check">
        <input v-change type="checkbox" :checked="form.triggers.includes(k.id)" :data-test="`manifest-trigger-${k.id}`"
          @change.stop="toggleTrigger(k.id, ($event.target as HTMLInputElement).checked)" />
        {{ k.label }}
      </label>
      <p class="muted small">You can always run it from here.</p>
    </fieldset>
    <label>The input an agent's call should give <input v-model="form.input" v-change data-test="manifest-input" placeholder="Optional, one line" /></label>

    <fieldset>
      <legend>Settings</legend>
      <p v-if="!form.settings.length" class="muted small">None. A setting is a value you set on the script; the script reads it as settings.name.</p>
      <div v-for="(s, i) in form.settings" :key="i" class="setting" data-test="manifest-setting">
        <label>Name <input v-model="s.name" v-change :data-test="`manifest-setting-name-${i}`" placeholder="threshold" /></label>
        <label>Type
          <select v-change :value="s.type" :data-test="`manifest-setting-type-${i}`" @change.stop="setType(i, ($event.target as HTMLSelectElement).value as SettingType)">
            <option v-for="k in settingTypes" :key="k.id" :value="k.id">{{ k.label }}</option>
          </select>
        </label>
        <label class="wide">Label <input v-model="s.label" v-change :data-test="`manifest-setting-label-${i}`" placeholder="What the Settings dialog calls it" /></label>
        <label v-if="s.type === 'bool'" class="check"><input v-model="s.default" v-change type="checkbox" :data-test="`manifest-setting-default-${i}`" /> On by default</label>
        <label v-else>Default <input v-model="s.default" v-change :type="s.type === 'string' ? 'text' : 'number'" step="any" :data-test="`manifest-setting-default-${i}`" /></label>
        <button v-change type="button" class="mini" :aria-label="`Remove the setting ${s.name || i + 1}`" :data-test="`manifest-setting-remove-${i}`" @click="removeSetting(i)">Remove</button>
      </div>
      <button v-change type="button" class="ghost" data-test="manifest-setting-add" @click="addSetting">+ Add a setting</button>
    </fieldset>

    <fieldset>
      <legend>Integrations it calls</legend>
      <p v-if="!form.integrations.length" class="muted small">None. Pick each integration the script calls; Save refuses one that does not exist.</p>
      <div v-for="(_, i) in form.integrations" :key="i" class="integration">
        <select v-model="form.integrations[i]" v-change :data-test="`manifest-integration-${i}`" :aria-label="`Integration ${i + 1}`" @change="changed">
          <option value="" disabled>Pick an integration</option>
          <option v-if="form.integrations[i] && !known(form.integrations[i]!)" :value="form.integrations[i]">{{ form.integrations[i] }} (not in Settings &gt; Integrations)</option>
          <option v-for="o in integrations ?? []" :key="`${o.kind}:${o.name}`" :value="o.name">{{ o.name }} ({{ o.kind === 'email' ? 'mailbox' : 'web API' }})</option>
        </select>
        <button v-change type="button" class="mini" :aria-label="`Remove integration ${i + 1}`" :data-test="`manifest-integration-remove-${i}`" @click="removeIntegration(i)">Remove</button>
      </div>
      <button v-change type="button" class="ghost" data-test="manifest-integration-add" @click="addIntegration">+ Add an integration</button>
    </fieldset>
  </form>
</template>

<style scoped>
.manifest { flex: 1 1 0; min-height: 0; overflow: auto; display: flex; flex-direction: column; gap: 10px; padding: 10px 12px; border: 1px solid var(--line); border-radius: 8px; background: var(--surface); }
label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--ink-soft); }
label input, label select { font-size: 13px; }
label.check { flex-direction: row; align-items: center; gap: 6px; font-size: 13px; color: var(--ink); }
fieldset { border: 1px solid var(--line-soft); border-radius: 8px; padding: 8px 10px; margin: 0; display: flex; flex-direction: column; gap: 6px; min-width: 0; }
legend { font-size: 12px; font-weight: 600; color: var(--ink-soft); padding: 0 4px; }
.setting { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1fr) minmax(0, 2fr) minmax(0, 1fr) auto; gap: 6px; align-items: end; padding-bottom: 6px; border-bottom: 1px solid var(--line-soft); }
.integration { display: flex; gap: 6px; }
.integration select { flex: 1; min-width: 0; }
.mini { font-size: 12px; }
.ghost { align-self: flex-start; border: 0; background: transparent; color: var(--accent); padding: 2px 4px; }
.muted { color: var(--muted); margin: 0; }
.small { font-size: 12px; }
.error { color: var(--bad); margin: 0; }
@media (max-width: 759.98px) {
  .setting { grid-template-columns: minmax(0, 1fr); }
  label input:not([type=checkbox]), label select, .integration select, button { min-height: 44px; }
  label.check { min-height: 44px; }
}
</style>
