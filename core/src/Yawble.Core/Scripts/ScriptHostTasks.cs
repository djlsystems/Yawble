using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Tasks;

namespace Yawble.Core.Scripts;

/// <summary>What a script's hostTask needs of the app: its team's host tasks. <see cref="HostTaskScriptRuns"/> in the app; tests fake it.</summary>
public interface IScriptHostTasks
{
    /// <summary>The names of the team's host tasks.</summary>
    IReadOnlyList<string> Names(long teamId);

    /// <summary>
    /// Asks for a run of one of the team's host tasks as the script's member, waits for the person where the task asks
    /// first, waits for the run to end, and gives its outcome. Throws <see cref="ScriptRefusal"/> when nothing ran.
    /// </summary>
    Task<JsonNode?> RunAsync(ScriptRunContext run, string name, string? reason, IScriptWaits waits, CancellationToken ct);
}

/// <summary>
/// A script run's host tasks over <see cref="HostTaskService"/>: a run is asked for exactly as an agent of the team asks
/// (<see cref="HostTaskService.RequestAsync"/>), as the script's member. The same preconditions (the clean base branch
/// of the person's checkout), the same approval (the person's Run once or Always in Needs you, pinned to what will
/// execute; a standing approval starts it at once), the same limits (one run of a task and of a checkout at a time, an
/// allowed run waiting its turn while another holds them, the
/// pause after a decline, the asks per team per hour). The script names the task and may give a reason; nothing else.
///
/// - Where an agent is answered at once and woken later, the script's call waits: for the person, then for the run.
///   That time does not count toward the script's timeout; the task has its own time limit.
/// - The outcome: { task, run, ok, exitCode, timedOut, stoppedBy, seconds, commit, output, outputCut, log, checkAfter,
///   missingEnv, checkoutMoved, checkoutDirty }. <c>ok</c> is an exit code of 0 with no timeout and no stop;
///   <c>output</c> is the last <see cref="TailLines"/> lines, <c>log</c> the file with all of it.
/// - Nothing ran (refused, declined, a request closed, a run refused at its start): the call fails with the reason.
/// - The script run ends while its request still waits for the person: the request is withdrawn, so the person is
///   not asked to start something nothing waits for. A task already started runs to its end.
/// </summary>
public sealed class HostTaskScriptRuns(HostTaskService tasks, ScriptStore scripts) : IScriptHostTasks
{
    /// <summary>How many lines of the task's output the outcome holds (the log file has all of it).</summary>
    public const int TailLines = 40;

    /// <summary>How often a waiting request is looked at.</summary>
    public TimeSpan PollEvery { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long an approved request is given to show its run.</summary>
    public TimeSpan RunAppears { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>What <see cref="RunAppears"/> is measured on (tests set their own).</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Why a request a script run left waiting is closed.</summary>
    public const string RunEnded = "the script run that asked for it ended";
    public const string AppRestarted = "the app restarted, and the script run that asked for it is gone";

    /// <summary>The requester a script's runs are recorded under: its member, as "Team/Member".</summary>
    public static string Requester(ScriptUse script) => $"{script.Team}/{script.Member}";

    /// <summary>Whether a requester ("Team/Member") is a script's member: its outcome is read by its own call, so nobody is woken with it.</summary>
    public bool IsScript(string requester) => scripts.OfQualifiedMember(requester) is not null;

    /// <summary>
    /// At the app's start: every request a script run left waiting is withdrawn. The run that asked is gone; one that
    /// starts again from the top asks again.
    /// </summary>
    public int WithdrawLeftOver()
    {
        var withdrawn = 0;
        foreach (var ask in tasks.Store.PendingAsks())
            if (IsScript(ask.Member) && tasks.WithdrawAsk(ask.Id, AppRestarted)) withdrawn++;
        return withdrawn;
    }

    public IReadOnlyList<string> Names(long teamId) => [.. tasks.Store.Tasks(teamId).Select(t => t.Def.Name)];

    public async Task<JsonNode?> RunAsync(ScriptRunContext run, string name, string? reason, IScriptWaits waits, CancellationToken ct)
    {
        var script = run.Script;
        var requester = Requester(script);
        var why = string.IsNullOrWhiteSpace(reason) ? $"The script {script.Name} runs it (script run {run.RunId})." : $"{reason.Trim()} (the script {script.Name}, script run {run.RunId})";
        TaskRequestResult asked;
        try { asked = await tasks.RequestAsync(script.TeamId, name, why, requester, 0, 0, ct, reuse: false); }
        catch (ArgumentException e) { throw new ScriptRefusal(e.Message); }
        switch (asked.Kind)
        {
            case RequestKind.Started:
            case RequestKind.Queued: // waits for the run ahead of it, then runs
                using (waits.Waiting()) return await OutcomeAsync(asked.RunId!.Value, ct);
            case RequestKind.Asked:
                break;
            case RequestKind.AlreadyWaiting:
                throw new ScriptRefusal($"the host task {name} already waits for the person's answer to an earlier request (request {asked.AskId}); it was not asked for again");
            default:
                throw new ScriptRefusal(Plain(asked.Text));
        }

        using var waiting = waits.Waiting();
        var askId = asked.AskId!.Value;
        scripts.AppendLog(run.RunId, $"[yawble] the host task {name} waits for the person's approval in Needs you (request {askId})\n");
        try
        {
            while (true)
            {
                var ask = tasks.Store.Ask(askId) ?? throw new ScriptRefusal($"the request for the host task {name} is gone (the task or the team was removed); nothing ran");
                if (ask.State == "approved") break;
                if (ask.State != "pending")
                {
                    var note = ask.Note?.Trim() ?? "";
                    if (!note.StartsWith(Stale, StringComparison.Ordinal))
                        throw new ScriptRefusal($"the person declined the host task {name} (request {askId}){(note.Length > 0 ? ": " + note : "")}; nothing ran");
                    // Closed because what would run changed while it waited: the fresh request that replaces it is this run's too.
                    if (note == HostTaskService.ReplacedNote && await ReplacementAsync(ask, requester, ct) is { } fresh)
                    {
                        askId = fresh.Id;
                        scripts.AppendLog(run.RunId, $"[yawble] the host task {name} changed while its request waited; a new request shows what changed (request {askId})\n");
                        continue;
                    }
                    throw new ScriptRefusal($"the request for the host task {name} (request {askId}) was closed and nothing ran: {note[Stale.Length..].Trim()}");
                }
                await Task.Delay(PollEvery, ct);
            }
        }
        catch (OperationCanceledException)
        {
            tasks.WithdrawAsk(askId, RunEnded);
            throw;
        }

        // Approved: its run is recorded an instant after the request is closed.
        var given = new ElapsedWait(Clock, RunAppears);
        TaskRunRow? started;
        while ((started = tasks.Store.RunOfAsk(askId)) is null)
        {
            if (given.Over) throw new ScriptRefusal($"the person approved the host task {name} (request {askId}), but it did not start");
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        }
        return await OutcomeAsync(started.Id, ct);
    }

    private const string Stale = "stale:";

    /// <summary>The fresh request that replaces one closed as changed (it is made an instant after the old one is closed); null when none comes.</summary>
    private async Task<TaskAskRow?> ReplacementAsync(TaskAskRow closed, string requester, CancellationToken ct)
    {
        var given = new ElapsedWait(Clock, RunAppears);
        while (true)
        {
            var fresh = tasks.Store.PendingAsks(closed.TeamId)
                .FirstOrDefault(a => a.TaskId == closed.TaskId && a.Id > closed.Id && string.Equals(a.Member, requester, StringComparison.OrdinalIgnoreCase));
            if (fresh is not null || given.Over) return fresh;
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        }
    }

    /// <summary>Waits for a run to end and gives its outcome; a run that was refused at its start, or that never started, fails the call.</summary>
    private async Task<JsonNode?> OutcomeAsync(long runId, CancellationToken ct)
    {
        await tasks.WaitForRunAsync(runId).WaitAsync(ct);
        var r = tasks.Store.Run(runId) ?? throw new ScriptRefusal($"the host task's run {runId} is not recorded");
        if (r.State == "not-run" || (r.State == "refused" && r.NotRunReason is not null && r.MissingEnv is null))
            throw new ScriptRefusal($"the host task {r.TaskName} (run {r.Id}) did not run: {r.NotRunReason ?? "it left the queue"}");
        if (r.State == "refused")
            throw new ScriptRefusal(r.MissingEnv is { Length: > 0 } missing
                ? $"the host task {r.TaskName} did not run: a variable it takes from a Connection cannot be read ({missing}). The person fixes the Connection in Settings > Integrations > Connections, or the task."
                : $"the host task {r.TaskName} did not run: its checkout moved to another commit or was no longer clean between the decision and the start");
        if (r.State == "interrupted") throw new ScriptRefusal($"the host task {r.TaskName} (run {r.Id}) was {HostTaskRunText.Interrupted}");
        if (r.ExitCode is null && !r.TimedOut && r.KilledBy is null)
            throw new ScriptRefusal($"the host task {r.TaskName} (run {r.Id}) could not start; the log 'Programs run on this computer' has the run");
        var def = r.TaskId is { } id ? tasks.Store.TaskById(id)?.Def : null;
        return new JsonObject
        {
            ["task"] = r.TaskName,
            ["run"] = r.Id,
            ["ok"] = r.ExitCode == 0 && !r.TimedOut && r.KilledBy is null,
            ["exitCode"] = r.ExitCode,
            ["timedOut"] = r.TimedOut,
            ["stoppedBy"] = r.KilledBy,
            ["seconds"] = Seconds(r),
            ["commit"] = r.CommitSha,
            ["output"] = HostTaskService.ReadTail(r.LogPath, TailLines),
            ["outputCut"] = r.Truncated,
            ["log"] = r.LogPath,
            ["checkAfter"] = def?.CheckAfter,
            ["missingEnv"] = r.MissingEnv,
            ["checkoutMoved"] = r.HeadAfter is not null && r.CommitSha is not null && r.HeadAfter != r.CommitSha,
            ["checkoutDirty"] = r.DirtyAfter == true,
        };
    }

    private static double? Seconds(TaskRunRow r) =>
        r.EndedAt is { } e && DateTimeOffset.TryParse(e, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var end)
        && DateTimeOffset.TryParse(r.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start)
            ? Math.Round((end - start).TotalSeconds, 1) : null;

    /// <summary>The service's answer without its leading word ("refused: task build: ..." is "task build: ...").</summary>
    private static string Plain(string text)
    {
        if (!text.StartsWith("refused: ", StringComparison.Ordinal)) return text;
        var said = text["refused: ".Length..];
        return said.StartsWith("task ", StringComparison.Ordinal) ? "the host " + said : said.Replace("no task named", "no host task named", StringComparison.Ordinal);
    }
}
