// The release watcher: one short look at GitHub per trigger. When the newest published Yawble release lacks any of this
// platform's files, it runs the team's release host task (scripts/release-platform.mjs --platform <platform>), which
// finds the same release and builds, signs and uploads, or finishes a release that has only some of the files. A release
// is tried at most maxAttempts times; after that the watcher leaves it for a person (and three failed runs in a row put
// a question in Needs you). These do not count as a try: one the app's restart cut short, up to FreeCutShort in a row;
// one the connection to GitHub ended (exit 6), up to FreeConnection per release; and a look at GitHub that got no
// answer. When the host task says a person must look (exit 3), it is not run again until the release's files change.
// Needs: the team's network allows api.github.com; the host task is on the team's list, set to Always allow.
import { settings, saved, log, output, report, hostTask, test } from 'yawble';

// The same files, and the same rule for "done", as Platforms and assetState in scripts/release-platform.mjs.
const Files = {
  mac: (v) => [`Yawble-${v}-mac-arm64.dmg`, `Yawble-${v}-mac-arm64.zip`, 'SHA256SUMS-mac', 'SHA256SUMS-mac.sig'],
  linux: (v) => [`yawble-${v}-linux-x64.tar.gz`, 'SHA256SUMS-linux', 'SHA256SUMS-linux.sig'],
};
const Owns = {
  mac: (n) => n === 'SHA256SUMS-mac' || n === 'SHA256SUMS-mac.sig' || /-mac-[a-z0-9]+\.(dmg|zip)$/.test(n),
  linux: (n) => n === 'SHA256SUMS-linux' || n === 'SHA256SUMS-linux.sig' || /-linux-[a-z0-9]+\.tar\.gz$/.test(n),
};
const TagPattern = /^v\d{4}\.\d{2}\.\d{2}\.\d+$/;
const PlatformName = { mac: 'macOS', linux: 'Linux' };
// A try the app's restart cut short does not count, up to this many in a row; after that they count, so a restart loop
// still ends in gave-up.
const FreeCutShort = 2;
const CutOffRefusal = /was cut off when the app closed/;
// The host task's exit codes the watcher acts on; any other than 0 is a failed run.
const PersonMustLook = 3;
const ConnectionFailed = 6;
// Tries the connection ended that do not count, per release in all (a successful run starts the count again); after that
// each one counts, so an outage that never ends still ends in gave-up.
const FreeConnection = 6;
// Looks at GitHub without an answer, in a row, before the person is told (an hour at a 5-minute trigger).
const TellAfterNoAnswer = 12;

/** A saved count: 0 when it is not a positive number. */
function savedCount(name) {
  const n = Number(saved.get(name, 0));
  return Number.isFinite(n) && n > 0 ? Math.floor(n) : 0;
}

/** Removes a saved value, when there is one. */
async function forget(name) {
  if (saved.get(name, null) !== null) await saved.set(name, null);
}

/** An error with its causes, on one line: fetch says only "fetch failed" and keeps the reason in the cause. */
function whyOf(e) {
  const said = [];
  for (let x = e; x && said.length < 4; x = x.cause) said.push(String(x.message || x.code || x));
  return said.join(': ');
}

/**
 * GitHub's list of releases, or { noAnswer: why } when GitHub could not be reached: the request failed or timed out, or
 * the answer was HTTP 5xx. A 4xx throws, also one from the sandbox's proxy (403: the host is not allowed), which fetch
 * reports as a failed request.
 */
async function readReleases(repo) {
  try {
    const res = await fetch(`https://api.github.com/repos/${repo}/releases?per_page=10`, {
      headers: { Accept: 'application/vnd.github+json', 'User-Agent': 'yawble-release-watcher' },
      signal: AbortSignal.timeout(30_000),
    });
    if (res.status >= 500) return { noAnswer: `HTTP ${res.status}` };
    return { status: res.status, releases: res.ok ? await res.json() : null };
  } catch (e) {
    const why = whyOf(e);
    if (e instanceof SyntaxError) throw e; // an answer, but not GitHub's JSON
    if (/Proxy response \(4\d\d\)/.test(why)) throw new Error(`could not ask GitHub for ${repo}'s releases: ${why}`);
    return { noAnswer: why };
  }
}

// A try was cut short by the app closing: give it back (attempts becomes `back`) while it is one of the first
// FreeCutShort in a row, else let it count. Returns the attempts now saved and the in-a-row count.
async function cutShort(tag, attempts, back, why) {
  const inARow = Number(saved.get(`cutShort:${tag}`, 0)) + 1;
  await saved.set(`cutShort:${tag}`, inARow);
  if (inARow > FreeCutShort) {
    log(`${tag}: ${why}; ${inARow} tries in a row were cut short, so this one counts`);
    return { attempts, inARow };
  }
  const now = Math.max(0, back);
  await saved.set(`attempts:${tag}`, now);
  log(`${tag}: ${why}; that try does not count (${inARow} of ${FreeCutShort} free in a row)`);
  return { attempts: now, inARow };
}

async function main() {
  const platform = String(settings.platform ?? '').trim().toLowerCase();
  const task = String(settings.task ?? '').trim();
  const repo = String(settings.repo || 'djlsystems/Yawble').trim();
  const maxAttempts = Number(settings.maxAttempts) > 0 ? Number(settings.maxAttempts) : 3;
  if (!Files[platform]) throw new Error('set the platform setting to mac or linux');
  if (!task) throw new Error("set the task setting to the name of the team's release host task");

  const answer = await readReleases(repo);
  if (answer.noAnswer) {
    const inARow = savedCount('noAnswer') + 1;
    await saved.set('noAnswer', inARow);
    log(`GitHub cannot be reached (${answer.noAnswer}); ${inARow} in a row, no try is used`);
    if (inARow === TellAfterNoAnswer) await report(`Cannot reach GitHub: ${inARow} looks in a row got no answer (${answer.noAnswer}). It keeps looking`);
    return output({ state: 'github-unreachable', why: answer.noAnswer, inARow });
  }
  await forget('noAnswer');
  if (!answer.releases) throw new Error(`GitHub answered ${answer.status} for ${repo}'s releases`);
  const releases = answer.releases
    .filter((r) => !r.draft && !r.prerelease && TagPattern.test(r.tag_name ?? ''))
    .sort((a, b) => Date.parse(b.published_at) - Date.parse(a.published_at));
  const newest = releases[0];
  if (!newest) return output({ state: 'no-release' });

  const tag = newest.tag_name;
  const version = tag.slice(1);
  const want = Files[platform](version);
  // This platform's files on the release. One whose upload did not complete (a state other than "uploaded") is not there.
  const mine = (newest.assets ?? []).filter((a) => Owns[platform](a.name));
  const there = mine.filter((a) => !a.state || a.state === 'uploaded').map((a) => a.name);
  const missing = want.filter((n) => !there.includes(n));
  // What a person was asked to look at: the same text as long as these files stay as they are.
  const filesNow = JSON.stringify(mine.map((a) => [a.name, a.state ?? null, a.size ?? null]).sort((a, b) => (a[0] < b[0] ? -1 : 1)));

  let attempts = Number(saved.get(`attempts:${tag}`, 0));
  const running = saved.get(`running:${tag}`, null);
  if (running !== null) {
    // The last run set this before its host task and never cleared it: the app closed and this run started again.
    const back = Number(running?.try) > 0 ? Number(running.try) - 1 : attempts - 1;
    ({ attempts } = await cutShort(tag, attempts, back, 'the last try was cut short when the app restarted'));
    await saved.set(`running:${tag}`, null);
  }

  if (missing.length === 0 && mine.every((a) => want.includes(a.name))) {
    if (!saved.get(`done:${tag}`, false)) {
      await saved.set(`done:${tag}`, true);
      log(`${tag} has its ${platform} files`);
    }
    return output({ state: 'done', tag });
  }
  // The host task said a person must look, and the files are still the ones it said it about: the person was told once.
  if (saved.get(`person:${tag}`, null) === filesNow) return output({ state: 'needs-person', tag, present: there, missing });

  if (attempts >= maxAttempts) {
    if (!saved.get(`gave-up:${tag}`, false)) {
      await saved.set(`gave-up:${tag}`, true);
      const reason = saved.get(`lastReason:${tag}`, null); // only a try that ended with exit 6 leaves one
      const why = typeof reason === 'string' && reason.trim() ? `. The last try: ${reason.trim()}` : '';
      await report(`Gave up on ${version} for ${PlatformName[platform]} after ${attempts} tries; left for a person${why}`);
    }
    return output({ state: 'gave-up', tag, attempts });
  }
  await forget(`lastReason:${tag}`);
  // Set first: a run that starts again after a restart counts too, unless the marker says the try was cut short (above).
  // The marker holds the try number, so giving it back is right even if the app closed between these two sets.
  await saved.set(`running:${tag}`, { try: attempts + 1, at: new Date().toISOString() });
  await saved.set(`attempts:${tag}`, attempts + 1);
  const partial = mine.length > 0;
  const has = partial ? `has only some ${platform} files (missing or not complete: ${missing.join(', ') || 'none, but it has one under another name'})` : `has no ${platform} files`;
  log(`${tag} ${has}: running ${task} (try ${attempts + 1} of ${maxAttempts})`);
  let r;
  try {
    r = await hostTask(task).run({ reason: `${partial ? 'finish uploading' : 'build, sign and upload'} the ${platform} files of Yawble ${tag}` });
  } catch (e) {
    await saved.set(`running:${tag}`, null);
    if (!CutOffRefusal.test(String(e?.message ?? e))) throw e; // declined, already waiting, ...: the try counts
    const c = await cutShort(tag, attempts + 1, attempts, `${task} was cut off when the app closed`);
    return output({ state: 'cut-short', tag, attempts: c.attempts, cutShortInARow: c.inARow });
  }
  await saved.set(`running:${tag}`, null);
  if (test) return output({ state: 'test', tag, wouldRun: task });
  if (r.stoppedBy === 'app-exit') {
    const c = await cutShort(tag, attempts + 1, attempts, `${task} was stopped when the app closed`);
    return output({ state: 'cut-short', tag, attempts: c.attempts, cutShortInARow: c.inARow });
  }
  // The host task ran to an outcome: the cut-short tries in a row start again from none.
  await forget(`cutShort:${tag}`);
  const last = (r.output ?? '').split('\n').filter((l) => l.startsWith('RESULT:')).at(-1) ?? '';
  const ended = !r.ok && !r.timedOut && !r.stoppedBy; // by itself, with an exit code of its own
  if (ended && r.exitCode === PersonMustLook) {
    await saved.set(`person:${tag}`, filesNow);
    log(`${task} says a person must look at ${tag}: ${last || 'see ' + r.log}`);
    await report(`${version} for ${PlatformName[platform]} needs a person: ${last.replace(/^RESULT:\s*/, '') || 'see ' + r.log}`);
    return output({ state: 'needs-person', tag, present: there, missing, result: last, log: r.log });
  }
  if (ended && r.exitCode === ConnectionFailed) {
    const failures = savedCount(`connection:${tag}`) + 1;
    await saved.set(`connection:${tag}`, failures);
    // Exit 6 is also a half-sent file GitHub never completed: only the RESULT text says which, and what a person can do.
    await saved.set(`lastReason:${tag}`, last.replace(/^RESULT:\s*/, '').trim() || `the connection to GitHub failed (see ${r.log})`);
    const free = failures <= FreeConnection;
    if (free) await saved.set(`attempts:${tag}`, attempts);
    log(`${tag}: the connection to GitHub failed; ${free ? `that try does not count (${failures} of ${FreeConnection} free)` : `it was the ${failures}th time, so this one counts`}: ${last || 'see ' + r.log}`);
    return output({ state: 'connection-failed', tag, attempts: free ? attempts : attempts + 1, connectionFailures: failures, result: last, log: r.log });
  }
  if (!r.ok) {
    throw new Error(`${task} failed for ${tag} (exit ${r.exitCode}${r.timedOut ? ', timed out' : ''}): ${last || 'see ' + r.log}`);
  }
  await forget(`connection:${tag}`);
  log(last || `${task} finished for ${tag}`);
  await report(`Released ${version} for ${PlatformName[platform]}`);
  return output({ state: 'ran', tag, result: last, seconds: r.seconds, log: r.log });
}

await main();
