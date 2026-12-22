<script setup lang="ts">
import { readyKindWords } from '../readiness';
import type { ReadyItem } from '../../../shared/coreTypes';

/**
 * The team's "Ready on this computer" checklist (teams.readyChecklist): after an import or a move, what still fails here,
 * each with its fix. Each item goes once it is done; with none left the list is not shown. The team can work meanwhile.
 */
defineProps<{ items: ReadyItem[] }>();
</script>

<template>
  <section v-if="items.length" class="ready" role="region" aria-label="Ready on this computer" data-test="ready-checklist">
    <p class="title"><strong>Ready on this computer</strong> <span class="muted small">{{ items.length === 1 ? '1 thing' : `${items.length} things` }} to do</span></p>
    <p class="small muted" data-test="ready-intro">This team was imported or moved here. It can work now; what is listed here fails until you fix it.</p>
    <ul>
      <li v-for="(it, i) in items" :key="`${it.kind}:${it.name}:${i}`" data-test="ready-item" :data-kind="it.kind">
        <span class="muted">{{ readyKindWords(it.kind) }}:</span> <b data-test="ready-name">{{ it.name }}</b>
        <div class="small" data-test="ready-fails"><span class="warn">Fails until done:</span> {{ it.fails }}</div>
        <div class="small" data-test="ready-fix"><span class="muted">Fix:</span> {{ it.fix }}</div>
      </li>
    </ul>
  </section>
</template>

<style scoped>
.ready { border: 1px solid var(--line); border-left: 3px solid var(--warn); border-radius: 8px; padding: 6px 12px; margin: 8px 0; background: var(--surface); }
.title { margin: 2px 0; font-size: 13px; }
ul { margin: 4px 0; padding-left: 18px; font-size: 12.5px; }
li { margin: 4px 0; overflow-wrap: anywhere; }
.small { font-size: 12px; margin: 1px 0; }
.muted { color: var(--muted); }
.warn { color: var(--warn); }
</style>
