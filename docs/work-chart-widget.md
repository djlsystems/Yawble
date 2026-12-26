# The work chart widget: `<yawble-work-chart>`

This is an internal contract, for people who work on Yawble's desktop app and Yawble Cloud.

The work-over-time chart of the Deliverables page (`shell/src/renderer/src/charts/WorkChart.vue`) is also built as a
standalone custom element, so the cloud's workgroup and org pages draw the same chart without a copy of it.

## Where it is

`npm run build:renderer` (in `shell/`) builds the screens and then the widget
(`vite.widget.config.mts`) into one ES module, Vue included, with no other file:

    shell/out/renderer/widgets/work-chart.js

It is in the same build output the cloud already pins by commit (`remote-ui.lock.json`). The cloud's remote-ui build
copies `widgets/` with the screens and serves the module at `/remote-ui/widgets/work-chart.js`.

## Using it

    <script type="module" src="/remote-ui/widgets/work-chart.js"></script>
    <yawble-work-chart id="work"></yawble-work-chart>
    <script type="module">
      const el = document.getElementById('work');
      el.buckets = answer.buckets;          // summed stats.workSeries buckets
      el.bucket = 'week';
      el.breakdowns = [{ label: 'Desk PC', buckets: deskPc.buckets }, { label: 'Laptop', buckets: laptop.buckets }];
      el.footnote = '2 of 3 computers';
      el.tipNote = 'Computers that were off are not counted';
      el.storageKey = 'cloud-workgroup';
      el.addEventListener('bucket-change', (e) => askAgain(e.detail[0]));
    </script>

Loading the module defines the element (once; loading it twice does not throw). The module also exports
`defaultBucket(from, to)`, `rememberedBucket(storageKey)`, `periodLabel`, `periodTitle`, `WORK_BUCKET_SIZES`,
`defineWorkChart()`, `WorkChartElement` and `TAG`.

### Properties

Set them as JavaScript properties (arrays and objects cannot be attributes). `bucket`, `footnote`, `tip-note` and `storage-key`
also work as attributes.

A page tells whether the widget knows `tipNote` on the connected element: `'tipNote' in el` after `el` is in the page
(true for this widget, false for an older one). On a new element that is not connected yet,
`'tipNote' in document.createElement('yawble-work-chart')` is false even for this widget: Vue adds a custom element's
property accessors when it connects, and the widget has no static list of its properties. Setting `tipNote` before the
element connects is fine: the value is kept and used when it connects.

| Property | Type | What |
|---|---|---|
| `buckets` | `{ start, deliverables: { open, completed, closed }, agentMs, scriptMs, busyMs?, hostMs?, agents?, peakAgents? }[]` | The periods, oldest first, as `stats.workSeries` returns them (`start` a UTC ISO instant; the chart shows it as a local date). Empty periods are given as zeros. `agentMs` is every agent's time added up, `busyMs` the clock time with any agent running, `hostMs` every host run's time added up, `agents` and `peakAgents` the agents that ran and the most at once. Leave the optional ones out when a computer's core does not give them: no Busy or Host run time point, no line for them in the tooltip and "—" in the table, not 0. |
| `bucket` | `'day' \| 'week' \| 'month' \| 'quarter' \| 'year'` | The period the buckets are in: the switch shows it and the labels use it. |
| `breakdowns` | `{ label, buckets }[]` (optional) | Per-point split for the tooltip (per computer, per workgroup), matched to a period by `start`; a part without that period says "no data". |
| `footnote` | `string` (optional) | A line under the chart ("2 of 3 computers"). |
| `tipNote` | `string` (optional) | A note as the popover's last line, under the breakdown, and under the table (above the footnote) in "Show as table". Plain text, never markup; empty or not given: no line. |
| `storageKey` | `string` (optional) | The page's key: the chosen period is remembered in `localStorage` under `yawble.workChart.bucket:<key>`. |

### Event

`bucket-change`: a `CustomEvent` whose `detail` is `[bucket]` (Vue's custom-element events put the arguments in an
array). Sent when the person picks a period other than `bucket`, and once on mount when `storageKey` has a remembered
period other than `bucket`, so a page that does not read the remembered one itself still gets it. The host asks
`stats.workSeries` again with that bucket and sets `buckets` and `bucket`. The bucket a range gets before the person
picks one is `defaultBucket(from, to)`: Day up to 30 days, Week up to 183 days (about 6 months), Month up to 731 days (2 years), else Quarter, the
same edges as the core's default for a call that names no bucket.

## Look

The styles are inside the shadow root. The colours come from the page's theme variables, which a custom element
inherits: `--accent` (Deliverables), `--state-decision` (Agent hours), `--state-running` (Busy hours), `--state-blocked` (Script run time), `--state-waiting` (Host run time), `--ink`,
`--ink-soft`, `--muted`, `--line`, `--line-soft`, `--line-strong`, `--surface`; each has a light fallback for a page
without them. Set them on the page (as the desktop's `styles.css` does for light and dark) and the chart follows.
Below 760 px wide the buttons are 44 px tall and the period switch takes its own row. Labels are in the viewer's
local time zone.
