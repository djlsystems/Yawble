// Reads the per-test result lines of `dotnet test --output detailed --no-ansi --no-progress`
// (Microsoft Testing Platform). Plain functions, no dependencies, no I/O.
//
// Shape of the output (CRLF line ends):
//   passed <full name> (<duration>)            column 0
//     from <dll> (<tfm>|<arch>)                indented
//   skipped <full name>                        column 0, no duration
//     <skip reason>                            indented
//   failed <full name> (<duration>)            column 0
//     from <dll> (...)  then message and stack lines, all indented
// A failure block runs until the next column-0 line.

const MAX_MESSAGE_LINES = 20;
const MAX_JOIN_LINES = 5;
const START = /^(passed|failed|skipped) \S/;
const RESULT = /^(passed|failed|skipped) ([\s\S]+?)(?: \(((?:\d+(?:ms|s|m|h)\s*)+)\))?$/;
const HAS_DURATION = / \((?:\d+(?:ms|s|m|h)\s*)+\)$/;
const FROM_LINE = /^\s+from \S.* \([^()|]*\|[^()]*\)$/;

// "1s 234ms" -> 1234. Units: h, m, s, ms.
export function parseDuration(text) {
  const unit = { h: 3600000, m: 60000, s: 1000, ms: 1 };
  let ms = 0;
  for (const [, n, u] of text.matchAll(/(\d+)(ms|s|m|h)/g)) ms += Number(n) * unit[u];
  return ms;
}

// The class of a test: the full name up to the first "(" (theory arguments), then up to its last ".".
export function classOf(fullName) {
  const open = fullName.indexOf('(');
  const head = open < 0 ? fullName : fullName.slice(0, open);
  const dot = head.lastIndexOf('.');
  return dot < 0 ? '' : head.slice(0, dot);
}

// True when every "(" is closed and no double quote is open (quotes hide parentheses; a backslash escapes).
function balanced(text) {
  let depth = 0;
  let quoted = false;
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (quoted) {
      if (c === '\\') i++;
      else if (c === '"') quoted = false;
    } else if (c === '"') quoted = true;
    else if (c === '(') depth++;
    else if (c === ')') depth--;
  }
  return depth === 0 && !quoted;
}

// A display name may hold a raw line separator (U+2028, U+2029, U+0085), which splits the result line in two;
// such a line stays open until its parentheses and quotes close and its duration appears.
const isComplete = (text) => balanced(text) && (text.startsWith('skipped ') || HAS_DURATION.test(text));

export function createMtpParser() {
  let failure = null; // the failed result still collecting its message lines
  let open = null; // the result line still being joined: its physical lines so far

  const finish = () => {
    if (!failure) return [];
    const done = failure;
    failure = null;
    done.event.message = done.lines.join('\n');
    return [done.event];
  };

  // Turns one complete (possibly joined) result line into a TestEnd; a failure waits for its message lines.
  const result = (text) => {
    const m = RESULT.exec(text);
    if (!m) return [];
    const [, outcome, name, duration] = m;
    const event = { class: classOf(name), name, ms: duration ? parseDuration(duration) : 0, outcome };
    if (outcome === 'failed') {
      failure = { event, lines: [] };
      return [];
    }
    return [event];
  };

  // The join did not close: take the first line as it stands and read the others again as ordinary lines.
  const abandon = () => {
    const lines = open;
    open = null;
    const out = result(lines[0]);
    for (const l of lines.slice(1)) out.push(...push(l));
    return out;
  };

  function push(raw) {
    const line = raw.replace(/\r$/, '');
    if (open) {
      if (START.test(line)) {
        const out = abandon();
        out.push(...push(line));
        return out;
      }
      open.push(line);
      const joined = open.join('\n');
      if (isComplete(joined)) {
        open = null;
        return result(joined);
      }
      return open.length >= MAX_JOIN_LINES ? abandon() : [];
    }
    if (line === '') return [];
    if (/^\s/.test(line)) {
      if (failure && failure.lines.length < MAX_MESSAGE_LINES && !FROM_LINE.test(line)) {
        failure.lines.push(line.replace(/^ {2}/, ''));
      }
      return [];
    }
    const out = finish();
    if (!START.test(line)) return out;
    if (isComplete(line)) out.push(...result(line));
    else open = [line];
    return out;
  }

  return {
    push,
    flush() {
      return [...(open ? abandon() : []), ...finish()];
    },
  };
}
