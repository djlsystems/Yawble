import { itemPaneSize } from '../deliverables/deliverablePaneSize';

/**
 * The Backlog page's opened item pane, dragged by the handle on its left (data-test backlog-item-pane-handle-w); the
 * same kind of width as the Deliverables page's pane, kept under its own key.
 */
export const BACKLOG_PANE_DEFAULT_W = 440;
export const BACKLOG_PANE_MIN_W = 280;
export const BACKLOG_PANE_MAX_W = 4000;
export const BACKLOG_LIST_MIN_W = 320;
export const backlogPane = itemPaneSize({
  key: 'yawble.backlogPaneW', defaultW: BACKLOG_PANE_DEFAULT_W, minW: BACKLOG_PANE_MIN_W, maxW: BACKLOG_PANE_MAX_W,
  listMinW: BACKLOG_LIST_MIN_W, label: 'the item pane', testId: 'backlog-item-pane',
});
