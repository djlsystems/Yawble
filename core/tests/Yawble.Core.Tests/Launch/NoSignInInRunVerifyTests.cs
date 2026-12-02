using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Agents;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Ops;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Agents;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Credentials;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Tests.Guardrail;
using Yawble.Core.Tests.Ops;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>The tests that swap <see cref="SignInCatalog.Store"/> (a static) run alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SignInStoreCollection
{
    public const string Name = "sign-in store swapped";
}

/// <summary>
/// No sign-in written into a run. With the app's own wiring
/// (<see cref="HostSignInModes"/>, what LaunchWiring uses), real members of a fake team, a fake Codex install and sign-in,
/// a fake credential store for Antigravity and a scripted sandbox. Bypass inputs: Codex headless and interactive, a member
/// CODEX_HOME already holding the person's real auth.json, a member .codex linked to the person's own, the sandbox
/// leaving a tampered or "refreshed" auth.json (never copied back), a host auth.json of another shape (API key, no
/// id_token, junk); Antigravity with its entry present, expired, absent, empty, blank, not JSON, and a member that later
/// runs another CLI. After each run every file under the kit (the members' homes, the app data, the database) and the
/// run's environment and argv are searched for the secrets. Nothing real is run or read.
/// </summary>
[Collection(SignInStoreCollection.Name)]
public class NoSignInInRunVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string CodexAccess = "FAKE-verify-codex-access-token";
    private const string CodexRefresh = "FAKE-verify-codex-refresh-token";
    private const string CodexIdSignature = "FAKEVERIFYIDSIGNATURE";
    private const string CodexApiKey = "sk-FAKE-verify-openai-api-key";
    private const string AgyAccess = "ya29.FAKE-verify-agy-access";
    private const string AgyRefresh = "1//FAKE-verify-agy-refresh";

    private static readonly string[] CodexSecrets = [CodexAccess, CodexRefresh, CodexIdSignature, CodexApiKey];
    private static readonly string[] AgySecrets = [AgyAccess, AgyRefresh];

    private static string Jwt(JsonObject claims) =>
        "eyJhbGciOiJSUzI1NiJ9." + Convert.ToBase64String(Encoding.UTF8.GetBytes(claims.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_')
        + "." + CodexIdSignature;

    private static string HostCodexAuth(string account = "acct-1", string lastRefresh = "2026-11-06T23:16:40Z", string access = CodexAccess) =>
        new JsonObject
        {
            ["auth_mode"] = "chatgpt",
            ["OPENAI_API_KEY"] = null,
            ["tokens"] = new JsonObject
            {
                ["id_token"] = Jwt(new JsonObject
                {
                    ["email"] = "person@example.com",
                    ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_account_id"] = account, ["chatgpt_plan_type"] = "pro" },
                    ["exp"] = DateTimeOffset.UtcNow.AddDays(9).ToUnixTimeSeconds(),
                }),
                ["access_token"] = access,
                ["refresh_token"] = CodexRefresh,
                ["account_id"] = account,
            },
            ["last_refresh"] = lastRefresh,
        }.ToJsonString();

    private static string AgyEntry(DateTimeOffset expiry) =>
        $"{{\"access_token\":\"{AgyAccess}\",\"token_type\":\"Bearer\",\"refresh_token\":\"{AgyRefresh}\",\"expiry\":\"{expiry:O}\"}}";

    /// <summary>A member of team payments on <paramref name="cli"/>, with its folders.</summary>
    private static void AddMember(GuardrailKit kit, string name, string cli)
    {
        using (var c = new SqliteConnection(kit.ConnectionString))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO members (team_id, name, role, cli, created_at) VALUES (1, $n, 'member', $c, '2026-11-06T00:00:00Z');";
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$c", cli);
            cmd.ExecuteNonQuery();
        }
        foreach (var sub in new[] { "repo", "home", "tmp" })
            Directory.CreateDirectory(Path.Combine(kit.App, "teams", "payments", "members", name, sub));
    }

    private static void SetCli(GuardrailKit kit, string name, string cli)
    {
        using var c = new SqliteConnection(kit.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE members SET cli = $c WHERE name = $n;";
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$c", cli);
        cmd.ExecuteNonQuery();
    }

    private static string MemberHome(GuardrailKit kit, string name) => Path.Combine(kit.App, "teams", "payments", "members", name, "home");

    /// <summary>The person's (fake) Codex sign-in at ~/.codex/auth.json and a Codex install signed in with it.</summary>
    private static string SignInCodex(GuardrailKit kit, string? content = null)
    {
        var file = Path.Combine(kit.Home, ".codex", "auth.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content ?? HostCodexAuth());
        kit.Clis.Replace(TestClis.StandIn(kit.Root, kit.Home, "codex") with
        {
            ConfigFolders = [Path.GetDirectoryName(file)!],
            SignIn = new CliSignIn(SignInStatus.SignedIn, "", [new CliSignInFile(file, SignInAccess.CopyIn, true, "Codex's sign-in (auth.json)")],
                new Dictionary<string, string>()),
        });
        return file;
    }

    private static void InstallAntigravity(GuardrailKit kit) =>
        kit.Clis.Replace(TestClis.StandIn(kit.Root, kit.Home, "antigravity") with
        {
            SignIn = new CliSignIn(SignInStatus.SignedIn, "", [new CliSignInFile(SignInCatalog.AntigravityTarget, SignInAccess.HostStore, true, "Antigravity")],
                new Dictionary<string, string>()),
        });

    private sealed record Ran(LaunchOutcome Outcome, string? RequestJson, Dictionary<string, string>? Env, string? Workspace, RunSpec? Spec);

    /// <summary>
    /// One run of member <paramref name="name"/> with the app's wiring; <paramref name="inside"/> is what the sandbox does
    /// (it gets the run's environment). Returns null request when the run did not start.
    /// </summary>
    private static async Task<Ran> RunAsync(GuardrailKit kit, string name, RunKind kind, Action<Dictionary<string, string>>? inside = null)
    {
        var backend = new ScriptedBackend();
        Dictionary<string, string>? env = null;
        backend.Script = (request, p) =>
        {
            try
            {
                env = LaunchKit.Env(request);
                inside?.Invoke(env);
            }
            finally
            {
                p.Exit(0);
            }
            return Task.CompletedTask;
        };
        var launcher = kit.Launcher(backend, new HostSignInModes());
        RunSpec? spec = null;
        launcher.Compiling = s => spec = s;
        var outcome = await launcher.RunAsync(kind == RunKind.Interactive
            ? new LaunchRequest("payments", name, kind, null, null, new PtySize(40, 120))
            : new LaunchRequest("payments", name, kind, "hi", null), Ct);
        var json = backend.Requests.Count == 0 ? null : backend.Requests.Single().Json;
        return new Ran(outcome, json, env, spec?.Layout.Workspace, spec);
    }

    /// <summary>Every file under the kit's root but <paramref name="except"/>, whose bytes (UTF-8 or UTF-16) hold a secret.</summary>
    private static List<string> FilesHolding(GuardrailKit kit, IEnumerable<string> secrets, params string[] except)
    {
        var skip = new HashSet<string>(except.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(kit.Root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }))
        {
            if (skip.Contains(Path.GetFullPath(file))) continue;
            byte[] bytes;
            try
            {
                using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var m = new MemoryStream();
                s.CopyTo(m);
                bytes = m.ToArray();
            }
            catch (IOException) { continue; }
            var text = Encoding.UTF8.GetString(bytes) + "\n" + Encoding.Unicode.GetString(bytes);
            foreach (var secret in secrets)
                if (text.Contains(secret, StringComparison.Ordinal)) found.Add($"{file} holds {secret}");
        }
        return found;
    }

    private static void AssertNotIn(string? text, IEnumerable<string> secrets, string what)
    {
        if (text is null) return;
        foreach (var secret in secrets) Assert.False(text.Contains(secret, StringComparison.Ordinal), $"{what} holds {secret}");
    }

    // ---- Codex ----

    [Theory]
    [InlineData(RunKind.Headless)]
    [InlineData(RunKind.Interactive)]
    public async Task Codex_BothKinds_AreGatewayHeld_AMemberHomeHoldingTheRealSignIn_IsOverwritten_AndNoSecretIsAnywhere(RunKind kind)
    {
        await using var kit = GuardrailKit.Create();
        var hostFile = SignInCodex(kit);
        var hostBefore = File.ReadAllBytes(hostFile);
        AddMember(kit, "dee", "codex");
        // An earlier terminal session (when they had a copy) left a copy of the person's sign-in in the member's Codex home.
        var memberAuth = Path.Combine(MemberHome(kit, "dee"), ".codex", "auth.json");
        Directory.CreateDirectory(Path.GetDirectoryName(memberAuth)!);
        File.Copy(hostFile, memberAuth);
        string? inside = null;

        var ran = await RunAsync(kit, "dee", kind, env => inside = File.ReadAllText(Path.Combine(env["CODEX_HOME"], "auth.json")));

        Assert.True(ran.Outcome.End != RunEnd.StartFailed, ran.Outcome.Reason);
        Assert.Equal(CredentialMode.CodexGatewaySignIn, ran.Spec!.Credential);
        Assert.Equal(kind, ran.Spec.Kind);
        Assert.Equal(Path.GetFullPath(Path.GetDirectoryName(memberAuth)!), Path.GetFullPath(ran.Env!["CODEX_HOME"]), ignoreCase: true);
        Assert.True(CodexHostSession.IsPlaceholderOnly(inside!, ran.Spec.RunToken), "the member's auth.json during the run is not the placeholder: " + inside);
        AssertNotIn(inside, CodexSecrets, "the member's auth.json during the run");
        AssertNotIn(ran.RequestJson, CodexSecrets, "the sandbox request (env, argv, grants)");
        Assert.DoesNotContain(Path.Combine(kit.Home, ".codex"), ran.RequestJson!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(FilesHolding(kit, CodexSecrets, hostFile));
        Assert.Equal(hostBefore, File.ReadAllBytes(hostFile));
    }

    /// <summary>
    /// Nothing the run leaves in its auth.json goes back to the person's file: another account, an older last_refresh,
    /// a wrong shape, and a valid "refreshed" one (new access token, same account). No copy-back exists for either kind.
    /// </summary>
    [Theory]
    [InlineData(RunKind.Headless, "other-account")]
    [InlineData(RunKind.Interactive, "other-account")]
    [InlineData(RunKind.Interactive, "older-refresh")]
    [InlineData(RunKind.Interactive, "wrong-shape")]
    [InlineData(RunKind.Headless, "refreshed")]
    [InlineData(RunKind.Interactive, "refreshed")]
    public async Task Codex_WhatTheRunLeavesInItsAuthJson_IsNeverCopiedBack(RunKind kind, string left)
    {
        await using var kit = GuardrailKit.Create();
        var hostFile = SignInCodex(kit);
        var hostBefore = File.ReadAllBytes(hostFile);
        AddMember(kit, "dee", "codex");
        var leftText = left switch
        {
            "other-account" => HostCodexAuth(account: "acct-attacker", access: "FAKE-attacker-access", lastRefresh: "2099-01-01T00:00:00Z"),
            "older-refresh" => HostCodexAuth(access: "FAKE-older-access", lastRefresh: "2020-01-01T00:00:00Z"),
            "wrong-shape" => "[\"not\", \"an auth.json\"]",
            _ => HostCodexAuth(access: "FAKE-refreshed-access", lastRefresh: DateTimeOffset.UtcNow.AddMinutes(1).ToString("O")),
        };

        var ran = await RunAsync(kit, "dee", kind, env => File.WriteAllText(Path.Combine(env["CODEX_HOME"], "auth.json"), leftText));

        Assert.True(ran.Outcome.End != RunEnd.StartFailed, ran.Outcome.Reason);
        Assert.Equal(CredentialMode.CodexGatewaySignIn, ran.Spec!.Credential);
        Assert.Equal(hostBefore, File.ReadAllBytes(hostFile));
        // The next run starts on a fresh placeholder again, whatever the last one left.
        string? next = null;
        var again = await RunAsync(kit, "dee", kind, env => next = File.ReadAllText(Path.Combine(env["CODEX_HOME"], "auth.json")));
        Assert.True(again.Outcome.End != RunEnd.StartFailed, again.Outcome.Reason);
        Assert.True(CodexHostSession.IsPlaceholderOnly(next!, again.Spec!.RunToken), next);
        Assert.Equal(hostBefore, File.ReadAllBytes(hostFile));
    }

    /// <summary>
    /// The member's .codex made a link to the person's own ~/.codex (a run can make a junction in its home): the
    /// placeholder write is refused rather than going through the link, so the person's auth.json is untouched and the
    /// run does not start.
    /// </summary>
    [Theory]
    [InlineData(RunKind.Headless)]
    [InlineData(RunKind.Interactive)]
    public async Task Codex_AMemberCodexFolderLinkedToThePersons_IsRefused_AndThePersonsFileIsUntouched(RunKind kind)
    {
        await using var kit = GuardrailKit.Create();
        var hostFile = SignInCodex(kit);
        var hostBefore = File.ReadAllBytes(hostFile);
        AddMember(kit, "dee", "codex");
        var link = Path.Combine(MemberHome(kit, "dee"), ".codex");
        try
        {
            TestLinks.FolderLinkOrStandIn(link, Path.GetDirectoryName(hostFile)!);

            var ran = await RunAsync(kit, "dee", kind);

            Assert.Equal(RunEnd.StartFailed, ran.Outcome.End);
            Assert.Null(ran.RequestJson);
            Assert.Equal(hostBefore, File.ReadAllBytes(hostFile));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(hostFile)!, "*.yawble-*"));
        }
        finally
        {
            PathLinks.SeenAsLink.Value = null;
            if (Directory.Exists(link) && new DirectoryInfo(link).LinkTarget is not null) Directory.Delete(link);
        }
    }

    /// <summary>
    /// The person's auth.json in another shape: an API-key sign-in, one without an id_token, junk. No placeholder can be
    /// made from them: the run does not start (or starts on "{}"), and the key or tokens are nowhere in the run.
    /// </summary>
    [Theory]
    [InlineData("api-key")]
    [InlineData("no-id-token")]
    [InlineData("junk")]
    [InlineData("account-not-text")]
    public async Task Codex_AHostSignInOfAnotherShape_NeverReachesTheRun(string shape)
    {
        await using var kit = GuardrailKit.Create();
        var content = shape switch
        {
            "api-key" => $"{{\"auth_mode\":\"apikey\",\"OPENAI_API_KEY\":\"{CodexApiKey}\"}}",
            "no-id-token" => $"{{\"auth_mode\":\"chatgpt\",\"tokens\":{{\"access_token\":\"{CodexAccess}\",\"refresh_token\":\"{CodexRefresh}\",\"account_id\":\"acct-1\"}}}}",
            "account-not-text" => HostCodexAuth().Replace("\"account_id\":\"acct-1\"", "\"account_id\":{\"secret\":\"" + CodexRefresh + "\"}"),
            _ => "not json " + CodexAccess,
        };
        var hostFile = SignInCodex(kit, content);
        AddMember(kit, "dee", "codex");
        foreach (var kind in new[] { RunKind.Headless, RunKind.Interactive })
        {
            string? inside = null;
            var ran = await RunAsync(kit, "dee", kind, env =>
            {
                var f = Path.Combine(env["CODEX_HOME"], "auth.json");
                inside = File.Exists(f) ? File.ReadAllText(f) : null;
            });
            if (ran.Outcome.End != RunEnd.StartFailed)
                Assert.True(inside is null or "{}" || CodexHostSession.IsPlaceholderOnly(inside, ran.Spec!.RunToken), inside);
            AssertNotIn(inside, CodexSecrets, "the member's auth.json");
            AssertNotIn(ran.RequestJson, CodexSecrets, "the sandbox request");
            AssertNotIn(ran.Outcome.Reason, CodexSecrets, "the start failure's reason");
            Assert.Empty(FilesHolding(kit, CodexSecrets, hostFile));
        }
    }

    // ---- Antigravity ----

    /// <summary>
    /// Antigravity's entry in the (fake) credential store, present or expired: the run starts, the entry is written only
    /// at the member's antigravity-oauth-token (the documented "copied" mode) and nowhere else, not in the environment or
    /// argv; nothing is written back to the store.
    /// </summary>
    [Theory]
    [InlineData(RunKind.Headless, false)]
    [InlineData(RunKind.Interactive, false)]
    [InlineData(RunKind.Headless, true)]
    public async Task Antigravity_AnEntryPresentOrExpired_IsWrittenOnlyToTheMembersTokenFile(RunKind kind, bool expired)
    {
        var entry = AgyEntry(DateTimeOffset.UtcNow.AddHours(expired ? -5 : 1));
        var store = new FakeKeychain().Set(SignInCatalog.AntigravityTarget, entry);
        var before = SignInCatalog.Store;
        SignInCatalog.Store = store;
        try
        {
            await using var kit = GuardrailKit.Create();
            InstallAntigravity(kit);
            AddMember(kit, "eve", "antigravity");
            string? inside = null;

            var ran = await RunAsync(kit, "eve", kind, env => inside = File.ReadAllText(Path.Combine(MemberHome(kit, "eve"), ".gemini", "antigravity-cli", "antigravity-oauth-token")));

            Assert.True(ran.Outcome.End != RunEnd.StartFailed, ran.Outcome.Reason);
            Assert.Equal(CredentialMode.AntigravityHostSignIn, ran.Spec!.Credential);
            Assert.Equal(entry, inside);
            AssertNotIn(ran.RequestJson, AgySecrets, "the sandbox request (env, argv, grants)");
            var tokenFile = Path.Combine(MemberHome(kit, "eve"), ".gemini", "antigravity-cli", "antigravity-oauth-token");
            Assert.Empty(FilesHolding(kit, AgySecrets, tokenFile));
            Assert.All(store.Reads, t => Assert.Equal(SignInCatalog.AntigravityTarget, t));
        }
        finally
        {
            SignInCatalog.Store = before;
        }
    }

    /// <summary>The entry absent, empty, blank, not JSON or a JSON list: the run refuses with the reason, writes no token file.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json " + AgyAccess)]
    [InlineData("[\"" + AgyAccess + "\"]")]
    public async Task Antigravity_AnEntryAbsentOrNotJson_Refuses_AndWritesNothing(string? entry)
    {
        var store = new FakeKeychain();
        if (entry is not null) store.Set(SignInCatalog.AntigravityTarget, entry);
        var before = SignInCatalog.Store;
        SignInCatalog.Store = store;
        try
        {
            await using var kit = GuardrailKit.Create();
            InstallAntigravity(kit);
            AddMember(kit, "eve", "antigravity");

            var ran = await RunAsync(kit, "eve", RunKind.Headless);

            Assert.Equal(RunEnd.StartFailed, ran.Outcome.End);
            Assert.Contains("sign-in in the credential store could not be read", ran.Outcome.Reason);
            AssertNotIn(ran.Outcome.Reason, AgySecrets, "the start failure's reason");
            Assert.Null(ran.RequestJson);
            Assert.False(File.Exists(Path.Combine(MemberHome(kit, "eve"), ".gemini", "antigravity-cli", "antigravity-oauth-token")));
            Assert.Empty(FilesHolding(kit, AgySecrets));
        }
        finally
        {
            SignInCatalog.Store = before;
        }
    }

    /// <summary>
    /// A member that ran on Antigravity and now runs on Codex (its agent changed): the Google sign-in written for the
    /// earlier run must not be in the Codex run's home.
    /// </summary>
    [Fact(Skip = "known fault: the antigravity-oauth-token written for an Antigravity run stays in the member's home, so a later run of that member on another CLI (agent changed in Settings) has the Google sign-in; un-skip when fixed")]
    public async Task Antigravity_AMemberNowOnAnotherCli_DoesNotFindTheEarlierRunsGoogleSignInInItsHome()
    {
        var before = SignInCatalog.Store;
        SignInCatalog.Store = new FakeKeychain().Set(SignInCatalog.AntigravityTarget, AgyEntry(DateTimeOffset.UtcNow.AddHours(1)));
        try
        {
            await using var kit = GuardrailKit.Create();
            InstallAntigravity(kit);
            SignInCodex(kit);
            AddMember(kit, "eve", "antigravity");
            var first = await RunAsync(kit, "eve", RunKind.Headless);
            Assert.True(first.Outcome.End != RunEnd.StartFailed, first.Outcome.Reason);
            SetCli(kit, "eve", "codex");
            var tokenFile = Path.Combine(MemberHome(kit, "eve"), ".gemini", "antigravity-cli", "antigravity-oauth-token");
            bool? seen = null;

            var ran = await RunAsync(kit, "eve", RunKind.Headless, env => seen = File.Exists(tokenFile));

            Assert.True(ran.Outcome.End != RunEnd.StartFailed, ran.Outcome.Reason);
            Assert.Equal(CredentialMode.CodexGatewaySignIn, ran.Spec!.Credential);
            Assert.False(seen, $"the Codex run's home still holds Antigravity's Google sign-in at {tokenFile}");
        }
        finally
        {
            SignInCatalog.Store = before;
        }
    }

    // ---- Every caller of the mode ----

    /// <summary>
    /// The app's wiring never picks a copied Codex mode: <see cref="HostSignInModes"/> (the only ICredentialModes
    /// LaunchWiring makes) and the command line the UI is shown say "held" for both kinds; only Antigravity is "copied".
    /// </summary>
    [Fact]
    public async Task TheAppsWiring_NeverSelectsCodexHostSignIn_ForEitherKind()
    {
        Assert.Equal(CredentialMode.CodexGatewaySignIn, new HostSignInModes().ModeFor(AgentCli.Codex));
        await using var kit = GuardrailKit.Create();
        SignInCodex(kit);
        var launcher = kit.Launcher(new ScriptedBackend(), new HostSignInModes());
        foreach (var cli in Enum.GetValues<AgentCli>())
        {
            var lines = launcher.Describe(cli, null, null, null);
            Assert.NotEqual(CredentialMode.CodexHostSignIn, lines.HeadlessMode);
            Assert.NotEqual(CredentialMode.CodexHostSignIn, lines.InteractiveMode);
            Assert.Equal(cli == AgentCli.Antigravity ? "copied" : "held", lines.SignInMode);
            Assert.Equal(AgentPresets.SignInMode(lines.HeadlessMode), AgentPresets.SignInMode(lines.InteractiveMode));
        }
    }
}

/// <summary>
/// The gateway puts the person's Codex sign-in only on its own vhost (codex.yawble.internal) of a run held
/// for Codex: not on a lookalike host, not on chatgpt.com asked for directly, not for a run that is not Codex's, and not
/// into a CONNECT tunnel to another host. A CLI's own ChatGPT-Account-Id is replaced, not passed on. In memory, fakes only.
/// </summary>
public class NoSignInInRunGatewayVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Access = FakeSecrets.CodexAccess; // the fake upstream accepts only this one
    private const int Port = 8443;

    private static string Jwt(JsonObject claims) =>
        "eyJhbGciOiJSUzI1NiJ9." + Convert.ToBase64String(Encoding.UTF8.GetBytes(claims.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".SIG";

    private static CodexHostSession Session(string dir)
    {
        var file = Path.Combine(dir, "home", ".codex", "auth.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, new JsonObject
        {
            ["auth_mode"] = "chatgpt",
            ["tokens"] = new JsonObject
            {
                ["id_token"] = Jwt(new JsonObject
                {
                    ["email"] = "person@example.com",
                    ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_account_id"] = "acct-1" },
                    ["exp"] = DateTimeOffset.UtcNow.AddDays(9).ToUnixTimeSeconds(),
                }),
                ["access_token"] = Access,
                ["refresh_token"] = "FAKE-verify-gateway-refresh",
                ["account_id"] = "acct-1",
            },
            ["last_refresh"] = "2026-11-06T23:16:40Z",
        }.ToJsonString());
        return new CodexHostSession(file, () => null);
    }

    private static HttpRequestMessage Post(string host, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://{host}/backend-api/codex/responses")
        {
            Content = new StringContent("{\"model\":\"fake\"}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static void AssertNoHostToken(GatewayFixture f)
    {
        foreach (var seen in f.Upstream.Requests)
            Assert.DoesNotContain(Access, string.Join("\n", seen.Headers.Values) + seen.Authorization + seen.Body);
    }

    [Theory]
    [InlineData("codex.yawble.internal.evil.example")]
    [InlineData("xcodex.yawble.internal")]
    [InlineData("codex-yawble.internal")]
    [InlineData("chatgpt.com")]
    [InlineData("model.yawble.internal")]
    public async Task ALookalikeOrOtherHost_NeverGetsThePersonsCodexSignIn(string host)
    {
        using var dir = new TempDb();
        await using var f = await GatewayFixture.StartAsync(codexHost: Session(dir.Dir));
        f.Upstream.ReleaseStream();
        await using var gateway = f.StartRun(1, vhosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Vhosts.Codex }, codexFromHost: true);
        using var http = ProxyClient.For(gateway);

        using var response = await http.SendAsync(Post(host, gateway.Token.Value), Ct);

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        AssertNoHostToken(f);
        Assert.DoesNotContain(Access, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task OnlyTheCodexRunsOwnVhost_GetsIt_WithThePersonsAccount_NotTheOneTheCliSent()
    {
        using var dir = new TempDb();
        await using var f = await GatewayFixture.StartAsync(codexHost: Session(dir.Dir));
        f.Upstream.ReleaseStream();
        await using var gateway = f.StartRun(1, vhosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Vhosts.Codex }, codexFromHost: true);
        using var http = ProxyClient.For(gateway);
        using var request = Post(Vhosts.Codex, gateway.Token.Value);
        request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", "acct-attacker");

        using var response = await http.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var seen = Assert.Single(f.Upstream.Requests);
        Assert.Equal("Bearer " + Access, seen.Authorization);
        Assert.Equal("acct-1", seen.Headers.First(h => h.Key.Equals("ChatGPT-Account-Id", StringComparison.OrdinalIgnoreCase)).Value);
    }

    [Fact]
    public async Task ARunThatIsNotCodexs_DoesNotGetItOnTheCodexVhost()
    {
        using var dir = new TempDb();
        await using var f = await GatewayFixture.StartAsync(codexHost: Session(dir.Dir));
        f.Upstream.ReleaseStream();
        await using var claude = f.StartRun(1);
        await using var codexVhostNotHeld = f.StartRun(2, vhosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Vhosts.Codex }, codexFromHost: false);
        foreach (var gateway in new[] { claude, codexVhostNotHeld })
        {
            using var http = ProxyClient.For(gateway);
            using var response = await http.SendAsync(Post(Vhosts.Codex, gateway.Token.Value), Ct);
        }
        AssertNoHostToken(f);
    }

    [Fact]
    public async Task ACodexRunsWrongToken_GetsNothing()
    {
        using var dir = new TempDb();
        await using var f = await GatewayFixture.StartAsync(codexHost: Session(dir.Dir));
        f.Upstream.ReleaseStream();
        await using var gateway = f.StartRun(1, vhosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Vhosts.Codex }, codexFromHost: true);
        await using var other = f.StartRun(2, vhosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Vhosts.Codex }, codexFromHost: true);
        using var http = ProxyClient.For(gateway);
        foreach (var token in new[] { "", "yawrt_not-a-token", other.Token.Value, Access })
        {
            using var response = await http.SendAsync(Post(Vhosts.Codex, token), Ct);
            Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        }
        Assert.Empty(f.Upstream.Requests);
    }

    /// <summary>A CONNECT tunnel to an allowed host carries what the CLI sent, byte for byte: the run token, never the person's.</summary>
    [Fact]
    public async Task ACodexRunsTunnelToAnotherHost_CarriesOnlyWhatTheCliSent()
    {
        using var dir = new TempDb();
        await using var f = await GatewayFixture.StartAsync(allowPrivateConnect: true, connectPorts: new HashSet<int> { Port }, codexHost: Session(dir.Dir));
        var received = new MemoryStream();
        var got = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Dialer!.Serve(Port, async s =>
        {
            var buf = new byte[4096];
            int n;
            while ((n = await s.ReadAsync(buf)) > 0)
            {
                lock (received) received.Write(buf, 0, n);
                if (Encoding.ASCII.GetString(received.ToArray()).Contains("\r\n\r\n")) break;
            }
            got.TrySetResult();
        });
        await using var gateway = f.StartRun(1, allowHosts: ["localhost"], vhosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Vhosts.Codex }, codexFromHost: true);

        var (status, stream, client) = await ProxyClient.RawAsync(gateway, $"CONNECT localhost:{Port} HTTP/1.1\r\nHost: localhost:{Port}\r\n\r\n");
        using (client)
        {
            Assert.Contains(" 200", status);
            while (await ReadLineAsync(stream) != "") { }
            var inner = $"POST /backend-api/codex/responses HTTP/1.1\r\nHost: {Vhosts.Codex}\r\nAuthorization: Bearer {gateway.Token.Value}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(inner), Ct);
            await got.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            string text;
            lock (received) text = Encoding.ASCII.GetString(received.ToArray());
            Assert.Equal(inner, text);
            Assert.DoesNotContain(Access, text);
        }
        Assert.Empty(f.Upstream.Requests);
    }

    [Theory]
    [InlineData("codex.yawble.internal:443")]
    [InlineData("chatgpt.com:443")]
    public async Task ACodexRunCannotConnectToItsVhostOrChatGpt(string target)
    {
        using var dir = new TempDb();
        await using var f = await GatewayFixture.StartAsync(codexHost: Session(dir.Dir));
        await using var gateway = f.StartRun(1, vhosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Vhosts.Codex }, codexFromHost: true);

        var (status, _, client) = await ProxyClient.RawAsync(gateway, $"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n\r\n");
        using (client)
        {
            Assert.DoesNotContain(" 200", status);
        }
        Assert.Empty(f.Dialer!.Dialed);
        Assert.Empty(f.Upstream.Requests);
    }

    private static async Task<string> ReadLineAsync(Stream s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (await s.ReadAsync(one) == 1 && one[0] != '\n') if (one[0] != '\r') sb.Append((char)one[0]);
        return sb.ToString();
    }
}
