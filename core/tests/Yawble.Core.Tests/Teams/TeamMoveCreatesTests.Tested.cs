using System.Net;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using Xunit;
using Yawble.Core.Connections;
using Yawble.Core.Email;
using Yawble.Core.Integrations;

namespace Yawble.Core.Tests.Teams;

/// <summary>The Test of what a move made, after its secrets: which Connections, what a failure leaves, the time limit and a cancel.</summary>
public partial class TeamMoveCreatesTests
{
    /// <summary>What the other side says in these tests: it must be found nowhere on this computer.</summary>
    private const string TheirAnswer = "answer-of-the-other-side-6";
    private const string PingUrl = "https://api.twilio.example/ping";

    /// <summary>A mail server that lets everybody in, unless a test says otherwise. No network.</summary>
    private sealed class FakeMail : IMailClientFactory
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Opened { get; } = [];
        public Func<Task> OnOpen { get; set; } = () => Task.CompletedTask;

        public async Task<IImapSession> OpenImapAsync(EmailAccount account, CancellationToken ct)
        {
            Opened.Enqueue(account.Password);
            await OnOpen();
            return new Session();
        }

        public Task<ISmtpSession> OpenSmtpAsync(EmailAccount account, CancellationToken ct) => Task.FromResult<ISmtpSession>(new Session());

        private sealed class Session : IImapSession, ISmtpSession
        {
            IImapClient IImapSession.Client => throw new NotSupportedException();
            ISmtpClient ISmtpSession.Client => throw new NotSupportedException();
            public bool IsGmail => false;
            public Task<IReadOnlyList<string>> ListFoldersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(["INBOX"]);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Gives an API of the source a sign-in and a read that is allowed for the team: something the Test can call.</summary>
    private static void GiveRead(Move m, string api)
    {
        var id = m.Source.Count("SELECT id FROM apis WHERE name = $n", ("$n", api));
        m.Source.Sql("UPDATE apis SET auth = '{\"type\":\"bearer\",\"name\":null,\"description\":\"d\"}' WHERE id = $i", ("$i", id));
        m.Source.Sql("INSERT INTO api_commands (api_id, path, summary, method, route, params, class, class_source, class_reason, first_seen_at, last_seen_at) VALUES ($i, 'ping', 's', 'GET', '/ping', '{\"type\":\"object\"}', 'readonly', 'method', 'r', '2026-01-01', '2026-01-01')", ("$i", id));
        m.Source.Sql("INSERT INTO api_rules (api_id, team_id, pattern, decision, created_at) VALUES ($i, $t, 'ping', 'allow', '2026-01-01')", ("$i", id), ("$t", m.TeamId));
    }

    private static ConnectionView ConnectionHere(Move m, string name) => m.Target.Connections.List().Single(c => c.Name == name);
    private static List<string> Lines(Move m) => [.. RecordOf(m)["lines"]!.AsArray().Select(l => l!.GetValue<string>())];
    private static List<string> TestLines(Move m) => [.. Lines(m).Where(l => l.Contains("tested", StringComparison.Ordinal))];

    private static void AssertTheirAnswerIsNowhere(Move m)
    {
        var all = string.Join("\n", [m.Target.AllLog, .. m.LinkLog, .. m.Cloud.Notes, File.ReadAllText(RecordFile(m)), .. m.Target.Connections.List().Select(c => c.StatusReason ?? "")]);
        Assert.DoesNotContain(TheirAnswer, all);
        AssertNoValue(all);
    }

    [Fact]
    public async Task WhatTheMoveMade_IsTestedWithItsSecrets_AndAWorkingOneLeavesNoLine_AndCountsAsUnchanged()
    {
        var m = await NewMove();
        GiveRead(m, "Twilio");
        m.Target.Http.Add(PingUrl, TheirAnswer);
        await Send(m, secrets: true);
        Assert.True((await Receive(m))!.Ok);

        Assert.Equal([MailPassword], m.Target.Mail.Opened);
        Assert.Equal("Bearer " + TwilioToken, Assert.Single(m.Target.Http.Requests).Headers.Authorization!.ToString());
        Assert.Equal(("works", IntegrationService.MovedWorks), (ConnectionHere(m, "Gmail").Status, ConnectionHere(m, "Gmail").StatusReason));
        Assert.Equal(("works", IntegrationService.MovedWorks), (ConnectionHere(m, "Twilio account").Status, ConnectionHere(m, "Twilio account").StatusReason));
        // A sign-in is done again by the person: it is not tested.
        Assert.Equal("needs_reconnect", ConnectionHere(m, "Calendar account").Status);
        Assert.Empty(m.Target.Tested);
        Assert.Empty(TestLines(m));
        Assert.All(m.Target.Created.Preview(MoveId, m.Target.Count("SELECT id FROM teams")), i => Assert.Null(i.Keep));
        AssertTheirAnswerIsNowhere(m);
    }

    [Theory]
    [InlineData(401, "needs_reconnect", "did not work")]
    [InlineData(500, "untested", "without a clear answer")]
    public async Task AFailedTest_IsALineByName_AndTheMoveGoesOn(int status, string expected, string words)
    {
        var m = await NewMove();
        GiveRead(m, "Twilio");
        m.Target.Http.Add(PingUrl, TheirAnswer, status: (HttpStatusCode)status);
        m.Target.Mail.OnOpen = () => throw new MailException(MailFailure.SignIn, TheirAnswer);
        await Send(m, secrets: true);
        Assert.True((await Receive(m))!.Ok);

        Assert.Equal("staged", m.In.StateOf(MoveId));
        Assert.Equal("needs_reconnect", ConnectionHere(m, "Gmail").Status);
        Assert.Equal(expected, ConnectionHere(m, "Twilio account").Status);
        var lines = TestLines(m);
        Assert.Equal(2, lines.Count);
        Assert.Contains(lines, l => l.Contains("Gmail", StringComparison.Ordinal) && l.Contains("did not work", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("Twilio account", StringComparison.Ordinal) && l.Contains(words, StringComparison.Ordinal));
        Assert.Equal(lines, Lines(m).Take(2));   // in front: a long list is cut at its end
        AssertTheirAnswerIsNowhere(m);
    }

    [Fact]
    public async Task AnUnexpectedFailureOfATest_IsALineToo()
    {
        var m = await NewMove();
        m.Target.Mail.OnOpen = () => throw new InvalidOperationException(TheirAnswer);
        await Send(m, secrets: true);
        Assert.True((await Receive(m))!.Ok);
        Assert.Contains("Gmail", Assert.Single(TestLines(m)));
        AssertTheirAnswerIsNowhere(m);
    }

    [Fact]
    public async Task AServerThatNeverAnswers_StopsAtTheLimitForAllTogether_AndTheRestStaysUntested()
    {
        var m = await NewMove();
        GiveRead(m, "Twilio");
        var never = new TaskCompletionSource();
        m.Target.Mail.OnOpen = () => never.Task;   // it does not look at the cancellation either
        m.Target.Http.Add(PingUrl, "{}");
        m.In.TestsAtMost = TimeSpan.FromMilliseconds(300);
        await Send(m, secrets: true);
        Assert.True((await Receive(m))!.Ok);

        Assert.Equal("untested", ConnectionHere(m, "Gmail").Status);
        var line = Assert.Single(TestLines(m));
        Assert.Contains("Gmail", line);
        Assert.Contains("no answer in time", line);
        // The mailbox is the first of the package, so the API is not reached.
        Assert.Empty(m.Target.Http.Requests);
        Assert.Equal("untested", ConnectionHere(m, "Twilio account").Status);
        never.SetResult();
    }

    [Fact]
    public async Task ACancelDuringATest_StopsItAtOnce_AndTakesEverythingBack()
    {
        var m = await NewMove();
        var never = new TaskCompletionSource();
        var opened = new TaskCompletionSource();
        m.Target.Mail.OnOpen = () => { opened.TrySetResult(); return never.Task; };
        m.In.TestsAtMost = TimeSpan.FromMinutes(30);   // only the cancel can end it
        await Send(m, secrets: true);
        var receive = Receive(m);
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        Assert.Equal("restored", await m.In.CancelAsync(MoveId, "test", Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct));
        Assert.Null(await receive);
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
        never.SetResult();
    }

    [Fact]
    public async Task TheConnectionOfAnMcpServer_IsNotTested_AndNothingStarts()
    {
        var m = await NewMove();
        var connection = m.Source.Connection("Files key", "secret", [new("FILES_KEY", "Key", true, null)], ("FILES_KEY", TokenHere));
        m.Source.Sql($"INSERT INTO mcp_servers (name, command, args, env, connection_id, transport, auth, created_at, updated_at) VALUES ('files', 'npx', '[\"-y\",\"files\"]', '[]', {connection}, 'stdio', '{{\"type\":\"none\",\"header\":null}}', {MoveRig.At})");
        m.Source.Sql("INSERT INTO mcp_server_teams (server_id, team_id) SELECT id, $t FROM mcp_servers", ("$t", m.TeamId));
        await Send(m, secrets: true);
        Assert.True((await Receive(m))!.Ok);

        Assert.Equal(TokenHere, m.Target.SecretOf("Files key", "FILES_KEY"));
        Assert.Equal("untested", ConnectionHere(m, "Files key").Status);
        Assert.Contains(m.Target.Log, l => l.EndsWith("test of the Connection Files key: NotTested", StringComparison.Ordinal));
        Assert.Empty(TestLines(m));
    }

    [Fact]
    public async Task AConnectionWithOneSecretMissing_IsNotTested()
    {
        var m = await NewMove();
        GiveRead(m, "Twilio");
        // A field whose value the credential store there has lost: a save by hand would ask for it.
        m.Source.Sql("UPDATE connections SET fields = json_insert(fields, '$[#]', json('{\"key\":\"second\",\"label\":\"Second\",\"secret\":true}')) WHERE name = 'Twilio account'");
        m.Target.Http.Add(PingUrl, "{}");
        await Send(m, secrets: true);
        Assert.True((await Receive(m))!.Ok);

        Assert.Equal(TwilioToken, m.Target.SecretOf("Twilio account", "token"));
        Assert.Empty(m.Target.Http.Requests);
        Assert.Equal("untested", ConnectionHere(m, "Twilio account").Status);
        Assert.DoesNotContain(m.Target.Log, l => l.Contains("test of the Connection Twilio account", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AConnectionThatWasHere_IsNotTested()
    {
        var m = await NewMove(here =>
        {
            var mail = here.Connection("Gmail", "email", MailFields(), ("password", TokenHere));
            here.Sql($"INSERT INTO email_integrations (name, connection_id, created_at, updated_at) VALUES ('Gmail', {mail}, {MoveRig.At})");
        });
        await Send(m, secrets: true);
        Assert.True((await Receive(m))!.Ok);

        Assert.Equal(1, Here(m).Mailboxes);
        Assert.Empty(m.Target.Mail.Opened);
        Assert.Equal("untested", ConnectionHere(m, "Gmail").Status);
        Assert.Equal(TokenHere, m.Target.SecretOf("Gmail", "password"));
    }
}
