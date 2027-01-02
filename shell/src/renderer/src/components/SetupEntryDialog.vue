<script setup lang="ts">
import { computed, nextTick, onMounted, ref, type Component } from 'vue';
import BusyLabel from './BusyLabel.vue';
import Modal from './Modal.vue';
import SetupApiStep from './SetupApiStep.vue';
import SetupCliStep from './SetupCliStep.vue';
import SetupConnectionStep from './SetupConnectionStep.vue';
import SetupMcpStep from './SetupMcpStep.vue';
import { errorText, resolveApi } from '../api';
import { linkTypeWords } from '../linkChoices';
import { asCandidate, asConfirmed, confirmable, keyGuide, missingParts, RULES_NOT_SAME, sameService, serviceFields, setupStepOf, type RulesOffer, type SetupDone, type SetupMade, type SetupStepKind } from '../setupEntry';
import type { ImportLink, LinkCandidate } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';

/**
 * The guided setup of one Connection or integration of a team file: what it is, check the service, then the type's own step
 * (see setupEntry.ts for how one plugs in), and what was linked. `linkIt` is the caller's: the import makes the choice its
 * row's, the Ready box links at once. closed's `left` is true when something was saved but not linked.
 */
const props = defineProps<{
  api?: YawbleApi; link: ImportLink;
  /** withRules: the person ticked the file's allowed actions (only after offerRules said 'offer'). A note is shown at the end. */
  linkIt: (target: LinkCandidate, confirmedService: string, withRules: boolean) => Promise<string | void> | void;
  /** Where the link is made at once: whether the file's allowed actions can go with it. Absent: they are ticked on the row. */
  offerRules?: (target: LinkCandidate) => Promise<RulesOffer>;
  /** The words of step 6. */
  linkedText: string;
  /** Another entry that can be set up, offered by step 6. */
  next?: ImportLink | null;
}>();
const emit = defineEmits<{ close: [left: boolean]; next: [link: ImportLink] }>();
const api = resolveApi(props.api);

const STEPS: Record<SetupStepKind, Component> = { connection: SetupConnectionStep, cli: SetupCliStep, mcp: SetupMcpStep, api: SetupApiStep };
const kind = setupStepOf(props.link);
const step = kind ? STEPS[kind] : null;

const fields = ref(serviceFields(props.link));
const confirmed = ref(false);
const service = computed(() => Object.fromEntries(fields.value.map((f) => [f.key, f.value.trim()])));
const made = ref<SetupMade | null>(null);
/** The type's step is running a call, and the frame linking what it made: nothing closes the dialog meanwhile. */
const stepBusy = ref(false);
const linking = ref(false);
const busy = computed(() => stepBusy.value || linking.value);
const done = ref<SetupDone | null>(null);
const linked = ref<LinkCandidate | null>(null);
const failure = ref('');
const body = ref<HTMLElement | null>(null);

const guide = keyGuide(props.link);
const unknownService = !serviceFields(props.link).some((f) => f.value);
const accountNote = props.link.setup?.uses?.note ?? '';
const missing = missingParts(props.link);
// Its one-line field cuts a long one, so what the file says is written out in full; the service's own address already is.
const docsFromFile = serviceFields(props.link).find((f) => f.key === 'docsUrl')?.value.trim() ?? '';
const docsShown = docsFromFile === props.link.service.trim() ? '' : docsFromFile;
const asked = computed(() => props.link.fields.map((f) => f.label || f.key).join(', '));
const focusFirst = () => { body.value?.querySelector<HTMLElement>('[data-focus] input, [data-focus] button')?.focus(); };
// on opening, the first field is the service's, when there is one
onMounted(() => {
  const field = body.value?.querySelector<HTMLElement>('[data-test=setup-service] input');
  if (field) field.focus(); else focusFirst();
});

/** Any edit of the service takes the confirmation away, and with it the step and what was typed into it. */
function edited() { confirmed.value = false; }
async function confirm() {
  if (!confirmable(fields.value)) return;
  // what is confirmed is what is shown: a server without a port shows the one it gets, empty argument lines go
  for (const f of fields.value) f.value = asConfirmed(f.key, f.value);
  confirmed.value = true;
  await nextTick();
  focusFirst();
}

/** The file's allowed actions are offered here, before the link: unticked. */
const offered = ref(false);
const withRules = ref(false);
/** What the end says about the allowed actions. */
const note = ref('');

async function linkDone() {
  const d = done.value;
  if (!d || linking.value) return;
  linking.value = true;
  failure.value = '';
  try {
    const target = asCandidate(await api.call('integrations.linkTarget', { type: d.type, id: d.id }));
    let notSame = false;
    if (!offered.value && props.offerRules) {
      const offer = await props.offerRules(target);
      if (offer === 'offer') { offered.value = true; return; }
      notSame = offer === 'notSame';
    }
    const said = await props.linkIt(target, target.service, offered.value && withRules.value);
    note.value = notSame ? RULES_NOT_SAME : said || '';
    linked.value = target;
  } catch (e) {
    failure.value = errorText(e);
  } finally { linking.value = false; }
}
/** What is saved that is not what the person confirmed: nothing is linked until they say so. */
const differs = computed(() => {
  const saved = done.value?.saved;
  return saved ? fields.value.filter((f) => !sameService(f.key, f.value, saved[f.key] ?? '')).map((f) => ({ ...f, saved: saved[f.key] ?? '' })) : [];
});
function finished(d: SetupDone) { done.value = d; if (!differs.value.length) void linkDone(); }
/** Back to step 2: the confirmation goes, and the step with it; what it saved is edited next time. */
function changeService() { done.value = null; failure.value = ''; offered.value = withRules.value = false; confirmed.value = false; }

function close() {
  if (busy.value) return;
  emit('close', !!made.value && !linked.value);
}
</script>

<template>
  <Modal :title="`Set up ${link.name}`" @close="close">
    <div ref="body" class="setup" data-test="setup-entry">
      <template v-if="linked">
        <p data-test="setup-linked"><bdi>{{ linked.name }}</bdi>: {{ linkedText }}</p>
        <p v-if="done?.tested === 'noTest'" class="small muted" data-test="setup-no-test">There is no test for this. You will see whether it works when the team first uses it.</p>
        <p v-if="done?.tested === 'unproven'" class="small muted" data-test="setup-unproven">The test did not prove that it works. You will see when the team first uses it.</p>
        <p v-if="note" class="small warn lines" data-test="setup-rules-note">{{ note }}</p>
        <p v-if="next" class="small" data-test="setup-next-named">Also not on this computer: <bdi>{{ next.name }}</bdi> ({{ linkTypeWords(next.type) }}).</p>
        <div class="row" data-focus>
          <span class="grow" />
          <button :class="{ primary: !next }" type="button" data-test="setup-done" @click="close">Done</button>
          <button v-if="next" class="primary" type="button" data-test="setup-next" @click="emit('next', next)">Set up the next one</button>
        </div>
      </template>
      <template v-else>
        <section data-test="setup-what">
          <div><span class="muted">{{ linkTypeWords(link.type) }}:</span> <b><bdi>{{ link.name }}</bdi></b></div>
          <div class="small"><span class="muted">For:</span> <bdi v-if="link.service">{{ link.service }}</bdi><template v-else>a service the file does not name</template><template v-if="link.account"> · <bdi>{{ link.account }}</bdi></template></div>
          <div v-if="docsShown" class="small" data-test="setup-docs-from-file"><span class="muted">Documentation address in the file:</span> <bdi>{{ docsShown }}</bdi></div>
          <div v-if="link.neededBy.length" class="small"><span class="muted">Needed by:</span> <bdi>{{ link.neededBy.join(', ') }}</bdi></div>
          <div v-if="asked" class="small"><span class="muted">What to get:</span> <bdi>{{ asked }}</bdi></div>
          <div v-if="link.note" class="note small" data-test="setup-note-from-file"><span class="muted">Note from the file</span><div><bdi>{{ link.note }}</bdi></div></div>
          <div v-if="accountNote" class="note small" data-test="setup-account-note"><span class="muted">Note from the file about its account</span><div><bdi>{{ accountNote }}</bdi></div></div>
          <div v-if="guide" class="small" data-test="setup-guide">{{ guide }}</div>
        </section>
        <section data-test="setup-service">
          <h4>Check the service</h4>
          <p v-if="unknownService" class="small warn" data-test="setup-service-unknown">The file does not say which service this is for. Only go on if you know where this comes from.</p>
          <p v-if="missing.length" class="small warn" data-test="setup-missing-parts">Left out of the file (hidden or cut), so not filled in: {{ missing.join(', ') }}.</p>
          <template v-for="f in fields" :key="f.key">
            <label class="small field">{{ f.label }}
              <!-- The same lines under the text give the box its height and each argument its number: a long one wraps under one number. -->
              <span v-if="f.list" class="args mono" data-test="setup-args-box">
                <textarea v-model="f.value" class="mono" rows="1" spellcheck="false" autocomplete="off" :disabled="busy || !!done" :data-test="`setup-service-${f.key}`" @input="edited" />
                <span class="lines-of" aria-hidden="true"><span v-for="(l, i) in f.value.split('\n')" :key="i" class="line" :data-n="i + 1" data-test="setup-args-line"><span class="ghost">{{ l || ' ' }}</span></span></span>
              </span>
              <input v-else v-model="f.value" class="mono" spellcheck="false" autocomplete="off" :disabled="busy || !!done" :data-test="`setup-service-${f.key}`" @input="edited" />
            </label>
            <template v-if="f.lost && !f.value.trim()">
              <p class="small warn" data-test="setup-args-missing">The arguments are not in the file (hidden or cut), so the program would start without them. Type them above, or say that it takes none.</p>
              <label class="small check"><input v-model="f.none" type="checkbox" :disabled="busy || !!done" data-test="setup-args-none" @change="edited" /> It takes no arguments</label>
            </template>
          </template>
          <p v-if="confirmed" class="small muted" data-test="setup-confirmed">Confirmed.</p>
        </section>
        <div v-if="!confirmed" class="row" data-focus>
          <span class="grow" />
          <button type="button" data-test="setup-cancel" @click="close">Cancel</button>
          <button type="button" class="primary" data-test="setup-confirm" :disabled="!confirmable(fields)" @click="confirm">{{ fields.length ? 'This is right' : 'Go on' }}</button>
        </div>
        <div v-else-if="step" v-show="!done" data-focus data-test="setup-step">
          <component :is="step" :api="api" :link="link" :service="service" :made="made" @made="made = $event" @busy="stepBusy = $event" @done="finished" @close="close" />
        </div>
        <template v-if="done && differs.length">
          <div class="small warn" role="alert" data-test="setup-differs">
            It is saved, but not with the service you confirmed, so it is not linked.
            <div v-for="d in differs" :key="d.key">{{ d.label }}: saved <bdi v-if="d.saved">{{ d.saved }}</bdi><template v-else>nothing</template>, you confirmed <bdi>{{ d.value }}</bdi>.</div>
          </div>
          <div class="row">
            <span class="grow" />
            <button type="button" data-test="setup-cancel" :disabled="linking" @click="close">Close</button>
            <button type="button" data-test="setup-change-service" :disabled="linking" @click="changeService">Change the service</button>
            <button type="button" data-test="setup-link-differs" :disabled="linking" @click="linkDone"><BusyLabel :busy="linking" text="Linking…">Link what is saved</BusyLabel></button>
          </div>
          <p v-if="failure" class="error small" role="alert" data-test="setup-link-failed">It could not be linked: {{ failure }}</p>
        </template>
        <template v-else-if="done">
          <p v-if="linking" class="small" data-test="setup-linking">Linking…</p>
          <p v-if="failure" class="error small" role="alert" data-test="setup-link-failed">It is saved, but could not be linked: {{ failure }}</p>
          <div v-if="offered" class="note small" data-test="setup-rules">
            <div>The original team could do these without asking:</div>
            <ul><li v-for="(r, i) in link.rules" :key="i"><code><bdi>{{ r }}</bdi></code></li></ul>
            <label class="check"><input v-model="withRules" type="checkbox" :disabled="linking" data-test="setup-with-rules" /> Allow the same for this team</label>
          </div>
          <div class="row">
            <span class="grow" />
            <button type="button" data-test="setup-cancel" :disabled="linking" @click="close">Close</button>
            <button type="button" class="primary" data-test="setup-link-again" :disabled="linking" @click="linkDone"><BusyLabel :busy="linking" text="Linking…">Link</BusyLabel></button>
          </div>
        </template>
      </template>
    </div>
  </Modal>
</template>

<style scoped>
.setup { display: flex; flex-direction: column; gap: 10px; min-width: 0; overflow-wrap: anywhere; font-size: 12.5px; }
.setup p, h4 { margin: 0; }
section { display: flex; flex-direction: column; gap: 4px; min-width: 0; }
.row { display: flex; gap: 8px; align-items: center; }
.grow { flex: 1; min-width: 0; }
.field { display: flex; flex-direction: column; gap: 2px; }
/* The arguments: the box grows from 4 lines to 12, then it scrolls, not the textarea in it. Both layers wrap the same.
   The half line says that there is more below, also where no scroll bar shows. */
.args { display: grid; align-items: stretch; max-height: calc(12.5lh + 6px); overflow: hidden auto; line-height: 1.5; border: 1px solid var(--line); border-radius: 5px; }
.args:has(textarea:focus-visible) { outline: 2px solid var(--focus); outline-offset: 1px; }
.args textarea, .lines-of { grid-area: 1 / 1; min-width: 0; margin: 0; padding: 4px 6px 4px 34px; font: inherit; white-space: pre-wrap; overflow-wrap: anywhere; word-break: normal; }
.args textarea { border: 0; border-radius: 0; outline: 0; resize: none; overflow: hidden; }
.lines-of { display: block; min-height: calc(4lh + 8px); pointer-events: none; }
.line { display: block; position: relative; }
.line::before { content: attr(data-n); position: absolute; left: -34px; width: 26px; text-align: right; color: var(--muted); }
.ghost { visibility: hidden; }
/* a phone's fields have 16 px text (styles.css) */
@media (max-width: 759.98px) { .args { font-size: 16px; } }
.check { display: flex; gap: 5px; align-items: center; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.note { padding: 6px 8px; border: 1px solid var(--line); border-radius: 8px; white-space: pre-wrap; }
.note ul { margin: 2px 0 4px; padding-left: 18px; white-space: normal; }
.small { font-size: 12px; }
.lines { white-space: pre-line; }
.muted { color: var(--muted); }
.warn { color: var(--warn); }
.error { color: var(--bad); }
</style>
