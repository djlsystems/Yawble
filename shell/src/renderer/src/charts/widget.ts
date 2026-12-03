// The work chart as a standalone custom element, <yawble-work-chart>, for pages that are not the desktop's screens
// (the cloud's workgroup and org pages). `npm run build:renderer` emits it, Vue included, as one ES module at
// out/renderer/widgets/work-chart.js (vite.widget.config.mts); docs/work-chart-widget.md is its contract.
//
//   <script type="module" src=".../widgets/work-chart.js"></script>
//   const el = document.createElement('yawble-work-chart');
//   el.buckets = answer.buckets; el.bucket = 'week'; el.breakdowns = [{ label, buckets }]; el.footnote = '2 of 3 computers';
//   el.storageKey = 'cloud-workgroup'; el.addEventListener('bucket-change', (e) => ask(e.detail[0]));
//
// Its styles are inside the shadow root; the theme's CSS variables (--accent, --ink, --line, ...) are inherited from the page.
import { defineCustomElement } from 'vue';
import WorkChart from './WorkChart.vue';
import css from './workChart.css?inline';

// The component's own options plus its stylesheet, which a custom element puts in its shadow root.
export const WorkChartElement = defineCustomElement(Object.assign({}, WorkChart, { styles: [css] }) as typeof WorkChart);
export const TAG = 'yawble-work-chart';

/** Defines <yawble-work-chart> once (loading the module twice does not throw). */
export function defineWorkChart(): void {
  if (typeof customElements !== 'undefined' && !customElements.get(TAG)) customElements.define(TAG, WorkChartElement);
}
defineWorkChart();

export { defaultBucket, rememberedBucket, periodLabel, periodTitle, WORK_BUCKET_SIZES } from './workChart';
