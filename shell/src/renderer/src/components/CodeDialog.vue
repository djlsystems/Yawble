<script setup lang="ts">
import { CodeBrowser, type CodeBrowserApi } from '@yawble/code-browser';
import type { YawbleApi } from '../../../shared/ipc';
import type { CoreMethod } from '../../../shared/methods';
import { callByName, resolveApi } from '../api';
import { renderMarkdown } from '../markdown';
import { closeCode, codeTarget } from '../codeDialog';
import { displayName } from '../faces/faces';
import Modal from './Modal.vue';
import LoadingNote from './LoadingNote.vue';
import BusyLabel from './BusyLabel.vue';

// The Code dialog: the read-only browser of a member's clone, from the code-browser package. Mounted
// once; codeTarget says whose code it shows, and a new target replaces the dialog (its key), so only one is ever
// open. Escape and the backdrop close it (Modal). Markdown renders with the app's markdown-it (html disabled).
const props = defineProps<{ api?: YawbleApi }>();
const api = resolveApi(props.api);
// The package calls the code.* methods by name and reads the answers as its own shapes, so it gets the by-name call.
// It may call only the code.* names below (each checked against the method map by the typecheck); every other name is
// refused here and never reaches the core. The list is local so the window does not load the map itself.
const CODE_METHODS: readonly CoreMethod[] = ['code.open', 'code.list', 'code.read', 'code.download', 'code.close'];
const isCodeMethod = (method: string): method is CoreMethod => CODE_METHODS.some((m) => m === method);
const browserApi: CodeBrowserApi = {
  call: (method, params) => isCodeMethod(method)
    ? callByName(api, method, params)
    : Promise.reject(new Error(`Unknown method: ${method}`)),
  onEvent: (listener) => api.onEvent(listener),
};
</script>

<template>
  <Modal v-if="codeTarget" :key="`${codeTarget.team}/${codeTarget.member}`" :title="`${displayName(codeTarget.member)} · code`" wide @close="closeCode">
    <div data-test="code-dialog" :data-member="codeTarget.member">
      <CodeBrowser :api="browserApi" :team="codeTarget.team" :member="codeTarget.member" :render-markdown="renderMarkdown" :loading-note="LoadingNote" :busy-label="BusyLabel" />
    </div>
  </Modal>
</template>
