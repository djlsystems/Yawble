<script setup lang="ts">
import { computed } from 'vue';
import type { CloudGroup } from '../../../shared/coreTypes';
import { cloudBlocked } from '../cloudAllows';

/** The one line a remote view shows where something needs a Cloud Link group that is off; nothing otherwise. */
const props = defineProps<{ api: { remote?: boolean }; group: CloudGroup }>();
const line = computed(() => cloudBlocked(props.api, props.group));
</script>

<template>
  <p v-if="line" class="small hint only-on-computer" data-test="only-on-computer" :data-group="group">{{ line }}</p>
</template>
