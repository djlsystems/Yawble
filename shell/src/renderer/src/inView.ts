// `v-in-view`: a message that appears after a button was pressed (a refusal, a failed test) is brought into view.
export const vInView = {
  mounted: (el: Element) => { el.scrollIntoView?.({ block: 'nearest' }); },
};
