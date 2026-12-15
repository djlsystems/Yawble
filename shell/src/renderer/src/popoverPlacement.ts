/**
 * Where a popover menu goes relative to the button that opened it (all numbers in CSS pixels of the window).
 * It opens below the button, right edges aligned; when the menu does not fit below it opens above instead, and
 * when it fits neither way it takes the side with more room and scrolls inside (maxHeight).
 */
export interface PopoverPlacement {
  /** 'down' sets `top`, 'up' sets `bottom`. */
  side: 'down' | 'up';
  top?: number;
  bottom?: number;
  right: number;
  maxHeight: number;
}

export interface AnchorRect { top: number; bottom: number; right: number }

export function placePopover(anchor: AnchorRect, menuHeight: number, viewHeight: number, viewWidth: number, gap = 2, margin = 8): PopoverPlacement {
  const below = viewHeight - anchor.bottom - gap - margin;
  const above = anchor.top - gap - margin;
  const up = menuHeight > below && above > below;
  const room = Math.max(up ? above : below, 80);
  const right = Math.max(margin, viewWidth - anchor.right);
  return up
    ? { side: 'up', bottom: viewHeight - anchor.top + gap, right, maxHeight: room }
    : { side: 'down', top: anchor.bottom + gap, right, maxHeight: room };
}
