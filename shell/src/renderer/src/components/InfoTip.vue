<script setup lang="ts">
import { onBeforeUnmount, ref, useId } from 'vue';
import { pushEscape } from '../escapeClose';

/**
 * A small (i) next to a field's label that explains the field, with an example, in a popover. The (i) is a button
 * (aria-label "About <label>"): a click or Enter opens the popover, and a second click, Enter, Escape or a click outside
 * it closes it. Escape closes only the popover, never the dialog the field is in. `text` is the explanation; `label`
 * names the field for the button's aria-label; `test` is the button's data-test (the popover's is `<test>-text`).
 */
const props = withDefaults(defineProps<{ text: string; label?: string; test?: string }>(), { label: 'this field', test: 'info-tip' });

const open = ref(false);
const root = ref<HTMLElement | null>(null);
const button = ref<HTMLButtonElement | null>(null);
const popId = `infotip-${useId()}`;
let releaseEscape: (() => void) | null = null;

function onOutside(e: Event) {
  if (root.value && e.target instanceof Node && !root.value.contains(e.target)) hide(false);
}
function show() {
  if (open.value) return;
  open.value = true;
  releaseEscape = pushEscape(() => hide(true));
  document.addEventListener('mousedown', onOutside, true);
}
function hide(refocus: boolean) {
  if (!open.value) return;
  open.value = false;
  releaseEscape?.(); releaseEscape = null;
  document.removeEventListener('mousedown', onOutside, true);
  if (refocus) button.value?.focus();
}
function toggle() { if (open.value) hide(false); else show(); }
onBeforeUnmount(() => hide(false));
</script>

<template>
  <span ref="root" class="infotip">
    <button ref="button" type="button" class="infotip-btn" :aria-label="`About ${props.label}`" :aria-expanded="open" :aria-controls="popId"
      :data-test="props.test" @click.stop.prevent="toggle" @keydown.enter.stop.prevent="toggle">i</button>
    <span v-if="open" :id="popId" class="infotip-pop" role="note" :data-test="`${props.test}-text`">{{ props.text }}</span>
  </span>
</template>

<style scoped>
.infotip { position: relative; display: inline-flex; align-items: center; vertical-align: middle; }
.infotip-btn {
  width: 16px; height: 16px; min-width: 16px; padding: 0; border-radius: 50%; border: 1px solid var(--line-strong);
  background: var(--surface); color: var(--muted); font: italic 600 10.5px/1 Georgia, serif; cursor: pointer;
  display: inline-flex; align-items: center; justify-content: center;
}
.infotip-btn:hover, .infotip-btn[aria-expanded="true"] { color: var(--accent); border-color: var(--accent); }
.infotip-btn:focus-visible { outline: 2px solid var(--focus); outline-offset: 1px; }
.infotip-pop {
  position: absolute; top: calc(100% + 6px); left: -6px; z-index: 30; width: max-content; max-width: min(300px, 70vw);
  padding: 7px 10px; border: 1px solid var(--line); border-radius: 6px; background: var(--surface); color: var(--ink);
  font-size: 12px; font-weight: 400; line-height: 1.4; white-space: normal; box-shadow: 0 4px 14px var(--shadow-menu);
}
</style>
