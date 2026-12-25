using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Connections;
using Yawble.Core.Email;
using Yawble.Core.Ipc;
using Yawble.Core.Storage;

namespace Yawble.Core.Integrations;

/// <summary>An Email integration as the app lists it: its name, the email Connection it signs in with (null when removed), and who it is offered to.</summary>
public sealed record EmailIntegrationView(long Id, string Name, long? ConnectionId, string? Connection, bool EnabledAll, IReadOnlyList<long> TeamIds);

/// <summary>
/// What a mailbox operation gave: its result as JSON, or <see cref="Sent"/> false for a dry run's changing operation, which is not performed.
/// <see cref="Would"/>: what a dry run's send would have done ("would send to a@x.com, b@y.com: Subject"), for the run's output.
/// </summary>
public sealed record MailboxResult(bool Sent, JsonNode? Value)
{
    public string? Would { get; init; }
}

/// <summary>
/// The built-in Email integration: a mailbox, an email Connection, offered to teams like the other integrations
/// (to every team, or to some), whose scripts read it through the operations in <see cref="MailOperations"/>. The password
/// stays in the credential store under the Connection; nothing here reads or writes it except to sign in. Every script's call is logged to
/// integration_calls as "email:&lt;name&gt;" with the script's member as the caller, the action and its arguments (no message content).
/// RPCs: integrations.emailList, integrations.emailSave {id?, name, connectionId}, integrations.emailEnable {name, all?, teamId?, on?},
/// integrations.emailRemove {name}, integrations.emailPolicy {name, teamId}, integrations.emailPolicySet {name, teamId, mode?, recipients?,
/// dailyCap?, runCap?, maxAttachmentBytes?} (IntegrationService.EmailSend.cs).
/// </summary>
public sealed partial class IntegrationService
{
    /// <summary>The call log's integration prefix of an Email integration.</summary>
    public const string EmailIntegrationPrefix = "email:";

    private static bool IsEmailIntegrationMethod(string method) => method.StartsWith("integrations.email", StringComparison.Ordinal);

    private JsonNode? DispatchEmailIntegration(string method, JsonObject? p) => method switch
    {
        "integrations.emailList" => new JsonArray(EmailIntegrations().Select(e => (JsonNode)EmailIntegrationJson(e)).ToArray()),
        "integrations.emailSave" => EmailIntegrationJson(SaveEmailIntegration(OptLong(p, "id"), Str(p, "name"),
            OptLong(p, "connectionId") ?? throw new RpcException("bad_params", "which email account (connectionId)?"))),
        "integrations.emailEnable" => EnableEmailIntegrationJson(Str(p, "name"), p?["all"]?.GetValue<bool>(), OptLong(p, "teamId"), p?["on"]?.GetValue<bool>() ?? true),
        "integrations.emailRemove" => RemoveEmailIntegrationJson(Str(p, "name")),
        "integrations.emailPolicy" => SendPolicyJson(SendPolicy(Str(p, "name"), OptLong(p, "teamId") ?? throw new RpcException("bad_params", "which team (teamId)?"))),
        "integrations.emailPolicySet" => SendPolicyJson(SetSendPolicy(Str(p, "name"), OptLong(p, "teamId") ?? throw new RpcException("bad_params", "which team (teamId)?"), p)),
        _ => throw new RpcException("unknown_method", $"no method named '{method}'"),
    };

    private JsonObject EmailIntegrationJson(EmailIntegrationView e) => new()
    {
        ["id"] = e.Id, ["setupNote"] = SetupNoteOf("email_integrations", e.Id), ["name"] = e.Name, ["kind"] = "email", ["connectionId"] = e.ConnectionId, ["connection"] = e.Connection,
        ["enabledAll"] = e.EnabledAll, ["teamIds"] = new JsonArray(e.TeamIds.Select(t => (JsonNode)t).ToArray()),
    };

    private JsonNode EnableEmailIntegrationJson(string name, bool? all, long? teamId, bool on)
    {
        EnableEmailIntegration(name, all, teamId, on);
        return new JsonObject { ["ok"] = true };
    }

    private JsonNode RemoveEmailIntegrationJson(string name)
    {
        RemoveEmailIntegration(name);
        return new JsonObject { ["ok"] = true };
    }

    // ------------------------------------------------------------------ setup

    /// <summary>Every Email integration, by name.</summary>
    public IReadOnlyList<EmailIntegrationView> EmailIntegrations()
    {
        var rows = new List<(long Id, string Name, long? Conn, bool All)>();
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, name, connection_id, enabled_all FROM email_integrations ORDER BY name COLLATE NOCASE;";
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1), r.LongOrNull(2), r.GetInt64(3) != 0));
        }
        return rows.Select(x => new EmailIntegrationView(x.Id, x.Name, x.Conn, x.Conn is { } cid ? connections?.Get(cid)?.Name : null, x.All, EmailTeamsOf(x.Id))).ToList();
    }

    /// <summary>
    /// Adds (no <paramref name="id"/>) or edits an Email integration: its name and the email Connection it signs in with. The Connection must
    /// be an email account. A new one is offered to no team until <see cref="EnableEmailIntegration"/>.
    /// </summary>
    public EmailIntegrationView SaveEmailIntegration(long? id, string name, long connectionId)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) throw new ArgumentException("an Email integration needs a name");
        if (n.Length > 80 || n.Any(char.IsControl)) throw new ArgumentException("the name is at most 80 characters, without control characters");
        var view = Conns.Get(connectionId) ?? throw new ArgumentException("no such connection");
        if (view.Kind != EmailConnection.Kind) throw new ArgumentException($"'{view.Name}' is not an email account");
        var now = Now();
        // A mailbox that starts to use a Connection from anywhere but the window takes its confirmation away first.
        if (id is null || Scalar("SELECT count(*) FROM email_integrations WHERE id = $id AND connection_id IS $c;", ("$id", id.Value), ("$c", connectionId)) == 0)
            Conns.EntryChanged(connectionId);
        try
        {
            if (id is { } eid)
            {
                if (Exec("UPDATE email_integrations SET name = $n, connection_id = $c, updated_at = $now WHERE id = $id;",
                        ("$n", n), ("$c", connectionId), ("$now", now), ("$id", eid)) == 0)
                    throw new ArgumentException("no such Email integration");
            }
            else
                Exec("INSERT INTO email_integrations (name, connection_id, enabled_all, created_at, updated_at) VALUES ($n, $c, 0, $now, $now);",
                    ("$n", n), ("$c", connectionId), ("$now", now));
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 19)
        {
            throw new ArgumentException($"there is already an Email integration named '{n}'");
        }
        return EmailIntegrationNamed(n) ?? throw new InvalidOperationException("the Email integration was not saved");
    }

    /// <summary>Offers the Email integration to every team (<paramref name="all"/>) and/or turns it on or off for one team.</summary>
    public void EnableEmailIntegration(string name, bool? all, long? teamId, bool on)
    {
        var e = EmailIntegrationNamed(name) ?? throw new ArgumentException($"no Email integration named '{Clip(name ?? "", 60)}'");
        if (all is { } al) Exec("UPDATE email_integrations SET enabled_all = $a, updated_at = $now WHERE id = $id;", ("$a", al ? 1 : 0), ("$now", Now()), ("$id", e.Id));
        if (teamId is { } t)
        {
            if (on && Scalar("SELECT count(*) FROM teams WHERE id = $t;", ("$t", t)) == 0) throw new ArgumentException($"no team {t}");
            Exec(on ? "INSERT OR IGNORE INTO email_integration_teams (email_id, team_id) VALUES ($e, $t);" : "DELETE FROM email_integration_teams WHERE email_id = $e AND team_id = $t;",
                ("$e", e.Id), ("$t", t));
        }
    }

    /// <summary>
    /// Removes the Email integration: its offers, send policies and counted sends go with it, and a send waiting for the person's
    /// approval is cancelled (its script's call fails); the email Connection stays.
    /// </summary>
    public void RemoveEmailIntegration(string name)
    {
        var e = EmailIntegrationNamed(name) ?? throw new ArgumentException($"no Email integration named '{Clip(name ?? "", 60)}'");
        var integration = EmailIntegrationPrefix + e.Name;
        var waiting = Asks(null, true).Where(a => string.Equals(a.Integration, integration, StringComparison.OrdinalIgnoreCase)).Select(a => a.Id).ToList();
        RemoveWithPendingAsks(integration, "the mailbox was removed",
            "DELETE FROM email_sends WHERE email_id = $id; DELETE FROM email_send_policies WHERE email_id = $id; DELETE FROM email_integrations WHERE id = $id;", ("$id", e.Id));
        foreach (var id in waiting)
            ScriptWaiter(id)?.TrySetResult(new ScriptAskAnswer(false, "the mailbox was removed", new Provenance.Actor(ScriptVia, null)));
    }

    /// <summary>The Email integrations turned on for the team (by its name, any case), by name.</summary>
    public IReadOnlyList<string> EmailIntegrationsOfferedTo(string team)
    {
        var (teamId, _) = ScriptTeam(team);
        return EmailIntegrations().Where(e => e.EnabledAll || e.TeamIds.Contains(teamId)).Select(e => e.Name).ToList();
    }

    private EmailIntegrationView? EmailIntegrationNamed(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.StartsWith(EmailIntegrationPrefix, StringComparison.OrdinalIgnoreCase)) n = n[EmailIntegrationPrefix.Length..].Trim();
        return n.Length == 0 ? null : EmailIntegrations().FirstOrDefault(e => string.Equals(e.Name, n, StringComparison.OrdinalIgnoreCase));
    }

    private List<long> EmailTeamsOf(long emailId)
    {
        using var c = Open();
        return c.Query("SELECT team_id FROM email_integration_teams WHERE email_id = $e ORDER BY team_id;", r => r.GetInt64(0), ("$e", emailId));
    }

    // ------------------------------------------------------------------ a script's call

    /// <summary>
    /// Runs one Email action for a script: the integration <paramref name="integration"/> ("name" or "email:name") must exist and be turned on
    /// for the caller's team, and its email Connection be there with its password. Logs the call (the action and its arguments, never message
    /// content) with the script's member as the caller after it opened a signed-in IMAP session and ran <paramref name="work"/> on its mailbox.
    /// Refusals throw <see cref="ScriptApiRefusedException"/>; a mail failure throws <see cref="MailException"/>; a bad argument
    /// <see cref="ArgumentException"/>. Read and file actions only: a send goes through <see cref="CallMailboxAsync"/> (SMTP, the send policy).
    /// </summary>
    public async Task<T> UseEmailForScriptAsync<T>(ScriptCaller caller, string integration, string action, JsonObject args,
        Func<EmailMailbox, Task<T>> work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(work);
        var (email, teamName) = EmailTurnedOnFor(caller.Team, integration);
        if (email.ConnectionId is not { } cid) throw new ScriptApiRefusedException($"refused: {email.Name} has no email account; choose one in Integrations");

        EmailAccount account;
        try { account = EmailAccountOf(cid); }
        catch (ArgumentException e) { throw new ScriptApiRefusedException("refused: " + e.Message); }

        var member = caller.Member.Contains('/', StringComparison.Ordinal) ? caller.Member : $"{teamName}/{caller.Member}";
        var integrationName = EmailIntegrationPrefix + email.Name;
        var host = account.Settings.ImapHost;

        // the Tool-call row is written after the work, so a sign-in failure or a timeout says so: how long it took, how many messages
        // came back (never their content), the host, and the mail error. Exit 0 when the work succeeded, 1 when it failed.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        string? failure = null;
        int? messages = null;
        try
        {
            await using var session = await MailClients.OpenImapAsync(account, ct);
            var result = await work(new EmailMailbox(session));
            messages = MessageCount(result);
            return result;
        }
        catch (Exception e)
        {
            failure = e is OperationCanceledException ? "cancelled (the run stopped or timed out)" : e.Message.Length > 0 ? e.Message : e.GetType().Name;
            throw;
        }
        finally
        {
            watch.Stop();
            try { LogEmailCall(integrationName, teamName, member, action, args ?? [], caller.RunId, host, messages, failure, watch.Elapsed); }
            catch (SqliteException) { /* the call log is best effort here: the work's own outcome stands */ }
        }
    }

    /// <summary>The Email integration <paramref name="integration"/> ("name" or "email:name"), turned on for the team; else a <see cref="ScriptApiRefusedException"/>.</summary>
    private (EmailIntegrationView Email, string TeamName) EmailTurnedOnFor(string team, string integration)
    {
        var (teamId, teamName) = ScriptTeam(team);
        var email = EmailIntegrationNamed(integration)
            ?? throw new ScriptApiRefusedException($"refused: no Email integration named '{Clip(SecretScrubber.Scrub(integration ?? ""), 60)}'");
        if (!email.EnabledAll && !email.TeamIds.Contains(teamId)) throw new ScriptApiRefusedException($"refused: {email.Name} is not turned on for {teamName}");
        return (email, teamName);
    }

    /// <summary>Whether there is an Email integration of that name ("name" or "email:name", any case), turned on for a team or not.</summary>
    public bool HasEmailIntegration(string name) => EmailIntegrationNamed(name) is not null;

    /// <summary>
    /// One operation of <see cref="MailOperations"/> on the Email integration <paramref name="integration"/> for a member of a team, with its
    /// arguments by name: the integration must be turned on for the caller's team and the arguments fit the operation before anything is
    /// opened. A dry run makes a read for real and does not perform a changing operation (<see cref="MailboxResult.Sent"/> is false). The
    /// password is used here to sign in and goes nowhere else. Refusals throw <see cref="ScriptApiRefusedException"/>, a bad argument
    /// <see cref="ArgumentException"/>, a mail failure <see cref="MailException"/>.
    /// </summary>
    public async Task<MailboxResult> CallMailboxAsync(ScriptCaller caller, string integration, string operation, JsonObject args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var (email, _) = EmailTurnedOnFor(caller.Team, integration);
        var op = MailOperations.Find(operation?.Trim() ?? "")
            ?? throw new ScriptApiRefusedException($"refused: {email.Name} has no operation '{Clip(SecretScrubber.Scrub(operation ?? ""), 100)}' (a mailbox has {string.Join(", ", MailOperations.All.Select(o => o.Name))})");
        var given = args ?? [];
        MailOperations.Check(op, given);
        // send: over SMTP, under the team's send policy and caps (IntegrationService.EmailSend.cs); the one way to send for every caller
        if (op.Name == MailOperations.Send) return await SendMailAsync(caller, email, given, ct);
        if (caller.DryRun && op.Changes) return new MailboxResult(false, null);
        return new MailboxResult(true, await UseEmailForScriptAsync(caller, integration, op.Name, given, mailbox => MailOperations.RunAsync(mailbox, op, given, ct), ct));
    }

    /// <summary>How many messages an Email action's result holds: a list's messages, a list of messages, or one message; null when unknown.</summary>
    private static int? MessageCount(object? result) => result switch
    {
        JsonArray a => a.Count,
        JsonObject o when o["messages"] is JsonArray list => list.Count,
        JsonObject => 1,
        _ => null,
    };

    /// <summary>
    /// One Email action's Tool-call row: args [action, argument names and plain values, "script run N", "host H", "N messages" or "failed: why"].
    /// A script's routine list (it succeeded) is folded into the member's list row of this hour when there is one: its args then say
    /// "N calls", the messages they returned in all and the first and last script run, and its duration is the sum. A failure is always its own row.
    /// </summary>
    private void LogEmailCall(string integration, string team, string member, string action, JsonObject args, long runId, string host,
        int? messages, string? failure, TimeSpan duration)
    {
        var who = new Provenance.Actor(ScriptVia, null);
        var run = runId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var hostText = "host " + Clip(SecretScrubber.Scrub(host ?? ""), 200);
        var argsText = SecretScrubber.Scrub(args.ToJsonString());
        var ms = (long)duration.TotalMilliseconds;
        string Outcome(int? count) => count is { } n ? $"{n} message{(n == 1 ? "" : "s")}" : "done";
        if (failure is null && action == MailOperations.List)
        {
            var now = _clock.GetUtcNow();
            var hourStart = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            using var c = Open();
            using var tx = c.BeginTransaction();
            using (var find = c.CreateCommand())
            {
                find.Transaction = tx;
                // the member's row by the team's id and the member's name: a row written before the team was renamed still
                // says the old "Team/Name", and is still this member's row of this hour
                find.CommandText = $"""
                    SELECT id, args, duration_ms FROM integration_calls
                    WHERE integration = $i AND {Storage.TeamLink.Is("team_id", "$team")} AND substr(member, instr(member, '/') + 1) = $name
                      AND via = $via AND exit_code = 0 AND at >= $hour AND json_extract(args, '$[0]') = $list
                    ORDER BY id DESC LIMIT 1;
                    """;
                find.Parameters.AddWithValue("$i", integration);
                find.Parameters.AddWithValue("$team", team);
                find.Parameters.AddWithValue("$name", member[(member.IndexOf('/', StringComparison.Ordinal) + 1)..]);
                find.Parameters.AddWithValue("$via", ScriptVia);
                find.Parameters.AddWithValue("$hour", hourStart);
                find.Parameters.AddWithValue("$list", MailOperations.List);
                using var r = find.ExecuteReader();
                if (r.Read())
                {
                    var id = r.GetInt64(0);
                    var earlier = EmailRowFacts(r.GetString(1));
                    var total = r.IsDBNull(2) ? ms : r.GetInt64(2) + ms;
                    r.Close();
                    var calls = earlier.Calls + 1;
                    var sum = (earlier.Messages ?? 0) + (messages ?? 0);
                    var runs = earlier.FirstRun is { } first && first != run ? $"script runs {first} to {run}" : $"script run {run}";
                    string[] folded = [action, argsText, runs, hostText, Outcome(sum), $"{calls} calls this hour"];
                    Exec(c, tx, "UPDATE integration_calls SET args = $a, duration_ms = $ms WHERE id = $id;",
                        ("$a", CliRunner.Redact(JsonSerializer.Serialize(CallArgsRedaction.ForLog(integration, folded)))), ("$ms", total), ("$id", id));
                    tx.Commit();
                    return;
                }
            }
            tx.Commit();
        }
        string[] callArgs = [action, argsText, $"script run {run}", hostText, failure is null ? Outcome(messages) : "failed: " + Clip(SecretScrubber.Scrub(failure), 500)];
        Insert(integration, team, member, null, callArgs, Decisions.Allow, null, new CliOutput(failure is null ? 0 : 1, "", "", 0, duration, false, false), who);
    }

    /// <summary>What a folded list row already says: its calls (1 when not folded yet), messages and first script run.</summary>
    private static (int Calls, int? Messages, string? FirstRun) EmailRowFacts(string argsJson)
    {
        List<string>? parts;
        try { parts = JsonSerializer.Deserialize<List<string>>(argsJson); }
        catch (JsonException) { parts = null; }
        if (parts is null) return (1, null, null);
        var calls = 1;
        int? messages = null;
        string? firstRun = null;
        foreach (var p in parts)
        {
            if (System.Text.RegularExpressions.Regex.Match(p, @"^(\d+) calls this hour$") is { Success: true } mc) calls = int.Parse(mc.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            else if (System.Text.RegularExpressions.Regex.Match(p, @"^(\d+) messages?$") is { Success: true } mm) messages = int.Parse(mm.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            else if (System.Text.RegularExpressions.Regex.Match(p, @"^script runs? (.+?)(?: to .+)?$") is { Success: true } mr) firstRun = mr.Groups[1].Value;
        }
        return (calls, messages, firstRun);
    }
}
