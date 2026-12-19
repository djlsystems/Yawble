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

// The cloud repository's addition (its tests use VSTest, not the Microsoft Testing Platform): the per-test result
// lines of `dotnet test --logger "console;verbosity=normal"` with xUnit v2.
//
// Shape of the output (checked with dotnet 10.0.405, Microsoft.NET.Test.Sdk 18.0.1, xunit.runner.visualstudio 3.1.5):
//   "  Passed <full name> [<duration>]"   two spaces, then the outcome; durations [< 1 ms], [67 ms], [1 s],
//   "  Skipped <full name> [<duration>]"  [2 m 3 s], [1 h 2 m] (no ms once there are seconds)
//   "  Failed <full name> [<duration>]", then sections, each a header line and its text:
//     "  Error Message:"            the first line indented three spaces, later lines of a multi-line message at
//                                   column 0, blank lines included
//     "  Stack Trace:"              "     at ..." then "   at ..." lines
//     "  Standard Output Messages:" (and other "  ... Messages:" headers) the test's output, first line indented
//   A failure with a stack trace and no output is followed directly by the next result line; otherwise a blank line
//   comes first. "[xUnit.net hh:mm:ss.ff] ..." lines come between: status lines ("  Finished: ...") and a failure's
//   details (message, stack trace, output; indented six spaces or more), where a multi-line message goes on at column 0
//   on the lines after it. Other lines come between too, such as the blame collector's "Data collector ..." line.
// Message and output text can hold a line shaped like a result line, so inside a failure's message or output, or
// in the column-0 lines after an xUnit failure detail line, a result-shaped line counts only after a blank line.
// Once a failure's message or output section has had a blank line, the block may be over: from then on a
// result-shaped line counts whatever comes between, and an xUnit line ends the failure.
const VS_RESULT = /^ {2}(Passed|Failed|Skipped) ([^\n]+) \[(< 1 ms|\d+ (?:ms|s|m|h)(?: \d+ (?:ms|s|m|h))*)\]$/;
const VS_SECTION = /^ {2}(Error Message|Stack Trace|Standard Output Messages|Standard Error Messages|Debug Traces Messages|Additional Information Messages):$/;
const VS_RUN_END = /^(?:Test Run (?:Successful|Failed|Aborted)\.|Total tests: )/;
const XUNIT_LINE = /^\[xUnit\.net /;
const XUNIT_DETAIL = /^\[xUnit\.net [^\]]*\] {6}/;

// "< 1 ms" -> 0, "2 m 3 s" -> 123000. Units: h, m, s, ms.
export function parseVstestDuration(text) {
  if (text.trim().startsWith('<')) return 0;
  const unit = { h: 3600000, m: 60000, s: 1000, ms: 1 };
  let ms = 0;
  for (const [, n, u] of text.matchAll(/(\d+) (ms|s|m|h)\b/g)) ms += Number(n) * unit[u];
  return ms;
}

export function createVstestParser() {
  let failure = null; // { event, lines, section: head | message | stack | output, blank: a blank line in this section }
  let afterBlank = false; // the line before was blank
  let xunit = null; // null, 'line' (the line before was an xUnit failure detail line) or 'text' (its continuation)

  const finish = () => {
    if (!failure) return [];
    const done = failure;
    failure = null;
    while (done.lines.length > 0 && done.lines[done.lines.length - 1].trim() === '') done.lines.pop();
    done.event.message = done.lines.join('\n');
    return [done.event];
  };

  const keep = (line) => {
    if (failure && failure.lines.length < MAX_MESSAGE_LINES) failure.lines.push(line.replace(/^ {2}/, ''));
  };

  // A line that is part of a failure block (or other text): kept in the failure's message when there is one.
  const text = (line) => {
    keep(line);
    if (xunit) xunit = 'text';
    afterBlank = false;
    return [];
  };

  return {
    push(raw) {
      const line = raw.replace(/\r$/, '');
      if (line.trim() === '') {
        xunit = null;
        afterBlank = true;
        // A stack trace holds no blank line: one ends the failure (as does a failure with no section yet).
        if (failure && (failure.section === 'stack' || failure.section === 'head')) return finish();
        if (failure) failure.blank = true;
        keep('');
        return [];
      }
      if (XUNIT_LINE.test(line)) {
        const out = failure?.blank ? finish() : [];
        xunit = XUNIT_DETAIL.test(line) ? 'line' : null;
        afterBlank = false;
        return out;
      }
      const m = VS_RESULT.exec(line);
      if (m) {
        const inFailureText = failure && !failure.blank && (failure.section === 'message' || failure.section === 'output');
        const inText = xunit === 'text' || inFailureText;
        if (inText && !afterBlank) return text(line);
        const out = finish();
        const [, outcome, name, duration] = m;
        const event = { class: classOf(name), name, ms: parseVstestDuration(duration), outcome: outcome.toLowerCase() };
        if (event.outcome === 'failed') failure = { event, lines: [], section: 'head', blank: false };
        else out.push(event);
        xunit = null;
        afterBlank = false;
        return out;
      }
      if (VS_RUN_END.test(line)) {
        xunit = null;
        afterBlank = false;
        return finish();
      }
      const section = VS_SECTION.exec(line);
      if (failure && section) {
        const kind = { 'Error Message': 'message', 'Stack Trace': 'stack' }[section[1]] ?? 'output';
        failure.section = kind;
        failure.blank = false;
        xunit = null;
      }
      return text(line);
    },
    flush: finish,
  };
}
