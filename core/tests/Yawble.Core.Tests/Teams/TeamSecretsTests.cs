using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;

namespace Yawble.Core.Tests.Teams;

/// <summary>A team's secrets collected on one computer and restored on another, through fakes only: a temp database and an in-memory credential store.</summary>
public class TeamSecretsTests
{
    private const string EnvValue = "env-value-Qm4!distinct-1";
    private const string ApiKey = "sk_live_distinct_value_2";
    private const string OAuthToken = "gho_distinct_oauth_token_3";
    private const string OtherToken = "gho_distinct_oauth_token_4";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Computer : IDisposable
    {
        public TempDb Db = new();
        public MemoryCredentialStore Creds = new();
        public List<string> Audit = [];
        public BusStore Store;
        public TeamEnvVault Vault;
        public ConnectionService Conns;
        public long TeamId;
        public Func<long, CancellationToken, Task>? Test;

        public Computer(string team = "Alpha")
        {
            Db.WithTeams(team);
            Store = new BusStore(Db.ConnectionString);
            Vault = new TeamEnvVault(Creds);
            Conns = new ConnectionService(Creds, Db.ConnectionString);
            TeamId = Scalar($"SELECT id FROM teams WHERE name = '{team}';");
        }

        public TeamSecrets Secrets() => new(Store, Vault, Conns, Audit.Add, (id, ct) => Test is null ? Task.CompletedTask : Test(id, ct));

        public long Scalar(string sql)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        public void Run(string sql)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        public void SetEnv(string name, string value)
        {
            var stored = Store.TeamEnvJson(TeamId);
            var entries = TeamEnvVault.Read(Vault, stored).Shown.Where(e => e.Key != name).Append(new(name, value)).ToList();
            var (json, _) = TeamEnvVault.Write(Vault, entries, stored);
            Store.SetTeamEnv(TeamId, json!);
        }

        /// <summary>A Connection the team reaches through an API offered to every team.</summary>
        public long AddConnection(string name, string kind, string field, string value)
        {
            var id = Conns.Save(null, name, [new(field, field, true, null), new("user", "User", false, "bob")], new Dictionary<string, string> { [field] = value }, kind).Id;
            Run($"INSERT INTO apis (name, base_url, connection_id, enabled_all, created_at, updated_at) VALUES ('api-{name}', 'https://x.test', {id}, 1, '2026-01-01', '2026-01-01');");
            return id;
        }

        public void Dispose() => Db.Dispose();
    }

    private static Computer Source()
    {
        var c = new Computer();
        c.SetEnv("DB_PASSWORD", EnvValue);
        c.AddConnection("Stripe", "secret", "token", ApiKey);
        c.AddConnection("GitHub", "oauth", "access_token", OAuthToken);
        return c;
    }

    private static Computer Destination()
    {
        var c = new Computer();
        c.AddConnection("Stripe", "secret", "token", "old-value-on-destination");
        c.AddConnection("GitHub", "oauth", "access_token", "old-oauth-on-destination");
        return c;
    }

    private static bool Contains(byte[] hay, string value) =>
        hay.AsSpan().IndexOf(Encoding.UTF8.GetBytes(value)) >= 0 || hay.AsSpan().IndexOf(Encoding.Unicode.GetBytes(value)) >= 0;

    [Fact]
    public void Collect_GivesEnvConnectionAndIntegrationToken_ByKind()
    {
        using var src = Source();
        var got = src.Secrets().Collect(src.TeamId);
        Assert.Empty(got.NotReadable);
        Assert.Equal(
            [new SecretItem("teamEnv", "DB_PASSWORD", "", EnvValue), new SecretItem("integrationToken", "GitHub", "access_token", OAuthToken),
             new SecretItem("connection", "Stripe", "token", ApiKey)],
            got.Items.OrderBy(i => i.Name, StringComparer.Ordinal).ToList());
    }

    [Fact]
    public void Collect_LeavesOutAConnectionTheTeamDoesNotReach_AndNamesAnUnreadableVariable()
    {
        using var src = Source();
        src.AddConnection("Unrelated", "secret", "token", "unrelated-secret-value");
        src.Run("UPDATE apis SET enabled_all = 0 WHERE name = 'api-Unrelated';");
        using var lost = new Computer();
        lost.Store.SetTeamEnv(lost.TeamId, src.Store.TeamEnvJson(src.TeamId)); // sealed under the source's key, which this computer lacks
        var got = lost.Secrets().Collect(lost.TeamId);
        Assert.Equal(["DB_PASSWORD"], got.NotReadable);
        Assert.Empty(got.Items);
        Assert.DoesNotContain(src.Secrets().Collect(src.TeamId).Items, i => i.Name == "Unrelated");
    }

    [Fact]
    public void SealedAndRestored_RoundTrip_FromOneComputerToAnother()
    {
        using var src = Source();
        using var dst = Destination();
        var sealedEntry = SecretSeal.SealWithPassphrase(src.Secrets().Collect(src.TeamId).Items, "correct horse battery", 256, 1, 1);
        var items = SecretSeal.OpenWithPassphrase(sealedEntry, "correct horse battery");

        var result = dst.Secrets().Restore(dst.TeamId, items, "Ann", "ANN-LAPTOP", "file");

        Assert.Empty(result.SetAgain);
        Assert.Equal(["DB_PASSWORD", "GitHub/access_token", "Stripe/token"], result.Restored.Order(StringComparer.Ordinal).ToList());
        Assert.Equal(EnvValue, TeamEnvVault.Read(dst.Vault, dst.Store.TeamEnvJson(dst.TeamId)).Values["DB_PASSWORD"]);
        Assert.Equal(ApiKey, dst.Conns.Secrets(dst.Conns.List().Single(c => c.Name == "Stripe").Id)["token"]);
        Assert.Equal(OAuthToken, dst.Conns.Secrets(dst.Conns.List().Single(c => c.Name == "GitHub").Id)["access_token"]);
        Assert.Equal("bob", dst.Conns.List().Single(c => c.Name == "Stripe").Fields.Single(f => f.Key == "user").Shown); // non-secret fields stay
    }

    [Fact]
    public void Restore_KeepsTheVariablesAlreadyThere_AndReplacesTheSameName()
    {
        using var dst = Destination();
        dst.SetEnv("KEEP_ME", "kept-value-1234");
        dst.SetEnv("DB_PASSWORD", "old-db-value");
        dst.Secrets().Restore(dst.TeamId, [new("teamEnv", "DB_PASSWORD", "", EnvValue)], "Ann", "ANN-LAPTOP", "move");
        var env = TeamEnvVault.Read(dst.Vault, dst.Store.TeamEnvJson(dst.TeamId)).Values;
        Assert.Equal(EnvValue, env["DB_PASSWORD"]);
        Assert.Equal("kept-value-1234", env["KEEP_ME"]);
    }

    [Fact]
    public void Restore_NamesWhatItCouldNotWrite_AsSetAgain()
    {
        using var dst = Destination();
        var result = dst.Secrets().Restore(dst.TeamId,
        [
            new("connection", "Missing", "token", "missing-conn-value"),
            new("connection", "Stripe", "nofield", "no-such-field-value"),
            new("teamEnv", "bad name!", "", "bad-name-value"),
            new("teamEnv", "OK_NAME", "", "ok-name-value"),
        ], "Ann", "ANN-LAPTOP", "file");
        Assert.Equal(["OK_NAME"], result.Restored);
        Assert.Equal(["Missing/token", "Stripe/nofield", "bad name!"], result.SetAgain.Order(StringComparer.Ordinal).ToList());
        Assert.Equal("old-value-on-destination", dst.Conns.Secrets(dst.Conns.List().Single(c => c.Name == "Stripe").Id)["token"]);
    }

    [Fact]
    public void Restore_WhenTheCredentialStoreRefuses_ListsEverythingToSetAgain_AndWritesNothing()
    {
        using var dst = Destination();
        dst.Creds.FailWrites = true;
        var result = dst.Secrets().Restore(dst.TeamId,
            [new("teamEnv", "DB_PASSWORD", "", EnvValue), new("connection", "Stripe", "token", ApiKey)], "Ann", "ANN-LAPTOP", "file");
        Assert.Empty(result.Restored);
        Assert.Equal(["DB_PASSWORD", "Stripe/token"], result.SetAgain.Order(StringComparer.Ordinal).ToList());
        Assert.Equal("{}", dst.Store.TeamEnvJson(dst.TeamId));
    }

    [Fact]
    public void Restore_AuditNamesEachSecretAndWhoCarriedIt_NeverAValue()
    {
        using var src = Source();
        using var dst = Destination();
        var items = src.Secrets().Collect(src.TeamId).Items.Append(new SecretItem("connection", "Missing", "token", "missing-conn-value")).ToList();
        dst.Secrets().Restore(dst.TeamId, items, "Ann", "ANN-LAPTOP", "move");

        Assert.Equal(items.Count, dst.Audit.Count);
        foreach (var line in dst.Audit)
        {
            Assert.Contains("carried by Ann from ANN-LAPTOP via move", line);
            foreach (var i in items) Assert.DoesNotContain(i.Value, line);
        }
        Assert.Contains(dst.Audit, l => l.Contains("restored") && l.Contains("DB_PASSWORD"));
        Assert.Contains(dst.Audit, l => l.Contains("set again") && l.Contains("Missing/token"));
    }

    [Fact]
    public void Restore_WritesOnlyThroughTheVault_NoPlainValueInTheDatabaseFileOrFolder()
    {
        using var src = Source();
        using var dst = Destination();
        var items = src.Secrets().Collect(src.TeamId).Items;
        dst.Secrets().Restore(dst.TeamId, items, "Ann", "ANN-LAPTOP", "file");

        Assert.StartsWith("{", dst.Store.TeamEnvJson(dst.TeamId));
        Assert.Contains(TeamEnvVault.SealedPrefix, dst.Store.TeamEnvJson(dst.TeamId));
        foreach (var file in Directory.EnumerateFiles(dst.Db.Dir, "*", SearchOption.AllDirectories))
        {
            byte[] bytes;
            using (var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var m = new MemoryStream()) { s.CopyTo(m); bytes = m.ToArray(); }
            foreach (var i in items) Assert.False(Contains(bytes, i.Value), $"{i.Label} found in {Path.GetFileName(file)}");
        }
        // The values reached the credential store only as the connections' own entries; the variable only sealed.
        Assert.DoesNotContain(dst.Creds.Keys, k => dst.Creds.Get(k) == EnvValue);
        Assert.Contains(dst.Creds.Keys, k => dst.Creds.Get(k) == ApiKey);
    }

    [Fact]
    public async Task TestTokens_AFailingToken_GivesSignInAgain()
    {
        using var dst = Destination();
        var github = dst.Conns.List().Single(c => c.Name == "GitHub").Id;
        var calls = new List<long>();
        dst.Test = (id, _) => { calls.Add(id); return id == github ? Task.FromException(new InvalidOperationException("401 " + OtherToken)) : Task.CompletedTask; };

        var failed = await dst.Secrets().TestTokens(dst.TeamId, ct: Ct);

        Assert.Equal(["sign in again: GitHub"], failed);
        Assert.Equal([github], calls); // only the OAuth connection is called; the API key is not
        Assert.DoesNotContain(dst.Audit, l => l.Contains(OtherToken));
    }

    [Fact]
    public async Task TestTokens_WorkingTokens_GiveNothing_AndOnlyTheNamedOnesAreCalled()
    {
        using var dst = Destination();
        dst.AddConnection("Slack", "oauth", "access_token", "slack-token-value-1");
        var calls = new List<long>();
        dst.Test = (id, _) => { calls.Add(id); return Task.CompletedTask; };

        Assert.Empty(await dst.Secrets().TestTokens(dst.TeamId, ["Slack/access_token"], Ct));
        Assert.Equal([dst.Conns.List().Single(c => c.Name == "Slack").Id], calls);
    }
}
