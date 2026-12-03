<script setup lang="ts">
import { ref, watch } from 'vue';
import type { RepoProviderInfo, RepoPullRequests } from '../../../shared/coreTypes';

// Team settings > Repositories, one writable repository's pull requests: whether the app opens one after a finished
// deliverable (auto, also when the core sends nothing) or never (the team merges into the base itself). A change is
// handed to the dialog at once, which saves it with teams.setRepoPullRequests and reads teams.repos again; a new
// answer (saved or not) sets the select back to what the core holds.
const props = defineProps<{ info: RepoProviderInfo; baseBranch?: string | null; testId: string; busy: boolean }>();
const emit = defineEmits<{ save: [RepoPullRequests] }>();

const value = ref<RepoPullRequests>('auto');
const reset = () => { value.value = props.info.pullRequests === 'never' ? 'never' : 'auto'; };
reset();
watch(() => [props.info, props.info.pullRequests], reset);

function changed() {
  if (value.value !== (props.info.pullRequests === 'never' ? 'never' : 'auto')) emit('save', value.value);
}
</script>

<template>
  <div class="pull-requests">
    <label>Pull requests
      <select v-model="value" :data-test="`${testId}-pull-requests`" :disabled="busy" @change="changed">
        <option value="auto">Open automatically after a finished deliverable</option>
        <option value="never">Never (the team merges into {{ baseBranch || 'the base branch' }} directly)</option>
      </select>
    </label>
  </div>
</template>

<style scoped>
.pull-requests { margin-top: 6px; padding-top: 6px; border-top: 1px solid var(--line-soft); }
label { display: flex; flex-direction: column; gap: 4px; }
label select { font: inherit; padding: 5px 8px; border: 1px solid var(--line); border-radius: 6px; max-width: 100%; }
</style>
