<script setup lang="ts">
import { computed, useId } from 'vue';
import { hasChoice, linkTypeWords, type LinkPick } from '../linkChoices';
import type { ImportLink, LinkCandidate } from '../../../shared/coreTypes';

/**
 * One Connection or integration a team file uses, and what to link it to here: one of the candidates the core found, or
 * Later. Used by the import's "Connect this team" step and the "Ready on this computer" box (which puts its Link button in
 * the slot). Everything the file says is shown as plain text, each piece in a <bdi> so it cannot reorder what is around it.
 */
const props = defineProps<{ link: ImportLink; pick: LinkPick; disabled?: boolean }>();
const emit = defineEmits<{ pick: [pick: LinkPick] }>();

const group = `link-choice-${useId()}`;
const choice = computed(() => hasChoice(props.link));
const missing = computed(() => !choice.value && !['ready', 'viaIntegration'].includes(props.link.state));
// An integration with no sign-in at all has no account to speak of.
const signsIn = computed(() => props.link.type === 'connection' || !!props.link.connection || props.link.fields.length > 0);

const HIDDEN_WORDS: Record<string, string> = { address: 'the address', args: 'the arguments', account: 'the account', note: 'the note', label: 'a field label' };
const hiddenLine = computed(() => props.link.hidden.map((h) => (Object.hasOwn(HIDDEN_WORDS, h) ? HIDDEN_WORDS[h] : h)).join(', '));

function matchWords(c: LinkCandidate): string {
  switch (c.match) {
    case 'otherAccount': return 'another account';
    case 'unconfirmed': return 'the account could not be confirmed';
    case 'nameOnly': return 'only the name is the same';
    default: return '';
  }
}
/** Later unticks the rules: they belong to a link. */
const choose = (targetId: number | null) => emit('pick', { targetId, withRules: targetId !== null && props.pick.withRules });
const setRules = (e: Event) => emit('pick', { targetId: props.pick.targetId, withRules: (e.target as HTMLInputElement).checked });
</script>

<template>
  <div class="link-row" role="group" :aria-labelledby="`${group}-name`" data-test="link-row" :data-state="link.state">
    <div :id="`${group}-name`"><span class="muted">{{ linkTypeWords(link.type) }}:</span> <b><bdi data-test="link-name">{{ link.name }}</bdi></b></div>
    <div class="small" data-test="link-service"><span class="muted">Service:</span> <bdi v-if="link.service">{{ link.service }}</bdi><template v-else>not known</template></div>
    <div v-if="link.account || signsIn" class="small" data-test="link-account"><span class="muted">Account:</span> <bdi v-if="link.account">{{ link.account }}</bdi><template v-else>not known</template></div>
    <div v-if="link.connection" class="small" data-test="link-connection"><span class="muted">Uses the Connection:</span> <bdi>{{ link.connection }}</bdi></div>
    <div v-if="link.neededBy.length" class="small" data-test="link-needed-by"><span class="muted">Needed by:</span> <bdi>{{ link.neededBy.join(', ') }}</bdi></div>
    <div v-if="link.note" class="small" data-test="link-note"><span class="muted">Note in the file:</span> <bdi>{{ link.note }}</bdi></div>
    <div v-if="hiddenLine" class="small" data-test="link-hidden"><span class="muted">Left out of the file as a possible secret:</span> <bdi>{{ hiddenLine }}</bdi></div>
    <div v-if="link.differs" class="small warn" data-test="link-differs"><bdi>{{ link.differs }}</bdi></div>

    <p v-if="link.state === 'ready'" class="small" data-test="link-ready">Nothing to do: the team can already use this service and account here.</p>
    <p v-else-if="link.state === 'viaIntegration'" class="small" data-test="link-via">Nothing to choose: the integration that uses it brings its own Connection on this computer.</p>
    <template v-else-if="missing">
      <p class="small warn" data-test="link-missing">Not on this computer. Set it up in Settings &gt; Integrations, then link it.</p>
      <div v-if="link.fields.length" class="small" data-test="link-fields"><span class="muted">Its sign-in asks for:</span> <bdi>{{ link.fields.map((f) => f.label || f.key).join(', ') }}</bdi></div>
      <div v-if="link.scopes.length" class="small" data-test="link-scopes"><span class="muted">Scopes:</span> <bdi>{{ link.scopes.join(', ') }}</bdi></div>
    </template>
    <fieldset v-if="choice" :disabled="disabled">
      <legend class="small">{{ link.state === 'checkByName' ? 'The file gives only a name: check that this is the same service.' : 'Link it to:' }}</legend>
      <label v-for="c in link.candidates" :key="c.id" class="option" data-test="link-option">
        <input type="radio" :name="group" :checked="pick.targetId === c.id" :data-id="c.id" @change="choose(c.id)" />
        <span class="text">
          <bdi>{{ c.name }}</bdi>
          <span class="small muted"><template v-if="c.service"> · <bdi>{{ c.service }}</bdi></template><template v-if="c.account"> · <bdi>{{ c.account }}</bdi></template></span>
          <span v-if="matchWords(c)" class="small warn" data-test="link-match"> · {{ matchWords(c) }}</span>
          <span v-if="!c.works" class="small warn" data-test="link-not-working"> · does not work now</span>
        </span>
      </label>
      <label class="option" data-test="link-later">
        <input type="radio" :name="group" :checked="pick.targetId === null" @change="choose(null)" />
        <span class="text">Later</span>
      </label>
      <div v-if="link.rules.length" class="rules" data-test="link-rules">
        <div class="small muted">What the original team could do with it without asking:</div>
        <ul class="small"><li v-for="(r, i) in link.rules" :key="i"><code><bdi>{{ r }}</bdi></code></li></ul>
        <label class="option">
          <input type="checkbox" data-test="link-with-rules" :checked="pick.withRules" :disabled="pick.targetId === null" @change="setRules" />
          <span class="text">Allow the same for this team</span>
        </label>
      </div>
    </fieldset>
    <slot />
  </div>
</template>

<style scoped>
.link-row { display: flex; flex-direction: column; gap: 2px; min-width: 0; font-size: 12.5px; overflow-wrap: anywhere; }
.small { font-size: 12px; }
p { margin: 0; }
.muted { color: var(--muted); }
.warn { color: var(--warn); }
fieldset { border: 0; margin: 4px 0 0; padding: 0; min-width: 0; display: flex; flex-direction: column; gap: 4px; }
legend { padding: 0; margin-bottom: 4px; }
.option { display: flex; gap: 8px; align-items: flex-start; }
.option input { flex: none; margin: 2px 0 0; }
.text { flex: 1; min-width: 0; }
.rules { margin-top: 4px; }
.rules ul { margin: 2px 0 4px; padding-left: 18px; }
</style>
