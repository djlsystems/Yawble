<script setup lang="ts">
import { ref } from 'vue';
import type { IntegrationAlias } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';
import { aliasName, kindOfAlias, writtenAlias } from '../aliases';
import { confirmDialog } from '../confirm';
import BusyLabel from './BusyLabel.vue';

// One line for a name that a team's scripts read as another entry's after a move: "Team X reads 'Twilio' as 'Twilio 2'",
// or, when that entry is gone, "'Twilio' was removed; scripts of team X that use it stop with an error". "Stop doing this"
// is only at the computer's own window: it says what changes, asks once, and sends "<kind>:<alias>". A refusal stands under
// the line; after it worked the page reads the lines again. A name that is read so only with its kind is shown with it
// ('email:Twilio'), since the plain one means another entry. Names are text, never markup.
const props = defineProps<{ api: YawbleApi; row: IntegrationAlias; showKind?: boolean }>();
const emit = defineEmits<{ changed: [] }>();

const busy = ref(false);
const failure = ref('');

async function stop() {
  if (busy.value) return;
  const r = props.row;
  const looks = r.kindOnly === true
    ? `that say '${writtenAlias(r)}' look for ${r.kind === 'email' ? 'a mailbox' : 'an API'} that really has the name '${r.alias}'.`
    : `look for an entry that really has the name '${r.alias}'.`;
  const ok = await confirmDialog({
    message: `From then on the scripts of team ${r.team} ${looks}${r.removed ? ' There is none now, so a script that uses it stops with an error until one is added.' : ` They no longer read it as '${r.name ?? ''}'.`} Stop doing this?`,
    okLabel: 'Stop doing this',
  });
  if (!ok) return;
  busy.value = true;
  failure.value = '';
  try {
    await props.api.call('integrations.aliasRemove', { name: aliasName(r), teamId: r.teamId });
    emit('changed');
  } catch (e) {
    failure.value = errorText(e);
  } finally {
    busy.value = false;
  }
}
</script>

<template>
  <div class="alias" data-test="alias-line" :data-kind="row.kind">
    <p class="words" data-test="alias-words">
      <template v-if="row.removed">'<bdi>{{ writtenAlias(row) }}</bdi>' was removed; scripts of team <bdi>{{ row.team }}</bdi> that use it stop with an error</template>
      <template v-else>Team <bdi>{{ row.team }}</bdi> reads '<bdi>{{ writtenAlias(row) }}</bdi>' as '<bdi>{{ row.name }}</bdi>'</template>
      <span v-if="showKind" class="muted" data-test="alias-kind"> ({{ kindOfAlias(row.kind) }})</span>
    </p>
    <button v-if="!api.remote" type="button" class="act" data-test="alias-stop" :disabled="busy" :aria-busy="busy" @click="stop"><BusyLabel :busy="busy" text="Stopping…">Stop doing this</BusyLabel></button>
    <p v-if="failure" class="error" role="alert" data-test="alias-error">{{ failure }}</p>
  </div>
</template>

<style scoped>
.alias { display: flex; flex-wrap: wrap; align-items: center; gap: 4px 12px; min-width: 0; font-size: 12px; }
.alias p { margin: 0; }
.words { flex: 1 1 200px; min-width: 0; overflow-wrap: anywhere; }
.muted { color: var(--muted); }
.error { flex: 1 1 100%; color: var(--bad); overflow-wrap: anywhere; }
.act { min-height: 44px; min-width: 44px; }
</style>
