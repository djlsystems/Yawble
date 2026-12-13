<script setup lang="ts">
import { onMounted, ref } from 'vue';
import type { TeamKeyInfo } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText } from '../api';

// The one-time line above every view after the update that gave each team a key: the keys it gave, a link to change
// them (Settings > Teams) and Dismiss. Dismissed, it never comes back (teams.dismissKeyNotice). Read once, when the
// window opens; an older core, or nothing to tell: no line.
const props = defineProps<{ api: YawbleApi }>();
const emit = defineEmits<{ open: [] }>();

const teams = ref<TeamKeyInfo[]>([]);
const error = ref<string | null>(null);
const dismissing = ref(false);

onMounted(async () => {
  try { teams.value = (await props.api.call('teams.keyNotice')).teams ?? []; } catch { teams.value = []; }
});

async function dismiss() {
  if (dismissing.value) return;
  dismissing.value = true;
  error.value = null;
  try {
    await props.api.call('teams.dismissKeyNotice');
    teams.value = [];
  } catch (e) {
    error.value = errorText(e);
  } finally {
    dismissing.value = false;
  }
}
</script>

<template>
  <p v-if="teams.length" class="banner team-key-notice" data-test="team-key-notice" role="status">
    <span>Each team now has a short key:
      <template v-for="(t, i) in teams" :key="t.teamId"><span class="pair" :data-test="`team-key-notice-${t.teamId}`">{{ t.name }} <code>{{ t.key }}</code></span><template v-if="i < teams.length - 1">, </template></template>.
      <span v-if="error" class="error" data-test="team-key-notice-error"> {{ error }}</span>
    </span>
    <button type="button" data-test="team-key-notice-open" @click="emit('open')">Change keys</button>
    <button type="button" data-test="team-key-notice-dismiss" :disabled="dismissing" @click="dismiss">Dismiss</button>
  </p>
</template>

<style scoped>
.banner { padding: 6px 18px; margin: 0; }
.team-key-notice { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; border-left: 3px solid var(--accent); background: var(--info-bg); }
.team-key-notice > span { flex: 1 1 auto; min-width: 0; }
.pair { white-space: nowrap; }
.error { color: var(--bad); }
</style>
