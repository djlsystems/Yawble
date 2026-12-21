import { reactive } from 'vue';

/** The open dialogs (Modal.vue), oldest first: a dialog's layer is its place in this list (0 = the first, nothing under it). */
const open = reactive<symbol[]>([]);

export function openModalLayer(token: symbol): void {
  if (!open.includes(token)) open.push(token);
}

export function closeModalLayer(token: symbol): void {
  const i = open.indexOf(token);
  if (i >= 0) open.splice(i, 1);
}

/** -1 before the dialog has registered (its first render), then its place. */
export function modalLayer(token: symbol): number {
  return open.indexOf(token);
}
