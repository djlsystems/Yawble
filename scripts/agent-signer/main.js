// The yawble-agent checksum signer: on each trigger it runs the team's host task (scripts/agent-checksums-sign.mjs,
// outside the sandbox), which looks at djlsystems/Yawble-agent's staging drafts itself (drafts need the person's gh
// sign-in, which this sandbox does not have) and signs at most one sealed draft per run. This script passes on the
// host task's REPORT lines with report(): one per draft handled, none when there was nothing to do.
// Needs: the host task named in the task setting on the team's list, set to Always allow. No network.
import { settings, log, output, report, hostTask, test } from 'yawble';

async function main() {
  const task = String(settings.task || 'agent-checksums-sign').trim();
  const r = await hostTask(task).run({ reason: 'sign the SHA256SUMS of a sealed yawble-agent staging draft, if one waits' });
  if (test || r == null) return output({ state: 'test', wouldRun: task });
  if (r.stoppedBy === 'app-exit') return output({ state: 'cut-short', task });
  const lines = (r.output ?? '').split('\n');
  const result = lines.filter((l) => l.startsWith('RESULT:')).at(-1) ?? '';
  const reports = lines.filter((l) => l.startsWith('REPORT: ')).map((l) => l.slice('REPORT: '.length).trim());
  for (const line of reports) await report(line);
  if (!r.ok) throw new Error(`${task} failed (exit ${r.exitCode}${r.timedOut ? ', timed out' : ''}): ${result || 'see ' + r.log}`);
  if (reports.length > 0) log(result);
  return output({ state: reports.length > 0 ? 'handled' : 'nothing', reports, result });
}

await main();
