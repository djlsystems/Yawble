// The flow chart's view: where the chart sits in its pane and how large it is drawn. The chart is drawn at `scale`
// with its top-left corner at (x, y) in the pane, in pane px; a chart point (cx, cy) is at (x + cx * scale,
// y + cy * scale) in the pane. All of it is plain arithmetic so it can be tested without a layout engine.

export interface ChartView { x: number; y: number; scale: number }
export interface Size { width: number; height: number }
export interface Box { x: number; y: number; w: number; h: number }

export const MIN_SCALE = 0.2;
export const MAX_SCALE = 3;
/** One zoom step (the +/- buttons and keys). */
export const ZOOM_STEP = 1.25;
/** Below this the fitted chart is too small to read: the chart opens at 100% instead. */
export const READABLE_SCALE = 0.6;
/** The space kept round the chart when it is fitted or opened at 100%. */
export const VIEW_PAD = 16;
/** How much of the chart stays in the pane however far it is dragged. */
export const KEEP_VISIBLE = 48;

export const clampScale = (s: number): number => (Number.isFinite(s) ? Math.min(MAX_SCALE, Math.max(MIN_SCALE, s)) : 1);

/** The view zoomed to `scale` with the pane point (px, py) staying over the same chart point. */
export function zoomAt(view: ChartView, px: number, py: number, scale: number): ChartView {
  const s = clampScale(scale);
  const cx = (px - view.x) / view.scale;
  const cy = (py - view.y) / view.scale;
  return { x: px - cx * s, y: py - cy * s, scale: s };
}

/** The scale that shows the whole chart in the pane (never more than 100%), or null when the pane has no size yet. */
export function fitScale(chart: Size, pane: Size): number | null {
  if (pane.width <= 0 || pane.height <= 0 || chart.width <= 0 || chart.height <= 0) return null;
  const s = Math.min((pane.width - 2 * VIEW_PAD) / chart.width, (pane.height - 2 * VIEW_PAD) / chart.height, 1);
  return clampScale(s);
}

/** The whole chart in view, centred. */
export function fitView(chart: Size, pane: Size): ChartView {
  const s = fitScale(chart, pane);
  if (s === null) return { x: VIEW_PAD, y: VIEW_PAD, scale: 1 };
  return { x: (pane.width - chart.width * s) / 2, y: (pane.height - chart.height * s) / 2, scale: s };
}

/** The view a chart opens with: fitted when that is readable, else 100% at the top and start. */
export function openingView(chart: Size, pane: Size): ChartView {
  const s = fitScale(chart, pane);
  if (s !== null && s >= READABLE_SCALE) return fitView(chart, pane);
  // At 100% a chart narrower than its pane is still centred across.
  const x = pane.width > 0 && chart.width + 2 * VIEW_PAD <= pane.width ? (pane.width - chart.width) / 2 : VIEW_PAD;
  return { x, y: VIEW_PAD, scale: 1 };
}

/** The view moved only as far as needed so that at least KEEP_VISIBLE px of the chart stay in the pane. */
export function keepInPane(view: ChartView, chart: Size, pane: Size): ChartView {
  if (pane.width <= 0 || pane.height <= 0) return view;
  const keepX = Math.min(KEEP_VISIBLE, chart.width * view.scale, pane.width);
  const keepY = Math.min(KEEP_VISIBLE, chart.height * view.scale, pane.height);
  const x = Math.min(pane.width - keepX, Math.max(keepX - chart.width * view.scale, view.x));
  const y = Math.min(pane.height - keepY, Math.max(keepY - chart.height * view.scale, view.y));
  return { x, y, scale: view.scale };
}

/** One axis of panIntoView: the offset that brings [start, start + len] (pane px) within the pane, moving as little as possible. */
function nearest(offset: number, start: number, len: number, pane: number, margin: number): number {
  const m = Math.min(margin, Math.max(0, (pane - len) / 2));
  if (len + 2 * m > pane) return offset - (start - m); // larger than the pane: its start at the start
  if (start < m) return offset + (m - start);
  if (start + len > pane - m) return offset - (start + len - (pane - m));
  return offset;
}

/** The view panned (never zoomed) the least so that the chart box `box` is in the pane with `margin` px round it. */
export function panIntoView(view: ChartView, box: Box, pane: Size, margin = 24): ChartView {
  if (pane.width <= 0 || pane.height <= 0) return view;
  const left = view.x + box.x * view.scale;
  const top = view.y + box.y * view.scale;
  return {
    x: nearest(view.x, left, box.w * view.scale, pane.width, margin),
    y: nearest(view.y, top, box.h * view.scale, pane.height, margin),
    scale: view.scale,
  };
}

/** The view a wheel with Ctrl or Cmd (or a trackpad pinch, which the browser sends as one) zooms to. */
export function wheelZoom(view: ChartView, px: number, py: number, deltaY: number, deltaMode: number): ChartView {
  const px1 = deltaMode === 1 ? deltaY * 16 : deltaMode === 2 ? deltaY * 400 : deltaY;
  // A mouse wheel notch (about 100 px) is close to one zoom step; a trackpad pinch sends many small deltas.
  const step = Math.max(-200, Math.min(200, px1));
  return zoomAt(view, px, py, view.scale * Math.exp(-step * 0.0022));
}
