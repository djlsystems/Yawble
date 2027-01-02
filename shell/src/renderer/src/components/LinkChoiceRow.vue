<script setup lang="ts">
import { computed, useId } from 'vue';
import { hasChoice, type LinkPick } from '../linkChoices';
import type { ImportLink, LinkCandidate } from '../../../shared/coreTypes';
import LinkFacts from './LinkFacts.vue';
import { canSetUp, isOpen, setupOf } from '../setupEntry';
import { readOnly } from '../remoteAccess';

/**
 * One Connection or integration a team file uses, and what to link it to here: one of the candidates the core found, or
 * Later. Used by the import's "Connect this team" step and the "Ready on this computer" box (which puts its Link button in
 * the slot). Everything the file says is shown as plain text, each piece in a <bdi> so it cannot reorder what is around it.
 * missingSaid: what is around the row already says that this is not on this computer and what to do about it.
 */
const props = defineProps<{
  link: ImportLink; pick: LinkPick; disabled?: boolean; missingSaid?: boolean;
  /** The id of something set up here that is not one of the file's matches: no allow rules go to it. */
  setUpId?: number | null;
}>();
const emit = defineEmits<{ pick: [pick: LinkPick]; setUp: [] }>();

const group = `link-choice-${useId()}`;
const choice = computed(() => hasChoice(props.link));
const missing = computed(() => !choice.value && !['ready', 'viaIntegration'].includes(props.link.state));
// "Set up" walks the person through making it (a read-only viewer can make nothing).
const offer = computed(() => !readOnly.value && canSetUp(props.link));
const blocked = computed(() => (!readOnly.value && isOpen(props.link) ? setupOf(props.link)?.blocked ?? null : null));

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
    <LinkFacts :entry="link" :name-id="`${group}-name`" />
    <div v-if="link.differs" class="small warn" data-test="link-differs"><bdi>{{ link.differs }}</bdi></div>

    <p v-if="link.state === 'ready'" class="small" data-test="link-ready">Nothing to do: {{ link.type === 'cli' ? 'this command is on for every team here.' : 'the team can already use this service and account here.' }}</p>
    <p v-else-if="link.state === 'viaIntegration'" class="small" data-test="link-via">Nothing to choose: the integration that uses it brings its own Connection on this computer.</p>
    <template v-else-if="missing">
      <p v-if="!missingSaid && offer" class="small warn" data-test="link-missing">Not on this computer.</p>
      <p v-else-if="!missingSaid" class="small warn" data-test="link-missing">Not on this computer. Set it up in Settings &gt; Integrations, then link it.</p>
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
          <input type="checkbox" data-test="link-with-rules" :checked="pick.withRules" :disabled="pick.targetId === null || pick.targetId === setUpId" @change="setRules" />
          <span class="text">Allow the same for this team</span>
        </label>
      </div>
    </fieldset>
    <p v-if="blocked" class="small warn" data-test="link-setup-blocked">Nothing is filled in from the file: <bdi>{{ blocked }}</bdi>. Add it yourself in Settings &gt; Integrations, then link it.</p>
    <button v-if="offer" type="button" class="set-up" data-test="link-set-up" :disabled="disabled" :aria-label="`Set up ${link.name}`" @click="emit('setUp')">Set up</button>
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
.set-up { align-self: flex-start; margin-top: 4px; }
.rules { margin-top: 4px; }
.rules ul { margin: 2px 0 4px; padding-left: 18px; }
</style>
