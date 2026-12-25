using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Connections;
using Yawble.Core.Email;
using Yawble.Core.Ipc;
using Yawble.Core.Storage;

namespace Yawble.Core.Integrations;

/// <summary>
/// A team's send policy for one mailbox: who it may send to (exact addresses and "@domain" rules, lower case), whether a send goes at
/// once ("send") or waits for the person's approval ("ask"), the caps (the team's sends through the mailbox in the last 24 hours, and one
/// script run's), and the most one send attaches in all. <see cref="SentLast24h"/> is the count now, for the screen.
/// </summary>
public sealed record EmailSendPolicy(string Mailbox, long TeamId, string Team, string Mode, IReadOnlyList<string> Recipients, int DailyCap, int RunCap,
    long MaxAttachmentBytes, int SentLast24h);

/// <summary>
/// A mailbox's send: <c>integration('&lt;mailbox&gt;').call('send', { to, cc?, subject, text, html?, attach? })</c>, over the mailbox's email
/// Connection's SMTP, signed in by the app (the password never reaches the caller). <see cref="CallMailboxAsync"/> is the one way in, for a
/// script and for any other caller (an agent's or the Concierge's call goes through it too): the policy, the caps and the log are here.
/// - Every to and cc must be allowed by the team's policy for the mailbox; no policy or no rule: nothing can be sent. A refusal names the address.
/// - Mode "ask": the send waits for the person's approval in Needs you (integration_asks "email:&lt;name&gt;", action "send"), as a web API
///   call that asks first does; declined, the call fails with the person's note.
/// - Caps: the team's sends through the mailbox in the last 24 hours (default <see cref="DefaultDailyCap"/>) and one script run's (default
///   <see cref="DefaultRunCap"/>); a send past either fails saying which. A send's place is taken before SMTP and given back when it fails.
/// - attach: files in the caller's <see cref="ScriptCaller.AttachRoots"/> only (<see cref="MailSend.AttachmentPath"/>), within the policy's size cap.
/// - The call log (integration_calls) gets one row per send: the team, the script's member, the script, the recipients and the subject,
///   never the body; the run's output gets "sent ... to &lt;recipients&gt;: &lt;subject&gt;". A Test run sends nothing, takes no place in the caps and
///   returns "would send to &lt;recipients&gt;: &lt;subject&gt;" for the run's output, after the same checks of recipients and attachments.
/// RPCs: integrations.emailPolicy {name, teamId} and integrations.emailPolicySet {name, teamId, mode?, recipients?, dailyCap?, runCap?,
/// maxAttachmentBytes?} give the policy as JSON (<see cref="SendPolicyJson"/>).
/// </summary>
public sealed partial class IntegrationService
{
    public const string SendModeSend = "send", SendModeAsk = "ask";
    public const int DefaultDailyCap = 100, DefaultRunCap = 20, MaxDailyCap = 1000, MaxRunCap = 100, MaxAllowedRecipients = 400;
    public const long DefaultMaxAttachmentBytes = 20L * 1024 * 1024, MaxAttachmentBytesCap = 25L * 1024 * 1024;

    // ------------------------------------------------------------------ the policy

    /// <summary>The send policy of mailbox <paramref name="name"/> for team <paramref name="teamId"/>; the defaults (no recipients) when none was set.</summary>
    public EmailSendPolicy SendPolicy(string name, long teamId)
    {
        var email = EmailIntegrationNamed(name) ?? throw new ArgumentException($"no Email integration named '{Clip(SecretScrubber.Scrub(name ?? ""), 60)}'");
        var team = TeamName(teamId) ?? throw new ArgumentException($"no team {teamId}");
        return SendPolicyOf(email, teamId, team);
    }

    /// <summary>
    /// Sets the send policy of mailbox <paramref name="name"/> for team <paramref name="teamId"/> from <paramref name="p"/>: mode ("send" or
    /// "ask"), recipients (a list of addresses and "@domain" rules; replaces the list), dailyCap, runCap, maxAttachmentBytes. What is not
    /// given stays. Every value is checked before anything is written; a bad one throws <see cref="ArgumentException"/> naming it.
    /// </summary>
    public EmailSendPolicy SetSendPolicy(string name, long teamId, JsonObject? p)
    {
        var (email, mode, recipients, daily, perRun, bytes) = PlanSendPolicy(name, teamId, p);
        Exec("""
            INSERT INTO email_send_policies (email_id, team_id, mode, recipients, daily_cap, run_cap, max_attachment_bytes, updated_at)
            VALUES ($e, $t, $m, $r, $d, $run, $b, $now)
            ON CONFLICT (email_id, team_id) DO UPDATE SET mode = $m, recipients = $r, daily_cap = $d, run_cap = $run, max_attachment_bytes = $b, updated_at = $now;
            """,
            ("$e", email.Id), ("$t", teamId), ("$m", mode), ("$r", JsonSerializer.Serialize(recipients)), ("$d", daily), ("$run", perRun), ("$b", bytes), ("$now", Now()));
        return SendPolicy(name, teamId);
    }

    /// <summary>The checks of <see cref="SetSendPolicy"/> and nothing written: throws <see cref="ArgumentException"/> naming the value that is refused.</summary>
    internal void CheckSendPolicy(string name, long teamId, JsonObject? p) => PlanSendPolicy(name, teamId, p);

    private (EmailIntegrationView Email, string Mode, IReadOnlyList<string> Recipients, long Daily, long PerRun, long Bytes) PlanSendPolicy(string name, long teamId, JsonObject? p)
    {
        var now = SendPolicy(name, teamId);
        var email = EmailIntegrationNamed(name)!;
        var mode = p?["mode"] is null ? now.Mode : OptStr(p, "mode") switch
        {
            SendModeSend => SendModeSend,
            SendModeAsk => SendModeAsk,
            var m => throw new ArgumentException($"mode is {SendModeSend} or {SendModeAsk}, not '{Clip(m ?? "", 40)}'"),
        };
        IReadOnlyList<string> recipients = now.Recipients;
        if (p?["recipients"] is { } given)
        {
            if (given is not JsonArray list) throw new ArgumentException("recipients is a list of addresses (name@example.com) and domains (@example.com)");
            var rules = new List<string>();
            foreach (var item in list)
            {
                if (item is not JsonValue v || !v.TryGetValue<string>(out var text)) throw new ArgumentException("recipients is a list of addresses (name@example.com) and domains (@example.com)");
                if (text.Trim().Length == 0) continue;
                var rule = MailSend.Rule(text);
                if (!rules.Contains(rule, StringComparer.Ordinal)) rules.Add(rule);
            }
            if (rules.Count > MaxAllowedRecipients) throw new ArgumentException($"a mailbox allows at most {MaxAllowedRecipients} recipients and domains per team");
            recipients = rules;
        }
        var daily = CapOf(p, "dailyCap", now.DailyCap, 1, MaxDailyCap);
        var perRun = CapOf(p, "runCap", now.RunCap, 1, MaxRunCap);
        var bytes = CapOf(p, "maxAttachmentBytes", now.MaxAttachmentBytes, 0, MaxAttachmentBytesCap);
        return (email, mode, recipients, daily, perRun, bytes);
    }

    private static long CapOf(JsonObject? p, string key, long now, long min, long max)
    {
        if (p?[key] is null) return now;
        if (p[key] is JsonValue v && RpcArgs.WholeNumber(v, out var n) && n >= min && n <= max) return n;
        throw new ArgumentException($"{key} is a whole number from {min} to {max}");
    }

    private static int CapOf(JsonObject? p, string key, int now, int min, int max) => (int)CapOf(p, key, (long)now, min, max);

    /// <summary>The policy JSON the RPCs give: { name, teamId, team, mode, recipients, dailyCap, runCap, maxAttachmentBytes, sentLast24h }.</summary>
    public static JsonObject SendPolicyJson(EmailSendPolicy s) => new()
    {
        ["name"] = s.Mailbox, ["teamId"] = s.TeamId, ["team"] = s.Team, ["mode"] = s.Mode,
        ["recipients"] = new JsonArray(s.Recipients.Select(r => (JsonNode)r).ToArray()),
        ["dailyCap"] = s.DailyCap, ["runCap"] = s.RunCap, ["maxAttachmentBytes"] = s.MaxAttachmentBytes, ["sentLast24h"] = s.SentLast24h,
    };

    private EmailSendPolicy SendPolicyOf(EmailIntegrationView email, long teamId, string team)
    {
        using var c = Open();
        var row = c.Query("SELECT mode, recipients, daily_cap, run_cap, max_attachment_bytes FROM email_send_policies WHERE email_id = $e AND team_id = $t;",
            r => (Mode: r.GetString(0), Recipients: r.GetString(1), Daily: r.GetInt64(2), Run: r.GetInt64(3), Bytes: r.GetInt64(4)), ("$e", email.Id), ("$t", teamId)).FirstOrDefault();
        var sent = (int)c.ScalarLong("SELECT count(*) FROM email_sends WHERE email_id = $e AND team_id = $t AND at > $since;",
            ("$e", email.Id), ("$t", teamId), ("$since", Stamp24hAgo()));
        if (row.Mode is null) return new EmailSendPolicy(email.Name, teamId, team, SendModeSend, [], DefaultDailyCap, DefaultRunCap, DefaultMaxAttachmentBytes, sent);
        List<string> rules;
        try { rules = JsonSerializer.Deserialize<List<string>>(row.Recipients) ?? []; }
        catch (JsonException) { rules = []; }
        return new EmailSendPolicy(email.Name, teamId, team, row.Mode, rules, (int)row.Daily, (int)row.Run, row.Bytes, sent);
    }

    private string? TeamName(long teamId)
    {
        using var c = Open();
        return c.Query("SELECT name FROM teams WHERE id = $t;", r => r.GetString(0), ("$t", teamId)).FirstOrDefault();
    }

    private string Stamp24hAgo() => _clock.GetUtcNow().AddHours(-24).ToString("O", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ a send

    /// <summary>One send (see the class). Refusals throw <see cref="ScriptApiRefusedException"/>, a bad argument <see cref="ArgumentException"/>, SMTP <see cref="MailException"/>.</summary>
    private async Task<MailboxResult> SendMailAsync(ScriptCaller caller, EmailIntegrationView email, JsonObject args, CancellationToken ct)
    {
        var (teamId, teamName) = ScriptTeam(caller.Team);
        var to = MailSend.Addresses(args["to"], "to");
        var cc = MailSend.Addresses(args["cc"], "cc").Where(a => !to.Contains(a, StringComparer.Ordinal)).ToList();
        if (to.Count == 0) throw new ArgumentException("to is empty: a send needs at least one address");
        if (to.Count + cc.Count > MailSend.MaxRecipients) throw new ArgumentException($"a send names at most {MailSend.MaxRecipients} addresses in to and cc");
        var subject = args["subject"]!.GetValue<string>();
        if (MailSend.SubjectProblem(subject) is { } badSubject) throw new ArgumentException(badSubject);
        var text = args["text"]!.GetValue<string>();
        var html = args["html"] is JsonValue h ? h.GetValue<string>() : null;
        List<string> files = args["attach"] switch
        {
            JsonValue v => [v.GetValue<string>()],
            JsonArray a => [.. a.Select(i => i!.GetValue<string>())],
            _ => [],
        };

        var policy = SendPolicyOf(email, teamId, teamName);
        CheckRecipients(email.Name, teamName, policy, to, cc);
        var roots = caller.AttachRoots ?? [];
        if (files.Count > 0 && roots.Count == 0) throw new ArgumentException("attach: this caller has no folder to attach files from");
        var attachments = MailSend.Attachments(files, roots, policy.MaxAttachmentBytes);
        var recipients = string.Join(", ", to.Concat(cc));

        if (caller.DryRun)
            return new MailboxResult(false, null) { Would = $"would send to {recipients}: {subject}" + (policy.Mode == SendModeAsk ? " (a live run waits for the person's approval first)" : "") };

        if (email.ConnectionId is not { } cid) throw new ScriptApiRefusedException($"refused: {email.Name} has no email account; choose one in Integrations");
        EmailAccount account;
        try { account = EmailAccountOf(cid); }
        catch (ArgumentException e) { throw new ScriptApiRefusedException("refused: " + e.Message); }
        if (CapProblem(email, teamId, teamName, caller.RunId, policy, null, null) is { } over) throw new ScriptApiRefusedException(over);

        var member = caller.Member.Contains('/', StringComparison.Ordinal) ? caller.Member : $"{teamName}/{caller.Member}";
        var integration = EmailIntegrationPrefix + email.Name;
        var run = caller.RunId.ToString(CultureInfo.InvariantCulture);
        var who = new Provenance.Actor(ScriptVia, null);
        var shownSubject = Clip(SecretScrubber.Scrub(subject), 200);
        var logArgs = new List<string> { MailOperations.Send, SecretScrubber.Scrub(args.ToJsonString()), $"script run {run}" };
        if (caller.Script is { Length: > 0 } script) logArgs.Add("script " + Clip(script, 100));
        logArgs.Add("to " + recipients);
        logArgs.Add("subject: " + shownSubject);

        Provenance.Actor? approvedBy = null;
        if (policy.Mode == SendModeAsk)
        {
            Insert(integration, teamName, member, null, logArgs, "asked", "send policy: ask", null, who);
            var askArgs = new JsonObject
            {
                ["to"] = new JsonArray(to.Select(a => (JsonNode)a).ToArray()), ["cc"] = new JsonArray(cc.Select(a => (JsonNode)a).ToArray()),
                ["subject"] = subject, ["attach"] = new JsonArray(attachments.Select(f => (JsonNode)f.Name).ToArray()),
            };
            approvedBy = await AskForScriptAsync(caller, integration, MailOperations.Send, $"{email.Name}'s send to {recipients}", teamId, member,
                [MailOperations.Send, SecretScrubber.Scrub(askArgs.ToJsonString())], ct);
            // Approved. Checked again as it stands now: the mailbox, its account or the policy may have changed while the request waited.
            email = EmailIntegrationNamed(email.Name) ?? throw new ScriptApiRefusedException($"refused: {email.Name} is no longer there; nothing was sent");
            if (!email.EnabledAll && !email.TeamIds.Contains(teamId)) throw new ScriptApiRefusedException($"refused: {email.Name} is not turned on for {teamName}; nothing was sent");
            policy = SendPolicyOf(email, teamId, teamName);
            CheckRecipients(email.Name, teamName, policy, to, cc);
            if (email.ConnectionId is not { } again) throw new ScriptApiRefusedException($"refused: {email.Name} has no email account; choose one in Integrations");
            try { account = EmailAccountOf(again); }
            catch (ArgumentException e) { throw new ScriptApiRefusedException("refused: " + e.Message); }
        }

        var place = ReserveSend(email, teamId, teamName, caller.RunId, policy);
        var at = $"{account.Settings.SmtpHost}:{account.Settings.SmtpPort}";
        logArgs.Insert(3, "host " + Clip(SecretScrubber.Scrub(at), 200));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        string messageId;
        try
        {
            var message = MailSend.Message(account.Settings.Address, to, cc, subject, text, html, attachments);
            messageId = message.MessageId ?? "";
            await using var session = await MailClients.OpenSmtpAsync(account, ct);
            await MailSend.SendAsync(session, message, at, ct);
        }
        catch (Exception e)
        {
            watch.Stop();
            // not sent: its place in the caps is given back, and the row says why
            try { Exec("DELETE FROM email_sends WHERE id = $id;", ("$id", place)); } catch (Microsoft.Data.Sqlite.SqliteException) { }
            var why = e is OperationCanceledException ? "cancelled (the run stopped or timed out)" : e.Message.Length > 0 ? e.Message : e.GetType().Name;
            try
            {
                Insert(integration, teamName, member, null, [.. logArgs, "failed: " + Clip(SecretScrubber.Scrub(why), 500)], approvedBy is null ? Decisions.Allow : "approved", null,
                    new CliOutput(1, "", "", 0, watch.Elapsed, false, false), approvedBy ?? who);
            }
            catch (Microsoft.Data.Sqlite.SqliteException) { /* the call log is best effort here */ }
            throw;
        }
        watch.Stop();
        try
        {
            Insert(integration, teamName, member, null, [.. logArgs, "sent"], approvedBy is null ? Decisions.Allow : "approved", null,
                new CliOutput(0, "", "", 0, watch.Elapsed, false, false), approvedBy ?? who);
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { /* sent: the call log is best effort here */ }
        caller.Said?.Invoke($"sent mail through {email.Name} to {recipients}: {shownSubject}");
        return new MailboxResult(true, new JsonObject
        {
            ["sent"] = true, ["to"] = new JsonArray(to.Select(a => (JsonNode)a).ToArray()), ["cc"] = new JsonArray(cc.Select(a => (JsonNode)a).ToArray()),
            ["subject"] = subject, ["messageId"] = messageId,
        });
    }

    /// <summary>Every address must be allowed by the policy; the first that is not is refused by name.</summary>
    private static void CheckRecipients(string mailbox, string team, EmailSendPolicy policy, IReadOnlyList<string> to, IReadOnlyList<string> cc)
    {
        if (policy.Recipients.Count == 0)
            throw new ScriptApiRefusedException($"refused: {mailbox} has no allowed recipients for {team}; set them in Integrations ({mailbox}, Send); nothing was sent");
        foreach (var (address, field) in to.Select(a => (a, "to")).Concat(cc.Select(a => (a, "cc"))))
            if (!MailSend.Allows(policy.Recipients, address))
                throw new ScriptApiRefusedException($"refused: {address} ({field}) is not an allowed recipient of {mailbox} for {team}; nothing was sent");
    }

    /// <summary>Why a send would go past a cap now; null when it would not. Within <paramref name="c"/> and <paramref name="tx"/> when given.</summary>
    private string? CapProblem(EmailIntegrationView email, long teamId, string team, long runId, EmailSendPolicy policy, Microsoft.Data.Sqlite.SqliteConnection? c,
        Microsoft.Data.Sqlite.SqliteTransaction? tx)
    {
        using var own = c is null ? Open() : null;
        var db = c ?? own!;
        var day = db.ScalarLong(tx, "SELECT count(*) FROM email_sends WHERE email_id = $e AND team_id = $t AND at > $since;",
            ("$e", email.Id), ("$t", teamId), ("$since", Stamp24hAgo()));
        if (day >= policy.DailyCap)
        {
            var oldest = db.Scalar(tx, "SELECT min(at) FROM email_sends WHERE email_id = $e AND team_id = $t AND at > $since;",
                ("$e", email.Id), ("$t", teamId), ("$since", Stamp24hAgo())) as string;
            var frees = DateTimeOffset.TryParse(oldest, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var first)
                ? $"the oldest of them is 24 hours old at {first.AddHours(24).ToUniversalTime():yyyy-MM-dd HH:mm} UTC, and a place frees then"
                : "a place frees as the oldest of them passes 24 hours";
            return $"refused: the daily send cap of {policy.DailyCap} mail in 24 hours is reached: {team} already sent {day} through {email.Name}; {frees}; nothing was sent";
        }
        var inRun = db.ScalarLong(tx, "SELECT count(*) FROM email_sends WHERE email_id = $e AND team_id = $t AND run_id = $r;",
            ("$e", email.Id), ("$t", teamId), ("$r", runId));
        if (inRun >= policy.RunCap)
            return $"refused: the per-run send cap of {policy.RunCap} mail is reached: this run already sent {inRun} through {email.Name}; it does not free up in this run, a new run starts with its own {policy.RunCap}; nothing was sent";
        return null;
    }

    /// <summary>
    /// Takes the send's place in the caps, checked and written in one transaction so two sends at once cannot both take the last place.
    /// Deletes the counted sends older than 2 days on the way. Returns the place's id (deleted again when the send fails).
    /// </summary>
    private long ReserveSend(EmailIntegrationView email, long teamId, string team, long runId, EmailSendPolicy policy)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        c.Exec(tx, "DELETE FROM email_sends WHERE at < $old;", ("$old", _clock.GetUtcNow().AddDays(-2).ToString("O", CultureInfo.InvariantCulture)));
        if (CapProblem(email, teamId, team, runId, policy, c, tx) is { } over) throw new ScriptApiRefusedException(over);
        var id = c.ScalarLong(tx, "INSERT INTO email_sends (email_id, team_id, run_id, at) VALUES ($e, $t, $r, $at) RETURNING id;",
            ("$e", email.Id), ("$t", teamId), ("$r", runId), ("$at", Now()));
        tx.Commit();
        return id;
    }
}
