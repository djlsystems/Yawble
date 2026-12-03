<script setup lang="ts">
import { computed } from 'vue';
import {
  clampLayout, Densities, isDefaultLayout, LayoutDefaults, LayoutFields, LayoutMax, LayoutMin, LayoutStep, type Density, type LayoutKey, type LayoutSettings,
} from './layout';

/**
 * The Monitor's settings, opened by the cog beside Pinned: the density, the sound on a phone (no room beside the cog
 * there), and the layout forces: multipliers on the wall's link distance, link strength, repulsion, gravity and
 * friction. A change is sent at once (layout, clamped); Reset sends the defaults; Esc or × closes.
 */
const props = defineProps<{ layout: LayoutSettings; density: Density; soundOn: boolean; phone: boolean }>();
const emit = defineEmits<{ layout: [layout: LayoutSettings]; density: [level: Density]; toggleSound: []; close: [] }>();

const layoutChanged = computed(() => !isDefaultLayout(props.layout));
function setLayoutValue(key: LayoutKey, value: unknown): void {
  emit('layout', { ...props.layout, [key]: clampLayout(value, LayoutDefaults[key]) });
}
function onLayoutKey(e: KeyboardEvent): void {
  if (e.key === 'Escape') { e.stopPropagation(); emit('close'); }
}
</script>

<template>
  <div id="monitor-layout" class="forces" role="dialog" aria-label="Monitor settings" data-test="monitor-layout" @keydown="onLayoutKey">
    <header>
      <strong>Monitor settings</strong>
      <button class="ctl close" type="button" aria-label="Close" data-test="monitor-layout-close" @click="emit('close')">×</button>
    </header>
    <!-- The density heads the settings; a phone has no room beside the cog, so its sound sits here too. -->
    <div class="wallprefs">
      <span class="name">Activity</span>
      <div class="seg" role="group" aria-label="Density" data-test="monitor-density">
        <button v-for="d in Densities" :key="d.level" class="ctl" :class="{ on: density === d.level }" type="button" :aria-pressed="density === d.level"
          :data-test="`monitor-density-${d.level}`" :title="d.help" @click="emit('density', d.level)">{{ d.label }}</button>
      </div>
      <button v-if="phone" class="ctl sound" :class="{ on: soundOn }" type="button" data-test="monitor-sound" :aria-pressed="soundOn" @click="emit('toggleSound')">{{ soundOn ? 'Sound on' : 'Sound off' }}</button>
    </div>
    <label v-for="f in LayoutFields" :key="f.key" class="force" :title="f.help">
      <span class="name">{{ f.label }}</span>
      <input type="range" :min="LayoutMin" :max="LayoutMax" :step="LayoutStep" :value="layout[f.key]" :data-test="`monitor-layout-${f.key}`"
        @input="setLayoutValue(f.key, ($event.target as HTMLInputElement).value)" />
      <span class="val">{{ layout[f.key].toFixed(2) }}×</span>
      <span class="help">{{ f.help }}</span>
    </label>
    <footer>
      <span class="dim">Saved for this app.</span>
      <button class="ctl" type="button" :disabled="!layoutChanged" data-test="monitor-layout-reset" @click="emit('layout', { ...LayoutDefaults })">Reset</button>
    </footer>
  </div>
</template>

<style scoped>
.ctl { background: rgba(12, 19, 34, .85); color: #e2e8f0; border: 1px solid #1e293b; border-radius: 6px; padding: 3px 10px; font-size: 12px; }
.ctl:hover:not(:disabled) { border-color: #38bdf8; }
.dim { color: #94a3b8; }
.sound { display: inline-flex; align-items: center; padding: 3px 6px; color: #94a3b8; }
.sound.on { color: #e0f2fe; border-color: #38bdf8; background: rgba(56, 189, 248, .18); }
.seg { display: flex; }
.seg .ctl { border-radius: 0; margin-left: -1px; }
.seg .ctl:first-child { border-radius: 6px 0 0 6px; margin-left: 0; }
.seg .ctl:last-child { border-radius: 0 6px 6px 0; }
.seg .ctl:hover { position: relative; }
.seg .ctl.on { background: rgba(56, 189, 248, .18); border-color: #38bdf8; color: #e0f2fe; position: relative; }
/* The density's group as the Monitor's other groups draw it. */
.seg { background: transparent; color: #94a3b8; border: 0; padding: 2px 8px; font-size: 11px; }
.seg:hover { color: #e2e8f0; }
.wallprefs { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
.wallprefs .name { color: #e2e8f0; }
.forces { position: absolute; top: 44px; right: 12px; z-index: 3; width: 19rem; display: flex; flex-direction: column; gap: 10px;
  background: rgba(12, 19, 34, .96); border: 1px solid #334155; border-radius: 8px; padding: 10px 12px; font-size: 12px; }
.forces header, .forces footer { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
.forces .close { padding: 0 8px; }
.force { display: grid; grid-template-columns: 1fr 3.4rem; grid-template-areas: 'name val' 'range range' 'help help'; gap: 2px 8px; }
.force .name { grid-area: name; color: #e2e8f0; }
.force .val { grid-area: val; text-align: right; color: #94a3b8; font-variant-numeric: tabular-nums; }
.force input { grid-area: range; width: 100%; accent-color: #38bdf8; }
.force .help { grid-area: help; color: #64748b; font-size: 11px; }
/* A phone: the panel sits above the compact controls row, the screen's width less the margins, scrolling when it is taller. */
@media (max-width: 759.98px) {
  .forces { top: auto; bottom: 60px; left: 8px; right: 8px; width: auto; max-height: calc(100% - 76px); overflow-y: auto; }
  .forces .ctl { min-height: 44px; min-width: 44px; }
  .wallprefs .seg .ctl { padding: 0 10px; }
  .force input { min-height: 44px; }
}
</style>
