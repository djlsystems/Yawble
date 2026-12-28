using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using Xunit;
using Yawble.Core.Connections;
using Yawble.Core.Email;

namespace Yawble.Core.Tests.Teams;

/// <summary>What a move that creates does not do: no call to an address of the package, no program started, whatever secrets came with it.</summary>
public partial class TeamMoveCreatesTests
{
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

    /// <summary>Gives an API of the source a sign-in and a read that is allowed for the team: something a Test could call.</summary>
    private static void GiveRead(Move m, string api)
    {
        var id = m.Source.Count("SELECT id FROM apis WHERE name = $n", ("$n", api));
        m.Source.Sql("UPDATE apis SET auth = '{\"type\":\"bearer\",\"name\":null,\"description\":\"d\"}' WHERE id = $i", ("$i", id));
        m.Source.Sql("INSERT INTO api_commands (api_id, path, summary, method, route, params, class, class_source, class_reason, first_seen_at, last_seen_at) VALUES ($i, 'ping', 's', 'GET', '/ping', '{\"type\":\"object\"}', 'readonly', 'method', 'r', '2026-01-01', '2026-01-01')", ("$i", id));
        m.Source.Sql("INSERT INTO api_rules (api_id, team_id, pattern, decision, created_at) VALUES ($i, $t, 'ping', 'allow', '2026-01-01')", ("$i", id), ("$t", m.TeamId));
    }

    private static ConnectionView ConnectionHere(Move m, string name) => m.Target.Connections.List().Single(c => c.Name == name);
    private static List<string> Lines(Move m) => [.. RecordOf(m)["lines"]!.AsArray().Select(l => l!.GetValue<string>())];

    [Fact]
    public async Task ACreatingImportWithSecrets_MakesNoHttpRequest_OpensNoMailbox_AndLeavesEveryConnectionUntested()
    {
        var m = await NewMove();
        GiveRead(m, "Twilio");
        m.Target.Http.Add(PingUrl, "{}");
        await Send(m, secrets: true);
        Assert.True((await Receive(m))!.Ok);

        Assert.Equal(TwilioToken, m.Target.SecretOf("Twilio account", "token"));   // the secrets were written, and nothing used them
        Assert.Empty(m.Target.Http.Requests);
        Assert.Empty(m.Target.Mail.Opened);
        Assert.Empty(m.Target.Tested);
        Assert.Equal("untested", ConnectionHere(m, "Gmail").Status);
        Assert.Equal("untested", ConnectionHere(m, "Twilio account").Status);
        // A sign-in is done again by the person.
        Assert.Equal("needs_reconnect", ConnectionHere(m, "Calendar account").Status);
        Assert.DoesNotContain(Lines(m), l => l.Contains("tested", StringComparison.Ordinal));
        Assert.DoesNotContain(m.Target.Log, l => l.Contains("test of the Connection", StringComparison.Ordinal));
        Assert.All(m.Target.Created.Preview(MoveId, m.Target.Count("SELECT id FROM teams")), i => Assert.Null(i.Keep));

        // The Ready list says that the mailbox is not tested, and reading it tests nothing either.
        Assert.Equal("Gmail", Assert.Single(await NotTestedHere(m)).Name);
        Assert.Empty(m.Target.Http.Requests);
        Assert.Empty(m.Target.Mail.Opened);
        Assert.Empty(m.Target.Tested);
        Assert.Equal("untested", ConnectionHere(m, "Gmail").Status);
    }

    private static async Task<List<Core.Teams.ReadyItem>> NotTestedHere(Move m) =>
        [.. (await m.Target.Engine.ReadyChecklistAsync(m.Target.Count("SELECT id FROM teams"), Ct)).Where(i => i.Kind == Core.Teams.TeamReadyChecklist.NotTested)];

    [Theory]
    [InlineData("works", null)]
    [InlineData("untested", "the mailbox Gmail has not been tested on this computer: scripts that use it may fail")]
    [InlineData("needs_reconnect", "the last test of the mailbox Gmail failed: refused")]
    public async Task AReusedMailbox_HasAnItemOnlyWhenItDoesNotWorkHere(string status, string? fails)
    {
        var m = await NewMove(here =>
        {
            var mail = here.Connection("Gmail", "email", MailFields(), ("password", TokenHere));
            here.Sql($"INSERT INTO email_integrations (name, connection_id, created_at, updated_at) VALUES ('Gmail', {mail}, {MoveRig.At})");
            here.Connections.MarkStatus(mail, status, status == "needs_reconnect" ? "refused" : null);
        });
        await Send(m, secrets: true);
        Assert.True((await Receive(m))!.Ok);

        Assert.Equal(1, Here(m).Mailboxes);
        Assert.Equal(fails is null ? [] : [fails], (await NotTestedHere(m)).Select(i => i.Fails));
        Assert.Empty(m.Target.Mail.Opened);
        Assert.Equal(status, ConnectionHere(m, "Gmail").Status);
    }

    [Fact]
    public async Task ACreatingImportWithSecrets_StillMovesWhenTheOtherSideWouldNeverAnswer()
    {
        var m = await NewMove();
        var never = new TaskCompletionSource();
        m.Target.Mail.OnOpen = () => never.Task;   // would hang a Test; nothing calls it
        await Send(m, secrets: true);
        Assert.True((await Receive(m))!.Ok);
        Assert.Equal("staged", m.In.StateOf(MoveId));
        Assert.Empty(m.Target.Mail.Opened);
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
        Assert.DoesNotContain(m.Target.Log, l => l.Contains("test of the Connection", StringComparison.Ordinal));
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
