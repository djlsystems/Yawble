<script setup lang="ts">
import { needYouSummary, needYouWord, spaced, type NeedYouItem, type NeedYouKind } from './model';
import { Palette } from './palette';

/**
 * The You node's breakdown: what waits for the person (the same list as the header's count), hovered on a desktop,
 * tapped on a phone (open: then it takes clicks and offers Open Needs you). place: where it sits beside the node.
 */
defineProps<{ items: NeedYouItem[]; open: boolean; place: Record<string, string> }>();
defineEmits<{ openNeedsYou: [] }>();

const YouTipLines = 10;
const NeedYouLook: Record<NeedYouKind, 'decision' | 'blocked' | 'fail'> = { question: 'decision', network: 'decision', tool: 'decision', folder: 'decision', blocked: 'blocked', failed: 'fail' };
</script>

<template>
  <div class="you-tip" :class="{ open }" :style="place" data-test="monitor-you-tip"
    :role="open ? 'dialog' : undefined" :aria-label="open ? 'What needs you' : undefined">
    <strong data-test="monitor-you-summary">{{ needYouSummary(items) }}</strong>
    <span v-for="i in items.slice(0, YouTipLines)" :key="i.id" class="you-line" data-test="monitor-you-item" :data-kind="i.kind">
      <b :style="{ color: Palette[NeedYouLook[i.kind]] }">{{ needYouWord(i.kind) }}</b>
      {{ i.team }} / {{ i.member ? spaced(i.member) : 'the team' }}<span v-if="i.label" class="dim"> · {{ i.label }}</span>
    </span>
    <span v-if="items.length > YouTipLines" class="dim">+{{ items.length - YouTipLines }} more</span>
    <button v-if="open" type="button" class="ctl" data-test="monitor-you-open" @click="$emit('openNeedsYou')">Open Needs you</button>
    <span v-else class="dim">click to open Needs you</span>
  </div>
</template>

<style scoped>
.you-tip { position: absolute; transform: translateY(-50%); max-width: min(22rem, calc(100% - 80px)); pointer-events: none; display: flex; flex-direction: column; gap: 3px;
  background: rgba(12, 19, 34, .96); border: 1px solid #334155; border-radius: 8px; padding: 8px 10px; font-size: 12px; z-index: 3; }
.you-tip.open { pointer-events: auto; }
.you-tip .you-line { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.ctl { background: rgba(12, 19, 34, .85); color: #e2e8f0; border: 1px solid #1e293b; border-radius: 6px; padding: 3px 10px; font-size: 12px; }
.ctl:hover:not(:disabled) { border-color: #38bdf8; }
.you-tip .ctl { align-self: flex-start; margin-top: 4px; }
.dim { color: #94a3b8; }
</style>
