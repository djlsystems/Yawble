<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import type { SecretsManifest, TeamUid } from '../../../shared/coreTypes';
import { TEAM_SECRETS_MANIFEST } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { resolveApi } from '../api';
import LoadingNote from './LoadingNote.vue';

/**
 * Team settings > Environment > Secrets this team uses (teams.secretsManifest): read-only, names only. The team's variable
 * names, the Connections its integrations reach (with the names of their fields, a secret one marked) and the agent
 * programs its members use. No value is shown or fetched. An older core without it: nothing is shown.
 */
const props = defineProps<{ teamId: TeamUid; api?: YawbleApi }>();
const api = resolveApi(props.api);

const manifest = ref<SecretsManifest | null>(null);
const ready = ref(false);

const empty = computed(() => !!manifest.value && !manifest.value.env.length && !manifest.value.connections.length && !manifest.value.agentClis.length);

onMounted(async () => {
  try { manifest.value = await api.call(TEAM_SECRETS_MANIFEST, { teamId: props.teamId }); } catch { manifest.value = null; }
  ready.value = true;
});
</script>

<template>
  <div v-if="!ready || manifest" class="team-secrets" data-test="team-secrets">
    <h4>Secrets this team uses</h4>
    <LoadingNote v-if="!ready" text="Loading…" />
    <template v-else-if="manifest">
      <p class="muted small">Only names are listed, never a value. Moving or importing the team means entering each of them again on the other computer.</p>
      <p v-if="empty" class="muted small" data-test="team-secrets-empty">This team uses no variables, Connections or agent programs.</p>
      <div v-if="manifest.env.length" data-test="team-secrets-env">
        <strong class="small">Variables</strong>
        <ul class="list">
          <li v-for="n in manifest.env" :key="n" class="mono" data-test="team-secrets-var">{{ n }}</li>
        </ul>
      </div>
      <div v-if="manifest.connections.length" data-test="team-secrets-connections">
        <strong class="small">Connections</strong>
        <ul class="list">
          <li v-for="c in manifest.connections" :key="c.uid ?? c.name" data-test="team-secrets-connection" :data-uid="c.uid ?? ''">
            {{ c.name }} <span class="tag">{{ c.kind }}</span>
            <span v-if="c.fields.length" class="muted small">
              ·
              <span v-for="(f, i) in c.fields" :key="f.key" class="mono" :data-secret="f.secret">{{ f.key }}{{ f.secret ? ' (secret)' : '' }}{{ i < c.fields.length - 1 ? ', ' : '' }}</span>
            </span>
          </li>
        </ul>
      </div>
      <div v-if="manifest.agentClis.length" data-test="team-secrets-clis">
        <strong class="small">Agent programs</strong>
        <ul class="list">
          <li v-for="n in manifest.agentClis" :key="n" class="mono" data-test="team-secrets-cli">{{ n }}</li>
        </ul>
      </div>
    </template>
  </div>
</template>

<style scoped>
.team-secrets { display: flex; flex-direction: column; gap: 6px; border-top: 1px solid var(--line-soft); padding-top: 8px; }
.team-secrets h4 { margin: 0; font-size: 14px; }
.team-secrets p { margin: 0; overflow-wrap: anywhere; }
.list { list-style: none; margin: 0; padding: 0; }
.list li { padding: 2px 0; overflow-wrap: anywhere; }
.mono { font-family: ui-monospace, Consolas, monospace; }
.tag { font-size: 11px; font-weight: 600; color: var(--ink-soft); border: 1px solid var(--line); border-radius: 10px; padding: 0 6px; white-space: nowrap; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
</style>
