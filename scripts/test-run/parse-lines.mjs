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
const RESULT = /^(passed|failed|skipped) ([^\n]+?)(?: \(((?:\d+(?:ms|s|m|h)\s*)+)\))?$/;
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

export function createMtpParser() {
  let failure = null; // the failed result still collecting its message lines

  const finish = () => {
    if (!failure) return [];
    const done = failure;
    failure = null;
    done.event.message = done.lines.join('\n');
    return [done.event];
  };

  return {
    push(raw) {
      const line = raw.replace(/\r$/, '');
      if (line === '') return [];
      if (/^\s/.test(line)) {
        if (failure && failure.lines.length < MAX_MESSAGE_LINES && !FROM_LINE.test(line)) {
          failure.lines.push(line.replace(/^ {2}/, ''));
        }
        return [];
      }
      const out = finish();
      const m = RESULT.exec(line);
      if (!m) return out;
      const [, outcome, name, duration] = m;
      const event = { class: classOf(name), name, ms: duration ? parseDuration(duration) : 0, outcome };
      if (outcome === 'failed') failure = { event, lines: [] };
      else out.push(event);
      return out;
    },
    flush: finish,
  };
}
