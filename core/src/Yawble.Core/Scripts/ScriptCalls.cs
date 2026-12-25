using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Ops;

namespace Yawble.Core.Scripts;

/// <summary>What a script's tell needs of the bus: the bus engine in the app; tests fake it.</summary>
public interface IScriptTellBus
{
    /// <summary>Each team that can be told, with its agent members, the Manager first.</summary>
    Task<IReadOnlyList<ScriptTellTeam>> TargetsAsync(CancellationToken ct);

    /// <summary>Tells an agent member: a new deliverable. Throws <see cref="BusRefusal"/> when it cannot.</summary>
    Task<ScriptTellDelivery> TellAsync(string team, string member, string text, JsonObject extra, CancellationToken ct);

    /// <summary>How the deliverable ended for the told member ("team/name"); null while it goes on.</summary>
    Task<ScriptTellOutcome?> OutcomeAsync(long deliverable, string member, CancellationToken ct);
}

public sealed class BusScriptTells(BusEngine bus) : IScriptTellBus
{
    public Task<IReadOnlyList<ScriptTellTeam>> TargetsAsync(CancellationToken ct) => bus.ScriptTellTargetsAsync(ct);
    public Task<ScriptTellDelivery> TellAsync(string team, string member, string text, JsonObject extra, CancellationToken ct) => bus.ScriptTellAsync(team, member, text, extra, ct);
    public Task<ScriptTellOutcome?> OutcomeAsync(long deliverable, string member, CancellationToken ct) => bus.ScriptTellOutcomeAsync(deliverable, member, ct);
}

/// <summary>
/// The calls a script makes beyond its own run: tell an agent, call one of its team's integrations.
///
/// tell { member | team, text, wait, reply, timeoutSec, attach }:
/// - in its own team, any agent member; in another team, the Manager only, and only where the setting allows;
/// - the instruction says it comes from the script and its run, and whether the script waits;
/// - <c>reply</c> is the shape the closing summary must have ({ field: 'string' | 'number' | 'boolean' | 'any', nested
///   objects, [shape] for a list}); the reply is read as JSON and checked, and a mismatch is refused naming the field;
/// - <c>attach</c>: files the run can read, at most <see cref="MaxAttachments"/> of <see cref="MaxAttachmentBytes"/> each,
///   copied into the told team's documents, all or nothing (deleted again when the bus refuses the tell);
/// - a run may send at most its script's <c>max_tells</c>;
/// - a run started again after the app closed is handed the deliverable of the matching waiting tell the interrupted
///   run sent (same target, text, reply shape and attachments), each one once, and sends nothing for it;
/// - a Test run sends nothing: it returns the made-up reply given for the told member, or null.
///
/// integration.call { name, operation, args }: an operation of one of the team's integrations, made by the app as the
/// script's member, so no sign-in reaches the run. A Test run makes reads for real and logs a changing call as
/// "would call".
/// - a web API: one of its operations under the team's rule for it; the result is { status, body }. An operation the
///   rule asks first for waits for the person's approval in Needs you, as an agent's call does: approved, it is sent
///   and the call returns; declined, the call fails with the person's note. That wait does not count toward the
///   script's timeout, and the run's log says what it waits for. A run that ends withdraws its waiting request;
/// - a mailbox (an Email integration turned on for the team): list, get, search, thread, markRead, move or send, with the
///   arguments of <see cref="Yawble.Core.Email.MailOperations"/>; the result is the operation's own JSON (list:
///   { messages, cursorReset }). send goes under the team's send policy for the mailbox (IntegrationService.EmailSend.cs),
///   attaches files only from the run's readable folders, and writes "sent mail through ... to ...: subject" in the run's
///   log; a Test run's send writes "[test run] would send to &lt;recipients&gt;: &lt;subject&gt;" and sends nothing.
/// A name is a mailbox when one has it; "email:name" and "api:name" say which is meant when both have it.
///
/// hostTask.run { name, reason }: one of the team's host tasks (<see cref="IScriptHostTasks"/>), asked for as the
/// script's member under the rules an agent of the team has. The call waits for the person where the task asks first
/// and for the run to end, and gives its outcome; that time does not count toward the script's timeout. The script can
/// give the task's name and a reason, nothing else. A Test run starts nothing: it logs "would run" and returns null.
///
/// heavyWork.begin { what } and heavyWork.end: the app's heavy-work lease, the one the agents take before a build or a
/// test suite (<see cref="HeavyWork"/>).
/// - begin answers once the run holds the lease: at once when a place is free, else after its turn in the queue. The
///   time it waits there does not count toward the script's timeout.
/// - end gives it back. So does the run's end, however it ends (it finished, failed, timed out, was stopped, or the
///   app closed): the lease is never left held by a run that is gone.
/// - A begin inside a begin of the same run holds the one lease; it is given back at the last end.
/// - A lease held past the lease's own limit goes to the next in line, and the run's log says so.
/// - A Test run takes no lease.
/// </summary>
public sealed class ScriptCalls(IScriptTellBus bus, ScriptStore store, IScriptApi? api, Func<string, string?> teamDocuments, Func<bool> tellOtherTeams,
    Func<ScriptUse, IReadOnlyList<string>> readableRoots, TimeProvider? clock = null, ITeamMailboxes? mailboxes = null) : IScriptCalls
{
    public static readonly TimeSpan DefaultTellTimeout = TimeSpan.FromHours(24);

    /// <summary>The most files one tell attaches.</summary>
    public const int MaxAttachments = 20;

    /// <summary>The largest file a tell attaches (100 MB).</summary>
    public const long MaxAttachmentBytes = 100L * 1024 * 1024;

    /// <summary>How often a waiting tell's deliverable is looked at.</summary>
    public TimeSpan PollEvery { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The team's host tasks. In the app they are made after the script runner, so they come as a task: a call waits for
    /// them. Null: there are none on this computer, and hostTask.run is refused.
    /// </summary>
    public Task<IScriptHostTasks?> HostTasks { get; init; } = Task.FromResult<IScriptHostTasks?>(null);

    /// <summary>The heavy-work lease; null: there is none to take here, and heavyWork runs its work at once.</summary>
    public IScriptHeavyWork? HeavyWork { get; init; }

    /// <summary>What an integration's name stands for in the scripts of a team (by id): a team move may have renamed one. Null: every name is as written.</summary>
    public Func<long, string, Yawble.Core.Integrations.ScriptName>? NameFor { get; init; }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConditionalWeakTable<ScriptRunContext, RunState> _runs = [];

    /// <summary>What one run has told so far.</summary>
    private sealed class RunState
    {
        public int Tells;
        public int WaitingTells;
        public List<ScriptTellRow>? Earlier;      // the interrupted run's waiting tells not yet handed over
        public int Heavy;                         // heavyWork calls that began and have not ended
        public CancellationTokenRegistration HeavyEnds; // gives the lease back when the run ends
        public readonly HashSet<string> Renamed = []; // the renamed integrations the run's log has named
        public readonly Lock Lock = new();
    }

    public bool Knows(string method) => method is "tell" or "integration.call" or "hostTask.run" or "heavyWork.begin" or "heavyWork.end";

    public Task<JsonNode?> CallAsync(ScriptRunContext run, string method, JsonObject args, IScriptWaits waits, CancellationToken ct) => method switch
    {
        "tell" => TellAsync(run, args, waits, ct),
        "integration.call" => IntegrationAsync(run, args, waits, ct),
        "hostTask.run" => HostTaskAsync(run, args, waits, ct),
        "heavyWork.begin" => HeavyBeginAsync(run, args, waits, ct),
        "heavyWork.end" => HeavyEndAsync(run),
        _ => throw new ScriptRefusal($"'{method}' is not a call a script can make"),
    };

    // ------------------------------------------------------------------ tell

    private async Task<JsonNode?> TellAsync(ScriptRunContext run, JsonObject args, IScriptWaits waits, CancellationToken ct)
    {
        var script = run.Script;
        var text = Text(args, "text")?.Trim() is { Length: > 0 } t ? t : throw new ScriptRefusal("a tell needs its text");
        var wait = args["wait"] is JsonValue w && w.TryGetValue<bool>(out var b) && b;
        var shape = args["reply"];
        if (shape is not null && ShapeProblem(shape) is { } bad) throw new ScriptRefusal("the reply shape is not one: " + bad);
        var timeout = args["timeoutSec"] is JsonValue ts && ts.TryGetValue<double>(out var sec) && sec > 0 ? TimeSpan.FromSeconds(sec) : DefaultTellTimeout;
        var files = (args["attach"] as JsonArray)?.Select(f => f is JsonValue v && v.TryGetValue<string>(out var p) ? p : throw new ScriptRefusal("attach is a list of file paths")).ToList() ?? [];

        var (team, member) = await TargetAsync(script, Text(args, "team"), Text(args, "member"), ct);
        var state = _runs.GetValue(run, _ => new RunState());
        lock (state.Lock)
        {
            if (state.Tells >= script.MaxTells) throw new ScriptRefusal($"this run already sent {script.MaxTells} tells, the most a run of this script may send");
            state.Tells++;
        }

        if (run.Test)
            return run.TellReplies?[member]?.DeepClone() is { } made ? Reply(made is JsonValue mv && mv.TryGetValue<string>(out var s) ? s : made.ToJsonString(), shape) : null;

        if (files.Count > MaxAttachments)
            throw new ScriptRefusal($"tell attaches {files.Count} files; the most is {MaxAttachments}; nothing was sent");
        var attachments = files.Select(f => Readable(script, f)).ToList();
        foreach (var (file, full) in files.Zip(attachments))
            if (new FileInfo(full).Length > MaxAttachmentBytes)
                throw new ScriptRefusal($"'{file}' is larger than {MaxAttachmentBytes / 1024 / 1024} MB, the most tell attaches; nothing was sent");
        long deliverable;
        if (wait && Earlier(run, state, Fingerprint(team, member, text, shape, attachments)) is { } open)
        {
            deliverable = open.Deliverable;
            Record(run, state, open.Fingerprint, deliverable, team, member);
        }
        else
        {
            IReadOnlyList<string> copies = [];
            if (attachments.Count > 0)
            {
                var docs = teamDocuments(team) ?? throw new ScriptRefusal($"the team {team} has no documents folder to attach files in; nothing was sent");
                try { copies = Ui.Attachments.Copy(docs, attachments, _clock); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new ScriptRefusal($"attaching the files failed: {e.Message}; nothing was sent"); }
            }
            var instruction = $"From the script {script.Name} of {script.Team} (script run {run.RunId}). "
                + (wait ? "The script waits for this deliverable to end and reads its closing summary." : "The script goes on without waiting.")
                + "\n\n" + text
                + (copies.Count > 0 ? "\n\n" + AttachmentsText(copies) : "")
                + (shape is null ? "" : "\n\n" + ReplyInstruction(shape));
            var extra = new JsonObject { ["script"] = new JsonObject { ["script"] = script.Key, ["team"] = script.Team, ["member"] = script.Member, ["run"] = run.RunId, ["wait"] = wait } };
            try { deliverable = (await bus.TellAsync(team, member, instruction, extra, ct)).Deliverable; }
            catch (BusRefusal e)
            {
                foreach (var copy in copies)
                    try { File.Delete(copy); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
                throw new ScriptRefusal(e.Message);
            }
            if (wait) Record(run, state, Fingerprint(team, member, text, shape, attachments), deliverable, team, member);
        }
        if (!wait) return new JsonObject { ["deliverable"] = deliverable };

        using var waiting = waits.Waiting();
        var deadline = _clock.GetUtcNow() + timeout;
        while (true)
        {
            if (await bus.OutcomeAsync(deliverable, $"{team}/{member}", ct) is { } outcome)
            {
                if (outcome.Outcome != ScriptTellOutcome.Done)
                    throw new ScriptRefusal($"{member} of {team} did not finish deliverable {deliverable} ({outcome.Outcome}): {outcome.Text ?? "no reason given"}");
                return Reply(outcome.Text ?? "", shape);
            }
            if (_clock.GetUtcNow() >= deadline) throw new ScriptRefusal($"{member} of {team} did not finish deliverable {deliverable} within {(int)timeout.TotalSeconds} s");
            await Task.Delay(PollEvery, ct);
        }
    }

    /// <summary>Who a tell goes to: a member of the script's team by name, or another team's Manager.</summary>
    private async Task<(string Team, string Member)> TargetAsync(ScriptUse script, string? team, string? member, CancellationToken ct)
    {
        var targets = await bus.TargetsAsync(ct);
        var other = !string.IsNullOrWhiteSpace(team) && !TeamNames.Same(team, script.Team);
        var found = TeamNames.Find(targets, t => t.Team, other ? team : script.Team)
            ?? throw new ScriptRefusal(TeamNames.NotFound(other ? team : script.Team, targets.Select(t => t.Team)) + " (to tell)");
        if (!other)
        {
            if (string.IsNullOrWhiteSpace(member)) throw new ScriptRefusal("a tell names a member of the team, or { team } for another team's Manager");
            var name = found.Members.FirstOrDefault(m => string.Equals(m, member, StringComparison.OrdinalIgnoreCase))
                ?? throw new ScriptRefusal($"{found.Team} has no agent member named '{member}' (its agents: {string.Join(", ", found.Members)})");
            return (found.Team, name);
        }
        if (!tellOtherTeams()) throw new ScriptRefusal($"telling another team ({found.Team}) is turned off in Settings; nothing was sent");
        var manager = found.Members.FirstOrDefault() ?? throw new ScriptRefusal($"{found.Team} has no agent to tell");
        if (!string.IsNullOrWhiteSpace(member) && !string.Equals(member, manager, StringComparison.OrdinalIgnoreCase))
            throw new ScriptRefusal($"a script tells another team through its Manager ({manager}), not {member}");
        return (found.Team, manager);
    }

    /// <summary>A file a run may attach: a full path inside a folder its script's member can read, not through a link.</summary>
    private string Readable(ScriptUse script, string file)
    {
        string full;
        try { full = Path.GetFullPath(file); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { throw new ScriptRefusal($"'{file}' is not a file path"); }
        if (!Path.IsPathFullyQualified(file)) throw new ScriptRefusal($"attach needs the file's full path, not '{file}'");
        foreach (var root in readableRoots(script))
        {
            var relative = Path.GetRelativePath(root, full);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) || relative == ".") continue;
            if (PathLinks.FirstLink(root, relative) is not null) throw new ScriptRefusal($"'{file}' goes through a link, which is not followed");
            if (!File.Exists(full)) throw new ScriptRefusal($"there is no file {file} to attach");
            return full;
        }
        throw new ScriptRefusal($"'{file}' is not in a folder this script can read, so it cannot be attached");
    }

    private ScriptTellRow? Earlier(ScriptRunContext run, RunState state, string fingerprint)
    {
        if (run.RestartOf is not { } interrupted) return null;
        lock (state.Lock)
        {
            state.Earlier ??= [.. store.TellsOf(interrupted)];
            var at = state.Earlier.FindIndex(t => t.Fingerprint == fingerprint);
            if (at < 0) return null;
            var match = state.Earlier[at];
            state.Earlier.RemoveAt(at);
            return match;
        }
    }

    private void Record(ScriptRunContext run, RunState state, string fingerprint, long deliverable, string team, string member)
    {
        int ordinal;
        lock (state.Lock) ordinal = state.WaitingTells++;
        store.TellSent(run.RunId, ordinal, fingerprint, deliverable, team, member);
    }

    /// <summary>What makes two tells the same tell: who, the text, the reply shape, and each attachment's name and content.</summary>
    public static string Fingerprint(string team, string member, string text, JsonNode? shape, IReadOnlyList<string> attachments)
    {
        var sb = new StringBuilder().Append(team.ToLowerInvariant()).Append('\x1f').Append(member.ToLowerInvariant()).Append('\x1f').Append(text)
            .Append('\x1f').Append(shape?.ToJsonString() ?? "");
        foreach (var file in attachments)
        {
            using var stream = File.OpenRead(file);
            sb.Append('\x1f').Append(Path.GetFileName(file)).Append(':').Append(Convert.ToHexString(SHA256.HashData(stream)));
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    // ------------------------------------------------------------------ the reply shape

    public static string ReplyInstruction(JsonNode shape) =>
        "Reply: when you are done, give as your closing summary exactly one JSON object of this shape and nothing else (no prose around it), "
        + "with every field present:\n" + shape.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    /// <summary>The reply as the script gets it: the text, or with a shape the JSON in it, checked.</summary>
    public static JsonNode? Reply(string text, JsonNode? shape)
    {
        if (shape is null) return JsonValue.Create(text);
        var start = text.IndexOfAny(['{', '[']);
        var end = text.LastIndexOfAny(['}', ']']);
        JsonNode? value;
        try { value = start >= 0 && end > start ? JsonNode.Parse(text[start..(end + 1)]) : throw new JsonException(); }
        catch (JsonException) { throw new ScriptRefusal("the reply is not the JSON the script asked for: " + (text.Length > 200 ? text[..200] + "…" : text)); }
        if (Mismatch(value, shape, "reply") is { } problem) throw new ScriptRefusal("the reply does not have the shape the script asked for: " + problem);
        return value;
    }

    private static readonly string[] Leaves = ["string", "number", "boolean", "any"];

    /// <summary>What is wrong with a shape as written in a script; null when it is one.</summary>
    public static string? ShapeProblem(JsonNode shape) => shape switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) && Leaves.Contains(s) => null,
        JsonValue v => $"'{v.ToJsonString()}' is not string, number, boolean or any",
        JsonArray { Count: 1 } a when a[0] is { } item => ShapeProblem(item),
        JsonArray => "a list is written [shape of one item]",
        JsonObject o => o.Select(p => p.Value is null ? $"{p.Key} has no shape" : ShapeProblem(p.Value)).FirstOrDefault(p => p is not null),
        _ => "it is empty",
    };

    /// <summary>The first place a value does not fit a shape ("reply.items[2].name is not a string"); null when it fits.</summary>
    public static string? Mismatch(JsonNode? value, JsonNode shape, string at)
    {
        switch (shape)
        {
            case JsonValue leaf:
                var kind = value?.GetValueKind();
                return leaf.GetValue<string>() switch
                {
                    "any" => null,
                    "string" => kind == JsonValueKind.String ? null : $"{at} is not a string",
                    "number" => kind == JsonValueKind.Number ? null : $"{at} is not a number",
                    _ => kind is JsonValueKind.True or JsonValueKind.False ? null : $"{at} is not true or false",
                };
            case JsonArray list:
                if (value is not JsonArray items) return $"{at} is not a list";
                for (var i = 0; i < items.Count; i++)
                    if (Mismatch(items[i], list[0]!, $"{at}[{i}]") is { } inner) return inner;
                return null;
            case JsonObject fields:
                if (value is not JsonObject o) return $"{at} is not an object";
                foreach (var (name, fieldShape) in fields)
                {
                    if (!o.ContainsKey(name)) return $"{at}.{name} is missing";
                    if (Mismatch(o[name], fieldShape!, $"{at}.{name}") is { } inner) return inner;
                }
                return null;
            default:
                return null;
        }
    }

    // ------------------------------------------------------------------ host tasks

    private async Task<JsonNode?> HostTaskAsync(ScriptRunContext run, JsonObject args, IScriptWaits waits, CancellationToken ct)
    {
        var name = Text(args, "name")?.Trim() is { Length: > 0 } n ? n : throw new ScriptRefusal("hostTask(name) needs the host task's name");
        if (args.Select(a => a.Key).FirstOrDefault(k => k is not ("name" or "reason")) is { } extra)
            throw new ScriptRefusal($"a host task takes only a reason, not '{extra}': the person defined its program, its arguments and its environment");
        if (args["reason"] is not (null or JsonValue) || (args["reason"] is JsonValue r && !r.TryGetValue<string>(out _)))
            throw new ScriptRefusal("a host task's reason is one line of text");
        var tasks = await HostTasks.WaitAsync(ct) ?? throw new ScriptRefusal("host tasks are not available on this computer");
        if (!run.Test) return await tasks.RunAsync(run, name, Text(args, "reason"), waits, ct);
        // A Test run starts nothing on the computer: it says what a live run would start.
        var names = tasks.Names(run.Script.TeamId);
        if (!names.Contains(name, StringComparer.Ordinal))
            throw new ScriptRefusal($"there is no host task named '{name}' for {run.Script.Team}. Host tasks: {(names.Count == 0 ? "none" : string.Join(", ", names))}.");
        store.AppendLog(run.RunId, $"[test run] would run the host task {name}\n");
        return null;
    }

    // ------------------------------------------------------------------ heavy work

    private async Task<JsonNode?> HeavyBeginAsync(ScriptRunContext run, JsonObject args, IScriptWaits waits, CancellationToken ct)
    {
        if (run.Test || HeavyWork is not { } lease) return null;
        var what = Text(args, "what")?.Trim() is { Length: > 0 } named ? named : $"the script {run.Script.Name}";
        var state = _runs.GetValue(run, _ => new RunState());
        lock (state.Lock)
        {
            // The run's end gives the lease back, whatever the script did: registered once, before the lease is asked for.
            if (state.Heavy++ == 0) state.HeavyEnds = ct.Register(() => _ = lease.ReleaseAsync(run.RunId));
        }
        try
        {
            var ticket = await lease.AcquireAsync(run.Script, run.RunId, what, why => store.AppendLog(run.RunId, $"[yawble] {why}\n"), ct);
            ct.ThrowIfCancellationRequested(); // the run ended as the lease was asked for: it is given back below
            if (ticket.Held) return null;
            store.AppendLog(run.RunId, $"[yawble] waiting for the heavy-work lease (position {ticket.Position})\n");
            using (waits.Waiting()) await ticket.Turn.WaitAsync(ct);
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Its place was given up (an end, or another call's failure) before its turn came.
            await HeavyEndAsync(run);
            throw new ScriptRefusal("the heavy-work lease was given up before it was this run's turn");
        }
        catch
        {
            await HeavyEndAsync(run);
            throw;
        }
    }

    private async Task<JsonNode?> HeavyEndAsync(ScriptRunContext run)
    {
        if (run.Test || HeavyWork is not { } lease) return null;
        var state = _runs.GetValue(run, _ => new RunState());
        CancellationTokenRegistration ends;
        lock (state.Lock)
        {
            if (state.Heavy == 0 || --state.Heavy > 0) return null;
            ends = state.HeavyEnds;
            state.HeavyEnds = default;
        }
        await ends.DisposeAsync();
        await lease.ReleaseAsync(run.RunId);
        return null;
    }

    // ------------------------------------------------------------------ integrations

    private async Task<JsonNode?> IntegrationAsync(ScriptRunContext run, JsonObject args, IScriptWaits waits, CancellationToken ct)
    {
        var script = run.Script;
        var name = Text(args, "name") ?? throw new ScriptRefusal("integration(name) needs the integration's name");
        var operation = Text(args, "operation") ?? throw new ScriptRefusal("call(operation, args) needs the operation's name");
        var callArgs = args["args"] as JsonObject ?? [];
        // A Test run is a dry run to the integrations: a read is made, a changing call is not sent.
        var caller = new Yawble.Core.Integrations.ScriptCaller(script.Team, script.Member, run.RunId, DryRun: run.Test)
        {
            Script = script.Name,
            // An operation that asks first waits for the person: not the script's own time, and said in the run's log.
            Waiting = waits.Waiting,
            Said = what => store.AppendLog(run.RunId, $"[yawble] {what}\n"),
            // A mailbox send attaches files only from where a tell may: the team's documents and the folders granted to the script or its team.
            AttachRoots = readableRoots(script),
        };
        // Before anything looks the name up: a name a team move changed is that entry, or refused when it was removed.
        var shown = name;
        if (NameFor?.Invoke(script.TeamId, name) is { Alias: { } alias } read)
        {
            if (read.Removed) throw new ScriptRefusal(read.RemovedText);
            (name, shown) = (read.Name, read.Shown!);
            var line = $"{alias} → {shown}";
            var state = _runs.GetValue(run, _ => new RunState());
            bool first;
            lock (state.Lock) first = state.Renamed.Add(line);
            if (first) store.AppendLog(run.RunId, $"[yawble] {line}\n");
        }
        if (await IsMailboxAsync(name, ct)) return await MailboxAsync(run, caller, name, shown, operation, callArgs, ct);
        if (api is null) throw new ScriptRefusal("integrations are not available on this computer");
        ScriptApiResult result;
        try { result = await api.CallAsync(caller, name, operation, (JsonObject)callArgs.DeepClone(), ct); }
        catch (ScriptApiRefusedException e) { throw new ScriptRefusal(e.Message); }
        if (!result.Sent)
        {
            store.AppendLog(run.RunId, $"[test run] would call {shown} {operation} {callArgs.ToJsonString(Plain)}"
                + (result.Asks ? " (a live run waits for the person's approval first)" : "") + "\n");
            return null;
        }
        JsonNode? body = JsonValue.Create(result.Body);
        if (result.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase))
            try { body = JsonNode.Parse(result.Body); } catch (JsonException) { }
        return new JsonObject { ["status"] = result.Status, ["body"] = body };
    }

    private const string MailboxPrefix = "email:";

    /// <summary>Whether the name is a mailbox's: written "email:name", or a mailbox has it and it is not written "api:name".</summary>
    private async Task<bool> IsMailboxAsync(string name, CancellationToken ct)
    {
        if (mailboxes is null) return false;
        var n = name.TrimStart();
        if (n.StartsWith(MailboxPrefix, StringComparison.OrdinalIgnoreCase)) return true;
        return !n.StartsWith("api:", StringComparison.OrdinalIgnoreCase) && await mailboxes.ExistsAsync(name, ct);
    }

    /// <summary>One mailbox operation: the result is the operation's own JSON; a refusal, a bad argument or a mail failure is the call's error.</summary>
    private async Task<JsonNode?> MailboxAsync(ScriptRunContext run, Yawble.Core.Integrations.ScriptCaller caller, string name, string shown, string operation, JsonObject callArgs, CancellationToken ct)
    {
        MailboxResult result;
        try { result = await mailboxes!.CallAsync(caller, name, operation, (JsonObject)callArgs.DeepClone(), ct); }
        catch (ScriptApiRefusedException e) { throw new ScriptRefusal(e.Message); }
        catch (Yawble.Core.Email.MailException e) { throw new ScriptRefusal($"{shown} {operation}: {e.Message}"); }
        catch (ArgumentException e) { throw new ScriptRefusal($"{shown} {operation}: {e.Message}"); }
        if (!result.Sent)
        {
            // a send says who it would go to and its subject; any other changing call its arguments
            store.AppendLog(run.RunId, result.Would is { } would ? $"[test run] {would}\n" : $"[test run] would call {shown} {operation} {callArgs.ToJsonString(Plain)}\n");
            return null;
        }
        return result.Value;
    }

    /// <summary>The instruction's closing lines naming the attached copies (in the team's documents) for the agent to open.</summary>
    internal static string AttachmentsText(IReadOnlyList<string> copies)
    {
        if (copies.Count == 0) return "";
        var sb = new System.Text.StringBuilder(copies.Count == 1
            ? "The script attached a file, copied into the team's documents. Open it with your file-reading tool:"
            : $"The script attached {copies.Count} files, copied into the team's documents. Open each with your file-reading tool:");
        foreach (var c in copies) sb.Append("\n- ").Append(c).Append(IsHeif(c) ? $" ({HeifNote})" : "");
        return sb.ToString();
    }

    /// <summary>
    /// Whether a file is a HEIC/HEIF image (by its extension). These are attached as they are: .NET has no HEIF decoder, and
    /// Windows decodes HEIF only with the optional HEIF and HEVC extensions from the Store. The instruction says so.
    /// </summary>
    internal static bool IsHeif(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".heic" or ".heif" or ".hif";

    /// <summary>What the instruction adds after a HEIC/HEIF attachment.</summary>
    internal const string HeifNote = "a HEIC/HEIF image, copied as it is (not converted to JPEG); an agent's image tools may not open it";

    /// <summary>JSON as a person reads it in a log (no escapes for + or non-ASCII letters).</summary>
    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string? Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
