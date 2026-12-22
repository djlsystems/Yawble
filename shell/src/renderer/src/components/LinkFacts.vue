<script setup lang="ts">
import { computed } from 'vue';
import { linkTypeWords } from '../linkChoices';
import type { LinkEntry } from '../../../shared/coreTypes';

/**
 * What a team file says about one Connection or integration: the import's and the Ready box's row (LinkChoiceRow) and the
 * export dialog's descriptions. All of it is plain text, each piece in a <bdi> so it cannot reorder what is around it.
 * full: also what its sign-in asks for, its scopes and the team's allow rules. nameId: the id of the line with the name.
 */
const props = defineProps<{ entry: LinkEntry; full?: boolean; nameId?: string }>();

// An integration with no sign-in at all has no account to speak of.
const signsIn = computed(() => props.entry.type === 'connection' || !!props.entry.connection || props.entry.fields.length > 0);

const HIDDEN_WORDS: Record<string, string> = { address: 'the address', args: 'the arguments', account: 'the account', note: 'the note', label: 'a field label' };
const hiddenLine = computed(() => props.entry.hidden.map((h) => (Object.hasOwn(HIDDEN_WORDS, h) ? HIDDEN_WORDS[h] : h)).join(', '));
</script>

<template>
  <div :id="nameId"><span class="muted">{{ linkTypeWords(entry.type) }}:</span> <b><bdi data-test="link-name">{{ entry.name }}</bdi></b></div>
  <div class="small" data-test="link-service"><span class="muted">Service:</span> <bdi v-if="entry.service">{{ entry.service }}</bdi><template v-else>not known</template></div>
  <div v-if="entry.account || signsIn" class="small" data-test="link-account"><span class="muted">Account:</span> <bdi v-if="entry.account">{{ entry.account }}</bdi><template v-else>not known</template></div>
  <div v-if="entry.connection" class="small" data-test="link-connection"><span class="muted">Uses the Connection:</span> <bdi>{{ entry.connection }}</bdi></div>
  <div v-if="entry.neededBy.length" class="small" data-test="link-needed-by"><span class="muted">Needed by:</span> <bdi>{{ entry.neededBy.join(', ') }}</bdi></div>
  <div v-if="entry.note" class="small" data-test="link-note"><span class="muted">Note in the file:</span> <bdi>{{ entry.note }}</bdi></div>
  <div v-if="hiddenLine" class="small" data-test="link-hidden"><span class="muted">Left out of the file as a possible secret:</span> <bdi>{{ hiddenLine }}</bdi></div>
  <template v-if="full">
    <div v-if="entry.fields.length" class="small" data-test="link-fields"><span class="muted">Its sign-in asks for:</span> <bdi>{{ entry.fields.map((f) => f.label || f.key).join(', ') }}</bdi></div>
    <div v-if="entry.scopes.length" class="small" data-test="link-scopes"><span class="muted">Scopes:</span> <bdi>{{ entry.scopes.join(', ') }}</bdi></div>
    <div v-if="entry.rules.length" class="small" data-test="link-rules"><span class="muted">The team may do without asking:</span> <template v-for="(r, i) in entry.rules" :key="i">{{ i ? ', ' : '' }}<code><bdi>{{ r }}</bdi></code></template></div>
  </template>
</template>

<style scoped>
div { min-width: 0; overflow-wrap: anywhere; }
.small { font-size: 12px; }
.muted { color: var(--muted); }
</style>
