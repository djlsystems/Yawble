<script setup lang="ts">
// What a team delete answered that the person must still read: the scripts deleted with it, the ones that stayed and why,
// and what could not be removed. Its own dialog, as the team's card or Settings is gone by then.
import Modal from './Modal.vue';
import { deletedTeam } from '../teamDelete';

const close = () => { deletedTeam.value = null; };
</script>

<template>
  <Modal v-if="deletedTeam" :title="`${deletedTeam.team} was deleted`" @close="close">
    <div class="told" data-test="team-deleted-notice">
      <p v-if="deletedTeam.scripts.length" data-test="team-deleted-scripts">{{ deletedTeam.scripts.length === 1 ? '1 script was' : `${deletedTeam.scripts.length} scripts were` }} deleted with it: {{ deletedTeam.scripts.join(', ') }}.</p>
      <template v-if="deletedTeam.kept.length">
        <p>Not deleted, and still on the Scripts page:</p>
        <ul data-test="team-deleted-kept">
          <li v-for="(k, i) in deletedTeam.kept" :key="i"><b>{{ k.name }}</b>: {{ k.why }}</li>
        </ul>
      </template>
      <p v-if="deletedTeam.notAnswered" class="warn" data-test="team-deleted-not-answered">Its scripts were not deleted: the Yawble on that computer is an older version. They are on the Scripts page.</p>
      <template v-if="deletedTeam.left.length">
        <p class="warn">Some files could not be removed:</p>
        <ul data-test="team-deleted-left">
          <li v-for="(l, i) in deletedTeam.left" :key="i">{{ l }}</li>
        </ul>
      </template>
      <div class="buttons"><button type="button" data-test="team-deleted-close" @click="close">Close</button></div>
    </div>
  </Modal>
</template>

<style scoped>
.told { display: flex; flex-direction: column; gap: 8px; font-size: 13.5px; }
.told p { margin: 0; overflow-wrap: anywhere; }
.told ul { margin: 0; padding-left: 20px; overflow-wrap: anywhere; }
.warn { color: var(--warn); }
.buttons { display: flex; justify-content: flex-end; }
</style>
