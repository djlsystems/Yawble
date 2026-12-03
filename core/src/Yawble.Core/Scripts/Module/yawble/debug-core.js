// The debug helper's logic, apart from the thread it runs on (debug-worker.js): it sets the breakpoints through the
// inspector, tells the app where the script paused, and does what the app's commands say. It is given the inspector
// (post, on) and the app (rpc), so it can be tried with stand-ins for both.

/** A value's text is cut to this many characters. */
export const MAX_TEXT = 500;
/** An object shows at most this many properties a level. */
export const MAX_PROPERTIES = 200;
/** A pause reports at most this many frames. */
export const MAX_FRAMES = 50;

/** The groups of variables a frame shows: not the global object, and not the names every script shares. */
const SCOPES = new Set(['local', 'block', 'closure', 'module', 'catch', 'with', 'eval']);

/**
 * Code the inspector passes over when stepping: the Yawble module. Node.js itself is not in the list: the inspector
 * says an error is uncaught from inside Node.js, and a pause inside code it passes over is never sent. A step or a
 * pause that lands inside Node.js is handled in onPaused (the script goes on until it is back in its own code).
 */
export const NOT_THE_SCRIPT = ['/node_modules/yawble/'];

const cut = (text, max = MAX_TEXT) => (text.length > max ? `${text.slice(0, max)}…` : text);

/** One inspector value as the app shows it: { type, subtype, text, ref } (ref opens an object's properties). */
export function describe(o) {
  if (!o) return { type: 'undefined', text: 'undefined' };
  const out = { type: o.type };
  if (o.subtype) out.subtype = o.subtype;
  if (o.type === 'string') out.text = cut(JSON.stringify(o.value ?? ''));
  else if (o.type === 'undefined') out.text = 'undefined';
  else if (o.subtype === 'null') out.text = 'null';
  else if (o.type === 'function') out.text = cut(String(o.description ?? 'function').split(/\r?\n/)[0], 120);
  else if (o.type === 'object') out.text = cut(String(o.description ?? o.className ?? 'Object'));
  else if (o.unserializableValue !== undefined) out.text = String(o.unserializableValue);
  else if (o.value !== undefined) out.text = cut(String(o.value));
  else out.text = cut(String(o.description ?? o.type));
  if (o.objectId && (o.type === 'object' || o.type === 'function')) out.ref = o.objectId;
  return out;
}

/**
 * Starts the helper: turns the debugger on, sets the breakpoints the app gives, and answers the app's commands until
 * the process ends. Resolves once the breakpoints are set, so the script's first line can hold one.
 *
 * - post(method, params): one inspector command of the script's own thread; resolves with its result.
 * - on(handler): handler(method, params) for every inspector event.
 * - rpc(method, params): one call to the app (the run's bus).
 * - rootUrl: the file URL of the run's folder, ending in '/'.
 * - toUrl(file): the URL Node.js loads one of the script's files under (the worker gives Node's own way of making it).
 */
export async function startDebugger({ post, on, rpc, rootUrl, toUrl, sleep = (ms) => new Promise((r) => setTimeout(r, ms)) }) {
  const urls = new Map();   // an inspector script id -> its URL
  const set = new Map();    // an inspector breakpoint id -> { file, line } as asked
  let paused = false;
  let stepping = false;
  let tell = Promise.resolve(); // what the app is told, in order

  const say = (method, params) => { tell = tell.then(() => rpc(method, params)).catch(() => {}); return tell; };

  /** The script's file a URL names (its path inside the run's folder); null for Node.js, the Yawble module and anything else. */
  const fileOf = (url) => {
    if (typeof url !== 'string' || !url.startsWith(rootUrl)) return null;
    let rest = url.slice(rootUrl.length);
    if (rest.startsWith('node_modules/')) return null;
    try { rest = decodeURIComponent(rest); } catch { /* as it is */ }
    return rest;
  };

  const urlOf = toUrl ?? ((file) => rootUrl + file.split('/').map(encodeURIComponent).join('/'));

  /** Where a breakpoint landed: told to the app when it is not the line asked for. */
  const landed = (id, location) => {
    const asked = set.get(id);
    if (!asked || !location) return;
    const actual = location.lineNumber + 1;
    if (actual !== asked.line) say('debug.breakpoints', { resolved: [{ file: asked.file, line: asked.line, actual }] });
  };

  async function setBreakpoints(list) {
    for (const id of [...set.keys()]) {
      set.delete(id);
      try { await post('Debugger.removeBreakpoint', { breakpointId: id }); } catch { /* it is gone already */ }
    }
    for (const b of Array.isArray(list) ? list : []) {
      if (!b || typeof b.file !== 'string' || !Number.isInteger(b.line) || b.line < 1) continue;
      try {
        const r = await post('Debugger.setBreakpointByUrl', { url: urlOf(b.file), lineNumber: b.line - 1 });
        set.set(r.breakpointId, { file: b.file, line: b.line });
        if (r.locations && r.locations[0]) landed(r.breakpointId, r.locations[0]);
      } catch { /* a breakpoint that cannot be set is left out */ }
    }
  }

  // An uncaught error and where it was thrown.
  //
  // Node.js runs every module under a handler of its own that passes the error on, so at the throw the inspector
  // expects an error of the script's main flow to be caught, and says it is uncaught only later, when the script's
  // frames are gone (debug-boot.js rejects it once more, from a Node.js callback, so this happens on every version of
  // Node.js). So the helper pauses on every error, keeps what the throw looked like (the script's frames and their
  // variables, held so they can still be opened) and lets the script go on at once. An error the script catches is
  // never shown. One that turns out uncaught is shown once, as it was at the throw.
  const KEPT = 'yawble-thrown';
  const KEPT_FRAMES = 6, KEPT_NAMES = 200;
  const isName = /^[\p{ID_Start}$_][\p{ID_Continue}$‌‍]*$/u;
  let thrown = null;        // { description, frames } of the last error that passed through the script's frames
  const MAX_OUTWARD = 100;  // the most steps out of Node.js one step of the person takes
  let outward = 0;
  let showingThrown = false;
  let shown = null;         // the kept throw the person is looking at

  const grab = (names) => `(() => { const o = { __proto__: null }; ${names.map((n) => `try { o[${JSON.stringify(n)}] = ${n}; } catch {}`).join(' ')} return o; })()`;

  async function keepThrow(frames, description) {
    thrown = null;
    await post('Runtime.releaseObjectGroup', { objectGroup: KEPT }).catch(() => {});
    const kept = [];
    for (const f of frames.filter((x) => x.file !== null).slice(0, KEPT_FRAMES)) {
      const groups = [];
      for (const scope of f.scopes) {
        const r = await post('Runtime.getProperties', { objectId: scope.ref, ownProperties: true });
        groups.push((r.result ?? []).map((x) => String(x.name)).filter((n) => isName.test(n)).slice(0, KEPT_NAMES));
      }
      // One object for all the frame's names (an inner name hides an outer one, as in the code), then one a group.
      const all = [...new Set(groups.flat())];
      const made = await post('Debugger.evaluateOnCallFrame', { callFrameId: f.id, expression: `[${[all, ...groups].map(grab).join(', ')}]`, objectGroup: KEPT, silent: true });
      if (made.exceptionDetails || !made.result?.objectId) continue;
      const parts = await post('Runtime.getProperties', { objectId: made.result.objectId, ownProperties: true });
      const refs = new Map((parts.result ?? []).filter((x) => x.value?.objectId).map((x) => [x.name, x.value.objectId]));
      kept.push({
        id: `thrown:${kept.length}`, function: f.function, file: f.file, line: f.line, column: f.column, all: refs.get('0'),
        scopes: f.scopes.map((scope, i) => ({ type: scope.type, name: scope.name, ref: refs.get(String(i + 1)) })).filter((x) => x.ref),
      });
    }
    if (kept.length > 0) thrown = { description, frames: kept };
  }

  const resume = () => post('Debugger.resume').catch(() => {});

  // A step the person asked for, kept going through pauses that are not for them.
  let stepKind = null;      // the move being made: stepOver, stepInto or stepOut
  let stepDepth = 0;        // how deep the stack was where the person stepped from
  let lastDepth = 0;        // how deep it was at the pause the person is looking at
  let interrupted = false;  // a pause for an error came in the middle of the step

  /** After a pause that is not shown: the script goes on, and a step under way goes on as a step. */
  const goOn = (depth) => {
    if (!stepping) return resume();
    interrupted = true;
    const kind = stepKind === 'stepInto' ? 'stepInto' : depth > stepDepth ? 'stepOut' : stepKind;
    return post(`Debugger.${kind}`).catch(() => resume());
  };

  async function onPaused(params) {
    const frames = (params.callFrames ?? []).slice(0, MAX_FRAMES).map((f) => ({
      id: f.callFrameId,
      function: f.functionName || '',
      file: fileOf(f.url || urls.get(f.location?.scriptId)),
      line: (f.location?.lineNumber ?? 0) + 1,
      column: (f.location?.columnNumber ?? 0) + 1,
      scopes: (f.scopeChain ?? []).filter((s) => SCOPES.has(s.type) && s.object?.objectId)
        .map((s) => ({ type: s.type, name: s.name ?? null, ref: s.object.objectId })),
    }));
    const own = frames.some((f) => f.file !== null);
    const depth = (params.callFrames ?? []).length;
    const error = params.reason === 'exception' || params.reason === 'promiseRejection';
    const report = { reason: 'error', frames };
    if (error) {
      const description = String(params.data?.description ?? params.data?.value ?? 'an uncaught error');
      report.error = cut(description);
      if (params.data?.uncaught !== true) {
        // Something is expected to catch it: remember the throw and go on.
        if (own) await keepThrow(frames, description).catch(() => { thrown = null; });
        goOn(depth);
        return;
      }
      if (!own) {
        // Uncaught, and the script's frames are gone: show the throw that was kept, when it is this error's.
        if (!thrown || thrown.description !== description) { goOn(depth); return; }
        report.frames = thrown.frames.map(({ all, ...frame }) => frame);
        showingThrown = true;
        shown = thrown;
        thrown = null; // shown once: the error may pass more of Node.js on its way out
      }
    } else {
      const hit = (params.hitBreakpoints ?? []).length > 0;
      if (!hit && stepping && ++outward <= MAX_OUTWARD) {
        // A step that landed inside Node.js (a step into console.log, say) goes on until it is back in the script.
        const inside = frames[0]?.file === null;
        // A step over or out that an error's pause interrupted goes on until it is out of the calls it was passing.
        const deeper = interrupted && stepKind !== 'stepInto' && depth > (stepKind === 'stepOut' ? stepDepth - 1 : stepDepth);
        if (inside || deeper) { post('Debugger.stepOut').catch(() => resume()); return; }
      }
      // A pause with none of the script's own frames shows the person nothing they wrote: the script goes on.
      if (!own) { resume(); return; }
      report.reason = hit ? 'breakpoint' : stepping || params.reason === 'step' ? 'step' : 'debugger';
    }
    outward = 0;
    stepping = false;
    interrupted = false;
    lastDepth = showingThrown ? 0 : depth;
    paused = true;
    say('debug.paused', report);
  }

  on((method, params) => {
    if (method === 'Debugger.scriptParsed') { urls.set(params.scriptId, params.url); return; }
    if (method === 'Debugger.breakpointResolved') { landed(params.breakpointId, params.location); return; }
    if (method === 'Debugger.resumed') {
      const was = paused;
      paused = false;
      showingThrown = false;
      if (was) say('debug.resumed', {});
      return;
    }
    if (method === 'Debugger.paused') onPaused(params).catch(() => resume());
  });

  await post('Debugger.enable');
  await post('Debugger.setBlackboxPatterns', { patterns: NOT_THE_SCRIPT });
  await post('Debugger.setPauseOnExceptions', { state: 'all' });
  const start = await rpc('debug.start', {});
  await setBreakpoints(start && start.breakpoints);

  /** Does one command of the app; what it returns is the command's value. */
  async function run(c) {
    switch (c.kind) {
      case 'resume': case 'stepOver': case 'stepInto': case 'stepOut':
        if (!paused) throw new Error('the run is not paused');
        // After an uncaught error there is no line left to step to: every move lets the run end.
        stepping = c.kind !== 'resume' && !showingThrown;
        stepKind = stepping ? c.kind : null;
        stepDepth = lastDepth;
        interrupted = false;
        outward = 0;
        await post(stepping ? `Debugger.${c.kind}` : 'Debugger.resume');
        return {};
      case 'evaluate': {
        if (!paused) throw new Error('the run is not paused');
        const expression = String(c.expression ?? '');
        const kept = showingThrown ? shown?.frames.find((f) => f.id === c.frame) : null;
        if (showingThrown && !kept?.all) throw new Error('there is no such frame');
        // In a frame kept from the throw the expression sees the frame's variables as they were kept.
        const r = kept
          ? await post('Runtime.callFunctionOn', { objectId: kept.all, functionDeclaration: 'function (e) { with (this) { return eval(e); } }', arguments: [{ value: expression }], objectGroup: 'yawble', silent: true })
          : await post('Debugger.evaluateOnCallFrame', { callFrameId: c.frame, expression, objectGroup: 'yawble', silent: true, returnByValue: false });
        if (r.exceptionDetails) {
          const thrown = r.exceptionDetails.exception;
          return { error: cut(String(thrown?.description ?? thrown?.value ?? r.exceptionDetails.text ?? 'it threw').split('\n')[0]) };
        }
        return { value: describe(r.result) };
      }
      case 'properties': {
        if (!paused) throw new Error('the run is not paused');
        const r = await post('Runtime.getProperties', { objectId: c.ref, ownProperties: true, generatePreview: false });
        const all = (r.result ?? []).filter((p) => p.value !== undefined || p.get !== undefined);
        const properties = all.slice(0, MAX_PROPERTIES).map((p) => ({
          name: cut(String(p.name), 200),
          value: p.value !== undefined ? describe(p.value) : { type: 'accessor', text: '(a getter: not read)' },
        }));
        return { properties, more: Math.max(0, all.length - MAX_PROPERTIES) };
      }
      case 'setBreakpoints':
        await setBreakpoints(c.breakpoints);
        return {};
      default:
        throw new Error(`'${c.kind}' is not a debug command`);
    }
  }

  // The app's commands, asked for one at a time; each ask waits at the app for a while. It goes on until the process ends.
  const loop = (async () => {
    for (let failures = 0; ;) {
      let next;
      try { next = await rpc('debug.next', {}); failures = 0; }
      catch { await sleep(Math.min(5000, 200 * 2 ** failures++)); continue; }
      const c = next && next.command;
      if (!c) continue;
      let reply;
      try { reply = { id: c.id, value: await run(c) }; }
      catch (e) { reply = { id: c.id, error: String(e?.message ?? e) }; }
      try { await rpc('debug.result', reply); } catch { /* the app asks again */ }
    }
  })();

  return { loop, isPaused: () => paused };
}
