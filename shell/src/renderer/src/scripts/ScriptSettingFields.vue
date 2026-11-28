<script setup lang="ts">
// A field per setting a script declares, by its type. The fields hold what is typed (scripts.ts settingFields); the
// owner turns them into values (settingValues).
import type { ScriptSetting } from './scripts';

const props = defineProps<{ declared: ScriptSetting[]; modelValue: Record<string, string | boolean>; prefix: string }>();
const emit = defineEmits<{ 'update:modelValue': [fields: Record<string, string | boolean>] }>();
const set = (name: string, value: string | boolean) => emit('update:modelValue', { ...props.modelValue, [name]: value });
const hint = (s: ScriptSetting) => (s.default == null || s.default === '' ? '' : `Default: ${String(s.default)}`);
</script>

<template>
  <div class="fields">
    <label v-for="s in declared" :key="s.name" :class="{ check: s.type === 'bool' }">
      <template v-if="s.type === 'bool'">
        <input type="checkbox" :checked="modelValue[s.name] === true" :data-test="`${prefix}-${s.name}`" @change="set(s.name, ($event.target as HTMLInputElement).checked)" />
        <span>{{ s.label || s.name }}</span>
      </template>
      <template v-else>
        <span>{{ s.label || s.name }}</span>
        <input :type="s.type === 'string' ? 'text' : 'number'" :step="s.type === 'int' ? 1 : 'any'" :value="modelValue[s.name] ?? ''" :placeholder="hint(s)"
          :data-test="`${prefix}-${s.name}`" @input="set(s.name, ($event.target as HTMLInputElement).value)" />
      </template>
    </label>
  </div>
</template>

<style scoped>
.fields { display: flex; flex-direction: column; gap: 8px; }
label { display: flex; flex-direction: column; gap: 3px; font-size: 12px; color: var(--ink-soft); }
label.check { flex-direction: row; align-items: center; gap: 6px; font-size: 13px; color: var(--ink); }
label input:not([type=checkbox]) { font-size: 13px; }
@media (max-width: 759.98px) {
  label input:not([type=checkbox]) { min-height: 44px; }
  label.check { min-height: 44px; }
}
</style>
