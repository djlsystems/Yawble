import type { Directive } from 'vue';

/**
 * `v-autofocus` on a dialog's first field: the field takes the focus when the dialog opens, so the person types at once.
 * The `autofocus` attribute only works when a page loads, not for an element Vue adds later.
 */
export const vAutofocus: Directive<HTMLElement> = {
  mounted(el) { el.focus(); },
};
