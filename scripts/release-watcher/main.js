// The release watcher: one short look at GitHub per trigger. When the newest published Yawble release has none of this
// platform's files, it runs the team's release host task (scripts/release-platform.mjs --platform <platform>), which
// finds the same release, builds, signs and uploads. A release is tried at most maxAttempts times; after that the
// watcher leaves it for a person (and three failed runs in a row put a question in Needs you).
// Needs: the team's network allows api.github.com; the host task is on the team's list, set to Always allow.
import { settings, saved, log, output, report, hostTask, test } from 'yawble';

const Files = {
  mac: (v) => [`Yawble-${v}-mac-arm64.dmg`, `Yawble-${v}-mac-arm64.zip`, 'SHA256SUMS-mac'],
  linux: (v) => [`yawble-${v}-linux-x64.tar.gz`, 'SHA256SUMS-linux', 'SHA256SUMS-linux.sig'],
};
const Owns = {
  mac: (n) => n === 'SHA256SUMS-mac' || /-mac-[a-z0-9]+\.(dmg|zip)$/.test(n),
  linux: (n) => n === 'SHA256SUMS-linux' || n === 'SHA256SUMS-linux.sig' || /-linux-[a-z0-9]+\.tar\.gz$/.test(n),
};
const TagPattern = /^v\d{4}\.\d{2}\.\d{2}\.\d+$/;
const PlatformName = { mac: 'macOS', linux: 'Linux' };

async function main() {
  const platform = String(settings.platform ?? '').trim().toLowerCase();
  const task = String(settings.task ?? '').trim();
  const repo = String(settings.repo || 'djlsystems/Yawble').trim();
  const maxAttempts = Number(settings.maxAttempts) > 0 ? Number(settings.maxAttempts) : 3;
  if (!Files[platform]) throw new Error('set the platform setting to mac or linux');
  if (!task) throw new Error("set the task setting to the name of the team's release host task");

  const res = await fetch(`https://api.github.com/repos/${repo}/releases?per_page=10`, {
    headers: { Accept: 'application/vnd.github+json', 'User-Agent': 'yawble-release-watcher' },
    signal: AbortSignal.timeout(30_000),
  });
  if (!res.ok) throw new Error(`GitHub answered ${res.status} for ${repo}'s releases`);
  const releases = (await res.json())
    .filter((r) => !r.draft && !r.prerelease && TagPattern.test(r.tag_name ?? ''))
    .sort((a, b) => Date.parse(b.published_at) - Date.parse(a.published_at));
  const newest = releases[0];
  if (!newest) return output({ state: 'no-release' });

  const tag = newest.tag_name;
  const version = tag.slice(1);
  const names = (newest.assets ?? []).map((a) => a.name);
  const want = Files[platform](version);
  const mine = names.filter(Owns[platform]);
  if (want.every((n) => names.includes(n))) {
    if (!saved.get(`done:${tag}`, false)) {
      await saved.set(`done:${tag}`, true);
      log(`${tag} has its ${platform} files`);
    }
    return output({ state: 'done', tag });
  }
  if (mine.length > 0) {
    // Only some of this platform's files: a half-finished upload or one made by hand. A person looks; nothing is run.
    const note = `${tag} has only some ${platform} files (${mine.join(', ')}); left for a person`;
    if (saved.get(`partial:${tag}`, '') !== note) { await saved.set(`partial:${tag}`, note); log(note); await report(note); }
    return output({ state: 'partial', tag, present: mine });
  }

  const attempts = Number(saved.get(`attempts:${tag}`, 0));
  if (attempts >= maxAttempts) {
    if (!saved.get(`gave-up:${tag}`, false)) {
      await saved.set(`gave-up:${tag}`, true);
      await report(`Gave up on ${version} for ${PlatformName[platform]} after ${attempts} tries; left for a person`);
    }
    return output({ state: 'gave-up', tag, attempts });
  }
  await saved.set(`attempts:${tag}`, attempts + 1); // set first: a run that starts again after a restart counts too
  log(`${tag} has no ${platform} files: running ${task} (try ${attempts + 1} of ${maxAttempts})`);
  const r = await hostTask(task).run({ reason: `build, sign and upload the ${platform} files of Yawble ${tag}` });
  if (test) return output({ state: 'test', tag, wouldRun: task });
  const last = (r.output ?? '').split('\n').filter((l) => l.startsWith('RESULT:')).at(-1) ?? '';
  if (!r.ok) {
    throw new Error(`${task} failed for ${tag} (exit ${r.exitCode}${r.timedOut ? ', timed out' : ''}): ${last || 'see ' + r.log}`);
  }
  log(last || `${task} finished for ${tag}`);
  await report(`Released ${version} for ${PlatformName[platform]}`);
  return output({ state: 'ran', tag, result: last, seconds: r.seconds, log: r.log });
}

await main();
