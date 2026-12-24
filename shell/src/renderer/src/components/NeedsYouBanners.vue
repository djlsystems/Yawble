<script setup lang="ts">
// The banners above every view for what agents asked of the person: a yawble-companion pairing or request, and the
// hosts, developer tools and folders agents asked for. On the Board its Needs You lane shows the last three instead.
import type { YawbleApi } from '../../../shared/ipc';
import CompanionAsks from './CompanionAsks.vue';
import NetworkAsks from './NetworkAsks.vue';
import ToolAsks from './ToolAsks.vue';
import FolderAsks from './FolderAsks.vue';

defineProps<{ api: YawbleApi; pollMs?: number; onBoard: boolean }>();
</script>

<template>
  <CompanionAsks :api="api" :poll-ms="pollMs" />
  <!-- Hosts agents were refused, waiting for the person (in a remote view too); the Board shows them in its Needs You lane instead. -->
  <NetworkAsks v-if="!onBoard" banner :api="api" :poll-ms="pollMs" />
  <!-- Developer tools agents asked for (request_tool): Install and Not now, for a full viewer in a remote view too; on the Board, its Needs You lane. -->
  <ToolAsks v-if="!onBoard" banner :api="api" :poll-ms="pollMs" />
  <!-- Folders outside a clone agents asked for: Approve / Deny, in a remote view too; on the Board, its Needs You lane. -->
  <FolderAsks v-if="!onBoard" banner :api="api" :poll-ms="pollMs" />
</template>
