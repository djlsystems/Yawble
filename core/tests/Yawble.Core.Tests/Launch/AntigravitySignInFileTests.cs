using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Agents;
using Yawble.Core.Credentials;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Agents;
using Yawble.Core.Tests.Credentials;
using Yawble.Core.Tests.Guardrail;
using Yawble.Core.Tests.Ops;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The copy of the person's Google sign-in written for an Antigravity run (the member's
/// .gemini\antigravity-cli\antigravity-oauth-token) never outlives the run: it is removed however an Antigravity run
/// ends, and before any other CLI's run of the member starts. Never through a link: a link at the file is removed itself,
/// and nothing is deleted when .gemini or .gemini\antigravity-cli leads elsewhere. The app's own wiring
/// (<see cref="HostSignInModes"/>), a fake credential store, fake CLIs and a scripted sandbox; nothing real is run.
/// </summary>
[Collection(SignInStoreCollection.Name)]
public class AntigravitySignInFileTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Entry = "{\"access_token\":\"ya29.FAKE-agy-file-access\",\"refresh_token\":\"1//FAKE-agy-file-refresh\",\"token_type\":\"Bearer\"}";
    private const string PersonsOwn = "{\"refresh_token\":\"1//FAKE-the-persons-own-agy-token\"}";
    private const string Settings = "{\"FAKE gemini settings\":true}";

    private const string NoLinks = "this computer refuses to make the link (no right to make links here)";

    private static string Home(GuardrailKit kit) => Path.Combine(kit.App, "teams", "payments", "members", "eve", "home");
    private static string Gemini(GuardrailKit kit) => Path.Combine(Home(kit), ".gemini");
    private static string TokenFolder(GuardrailKit kit) => Path.Combine(Gemini(kit), "antigravity-cli");
    private static string TokenFile(GuardrailKit kit) => Path.Combine(TokenFolder(kit), "antigravity-oauth-token");
    private static string SettingsFile(GuardrailKit kit) => Path.Combine(Gemini(kit), "settings.json");

    /// <summary>The person's (fake) Codex sign-in, in the shape Codex writes it.</summary>
    private static string CodexAuth()
    {
        var claims = new JsonObject
        {
            ["email"] = "person@example.com",
            ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_account_id"] = "acct-1", ["chatgpt_plan_type"] = "pro" },
            ["exp"] = DateTimeOffset.UtcNow.AddDays(9).ToUnixTimeSeconds(),
        };
        var jwt = "eyJhbGciOiJSUzI1NiJ9." + Convert.ToBase64String(Encoding.UTF8.GetBytes(claims.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_')
            + ".FAKESIGNATURE";
        return new JsonObject
        {
            ["auth_mode"] = "chatgpt",
            ["OPENAI_API_KEY"] = null,
            ["tokens"] = new JsonObject
            {
                ["id_token"] = jwt,
                ["access_token"] = "FAKE-agy-file-codex-access",
                ["refresh_token"] = "FAKE-agy-file-codex-refresh",
                ["account_id"] = "acct-1",
            },
            ["last_refresh"] = "2026-11-06T23:16:40Z",
        }.ToJsonString();
    }

    /// <summary>A kit with member eve on <paramref name="cli"/>, Antigravity and Codex installed and signed in, and a Gemini settings file in eve's .gemini.</summary>
    private static GuardrailKit Kit(string cli)
    {
        var kit = GuardrailKit.Create();
        kit.Clis.Replace(TestClis.StandIn(kit.Root, kit.Home, "antigravity") with
        {
            SignIn = new CliSignIn(SignInStatus.SignedIn, "", [new CliSignInFile(SignInCatalog.AntigravityTarget, SignInAccess.HostStore, true, "Antigravity")],
                new Dictionary<string, string>()),
        });
        var codexAuth = Path.Combine(kit.Home, ".codex", "auth.json");
        Directory.CreateDirectory(Path.GetDirectoryName(codexAuth)!);
        File.WriteAllText(codexAuth, CodexAuth());
        kit.Clis.Replace(TestClis.StandIn(kit.Root, kit.Home, "codex") with
        {
            ConfigFolders = [Path.GetDirectoryName(codexAuth)!],
            SignIn = new CliSignIn(SignInStatus.SignedIn, "", [new CliSignInFile(codexAuth, SignInAccess.CopyIn, true, "Codex's sign-in (auth.json)")],
                new Dictionary<string, string>()),
        });
        using (var c = new SqliteConnection(kit.ConnectionString))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO members (team_id, name, role, cli, created_at) VALUES (1, 'eve', 'member', $c, '2026-11-06T00:00:00Z');";
            cmd.Parameters.AddWithValue("$c", cli);
            cmd.ExecuteNonQuery();
        }
        foreach (var sub in new[] { "repo", "home", "tmp" })
            Directory.CreateDirectory(Path.Combine(kit.App, "teams", "payments", "members", "eve", sub));
        return kit;
    }

    /// <summary>Runs <paramref name="run"/> with the fake store holding Antigravity's entry.</summary>
    private static async Task WithStore(Func<Task> run)
    {
        var before = SignInCatalog.Store;
        SignInCatalog.Store = new FakeKeychain().Set(SignInCatalog.AntigravityTarget, Entry);
        try { await run(); }
        finally { SignInCatalog.Store = before; }
    }

    private sealed record Ran(LaunchOutcome Outcome, bool Spawned, List<string> Log);

    /// <summary>One run of eve; <paramref name="inside"/> is what the sandbox does before it exits with <paramref name="exitCode"/>.</summary>
    private static async Task<Ran> RunAsync(GuardrailKit kit, RunKind kind = RunKind.Headless, Action? inside = null, int exitCode = 0,
        SandboxStartException? refuse = null)
    {
        var backend = new ScriptedBackend { Refuse = refuse };
        backend.Script = (_, p) =>
        {
            try { inside?.Invoke(); }
            finally { p.Exit(exitCode); }
            return Task.CompletedTask;
        };
        var log = new List<string>();
        var launcher = kit.Launcher(backend, new HostSignInModes(), log: line => { lock (log) log.Add(line); });
        var outcome = await launcher.RunAsync(kind == RunKind.Interactive
            ? new LaunchRequest("payments", "eve", kind, null, null, new PtySize(40, 120))
            : new LaunchRequest("payments", "eve", kind, "hi", null), Ct);
        return new Ran(outcome, backend.Requests.Count > 0, log);
    }

    private static void Leftover(GuardrailKit kit)
    {
        Directory.CreateDirectory(TokenFolder(kit));
        File.WriteAllText(TokenFile(kit), Entry);
    }

    private static void GeminiSettings(GuardrailKit kit)
    {
        Directory.CreateDirectory(Gemini(kit));
        File.WriteAllText(SettingsFile(kit), Settings);
    }

    private static bool Present(string path) => File.Exists(path) || new FileInfo(path).LinkTarget is not null;

    // ---- The end of an Antigravity run ----

    [Theory]
    [InlineData(RunKind.Headless, 0)]
    [InlineData(RunKind.Headless, 1)]
    [InlineData(RunKind.Interactive, 0)]
    [InlineData(RunKind.Interactive, 1)]
    public Task AnAntigravityRun_ThatEnds_LeavesNoSignInInTheMembersHome_AndKeepsGeminisOtherFiles(RunKind kind, int exitCode) => WithStore(async () =>
    {
        await using var kit = Kit("antigravity");
        GeminiSettings(kit);
        bool? during = null;

        var ran = await RunAsync(kit, kind, () => during = File.Exists(TokenFile(kit)), exitCode);

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.True(during, "the run had its sign-in while it ran");
        Assert.False(Present(TokenFile(kit)));
        Assert.Equal(Settings, File.ReadAllText(SettingsFile(kit)));
        Assert.Empty(ran.Log);
    });

    [Fact]
    public Task AnAntigravityRun_WhoseSandboxDoesNotStart_LeavesNoSignInInTheMembersHome() => WithStore(async () =>
    {
        await using var kit = Kit("antigravity");

        var ran = await RunAsync(kit, refuse: new SandboxStartException(1, "FAKE: the sandbox did not start"));

        Assert.Equal(RunEnd.StartFailed, ran.Outcome.End);
        Assert.False(Present(TokenFile(kit)));
    });

    [Fact]
    public Task AnAntigravityRun_ThatIsCancelled_LeavesNoSignInInTheMembersHome() => WithStore(async () =>
    {
        await using var kit = Kit("antigravity");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var backend = new ScriptedBackend();
        bool? during = null;
        backend.Script = (_, _) =>
        {
            during = File.Exists(TokenFile(kit));
            cts.Cancel(); // the sandbox keeps running until it is killed
            return Task.CompletedTask;
        };
        var launcher = kit.Launcher(backend, new HostSignInModes());

        try { await launcher.RunAsync(new LaunchRequest("payments", "eve", RunKind.Headless, "hi", null), cts.Token); }
        catch (OperationCanceledException) { }

        Assert.True(during);
        Assert.False(Present(TokenFile(kit)));
    });

    [Fact]
    public Task AnAntigravityRun_WhoseCopyIsReadOnlyAtTheEnd_StillRemovesIt() => WithStore(async () =>
    {
        await using var kit = Kit("antigravity");

        var ran = await RunAsync(kit, inside: () => File.SetAttributes(TokenFile(kit), FileAttributes.ReadOnly));

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.False(Present(TokenFile(kit)));
        Assert.Empty(ran.Log);
    });

    [Fact]
    public Task AnAntigravityRun_WhoseCopyCannotBeRemoved_SaysSoInTheLog() => WithStore(async () =>
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("an open file blocks its delete only on Windows");
        await using var kit = Kit("antigravity");
        FileStream? held = null;
        try
        {
            var ran = await RunAsync(kit, inside: () => held = new FileStream(TokenFile(kit), FileMode.Open, FileAccess.Read, FileShare.None));

            Assert.True(ran.Spawned, ran.Outcome.Reason);
            Assert.Contains(ran.Log, l => l.Contains("could not be removed", StringComparison.Ordinal) && l.Contains(TokenFile(kit), StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(ran.Log, l => l.Contains("FAKE-agy-file", StringComparison.Ordinal));
        }
        finally
        {
            held?.Dispose();
        }

        // Still there, so eve's next run on another CLI removes it first.
        Assert.True(File.Exists(TokenFile(kit)));
        SetCli(kit, "codex");
        bool? seen = null;
        var next = await RunAsync(kit, inside: () => seen = Present(TokenFile(kit)));
        Assert.True(next.Spawned, next.Outcome.Reason);
        Assert.False(seen);
    });

    [Fact]
    public Task AnAntigravityRun_WithGeminiLinkedToThePersonsOwn_TouchesNothingThere() => WithStore(async () =>
    {
        await using var kit = Kit("antigravity");
        var persons = Path.Combine(kit.Home, ".gemini");
        Directory.CreateDirectory(Path.Combine(persons, "antigravity-cli"));
        var personsToken = Path.Combine(persons, "antigravity-cli", "antigravity-oauth-token");
        File.WriteAllText(personsToken, PersonsOwn);
        if (!TestLinks.TryFolderLink(Gemini(kit), persons)) Assert.Skip(NoLinks);

        var ran = await RunAsync(kit);

        Assert.Equal(RunEnd.StartFailed, ran.Outcome.End);
        Assert.False(ran.Spawned);
        Assert.Equal(PersonsOwn, File.ReadAllText(personsToken));
    });

    // ---- Before any other CLI's run ----

    private static void SetCli(GuardrailKit kit, string cli)
    {
        using var c = new SqliteConnection(kit.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE members SET cli = $c WHERE name = 'eve';";
        cmd.Parameters.AddWithValue("$c", cli);
        cmd.ExecuteNonQuery();
    }

    [Theory]
    [InlineData(RunKind.Headless)]
    [InlineData(RunKind.Interactive)]
    public Task AnotherClisRun_RemovesALeftoverCopyBeforeItStarts_AndKeepsGeminisOtherFiles(RunKind kind) => WithStore(async () =>
    {
        await using var kit = Kit("codex");
        GeminiSettings(kit);
        Leftover(kit);
        bool? seen = null;

        var ran = await RunAsync(kit, kind, () => seen = Present(TokenFile(kit)));

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.False(seen);
        Assert.Equal(Settings, File.ReadAllText(SettingsFile(kit)));
    });

    [Fact]
    public Task AnotherClisRun_WithNoCopyThere_Starts() => WithStore(async () =>
    {
        await using var kit = Kit("codex");

        var ran = await RunAsync(kit);

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.False(Directory.Exists(Gemini(kit)), "nothing is made for a copy that is not there");
    });

    [Fact]
    public Task AnotherClisRun_WithAReadOnlyLeftover_RemovesItAndStarts() => WithStore(async () =>
    {
        await using var kit = Kit("codex");
        Leftover(kit);
        File.SetAttributes(TokenFile(kit), FileAttributes.ReadOnly);

        var ran = await RunAsync(kit);

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.False(Present(TokenFile(kit)));
    });

    [Fact]
    public Task AnotherClisRun_WithAFolderAtTheCopysName_Starts_AndLeavesTheFolder() => WithStore(async () =>
    {
        await using var kit = Kit("codex");
        Directory.CreateDirectory(TokenFile(kit));

        var ran = await RunAsync(kit);

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.True(Directory.Exists(TokenFile(kit)));
    });

    [Fact]
    public Task AnotherClisRun_WithALeftoverItCannotRemove_IsNotStarted_AndSaysWhy() => WithStore(async () =>
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("an open file blocks its delete only on Windows");
        await using var kit = Kit("codex");
        Leftover(kit);
        using (new FileStream(TokenFile(kit), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var ran = await RunAsync(kit);

            Assert.Equal(RunEnd.StartFailed, ran.Outcome.End);
            Assert.False(ran.Spawned);
            Assert.Contains("Google sign-in", ran.Outcome.Reason);
            Assert.Contains("not started", ran.Outcome.Reason);
            Assert.DoesNotContain("FAKE-agy-file", ran.Outcome.Reason);
        }
    });

    [Fact]
    public Task AnotherClisRun_WithTheCopyALinkToAFileOutsideTheHome_RemovesTheLinkOnly() => WithStore(async () =>
    {
        await using var kit = Kit("codex");
        var outside = Path.Combine(kit.Home, "persons-agy-token");
        File.WriteAllText(outside, PersonsOwn);
        Directory.CreateDirectory(TokenFolder(kit));
        if (!TestLinks.TryFileLink(TokenFile(kit), outside)) Assert.Skip(NoLinks);
        bool? seen = null;

        var ran = await RunAsync(kit, inside: () => seen = Present(TokenFile(kit)));

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.False(seen);
        Assert.Equal(PersonsOwn, File.ReadAllText(outside));
    });

    [Fact]
    public Task AnotherClisRun_WithTheCopyAFolderLinkOutsideTheHome_RemovesTheLinkOnly() => WithStore(async () =>
    {
        await using var kit = Kit("codex");
        var outside = Path.Combine(kit.Home, "persons-folder");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep"), PersonsOwn);
        Directory.CreateDirectory(TokenFolder(kit));
        if (!TestLinks.TryFolderLink(TokenFile(kit), outside)) Assert.Skip(NoLinks);

        var ran = await RunAsync(kit);

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.False(Present(TokenFile(kit)) || Directory.Exists(TokenFile(kit)));
        Assert.Equal(PersonsOwn, File.ReadAllText(Path.Combine(outside, "keep")));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AnotherClisRun_WithGeminiOrItsAntigravityFolderLinkedToThePersonsOwn_DeletesNothingThroughIt_AndIsNotStarted(bool inner) => WithStore(async () =>
    {
        await using var kit = Kit("codex");
        var persons = Path.Combine(kit.Home, ".gemini");
        Directory.CreateDirectory(Path.Combine(persons, "antigravity-cli"));
        var personsToken = Path.Combine(persons, "antigravity-cli", "antigravity-oauth-token");
        File.WriteAllText(personsToken, PersonsOwn);
        File.WriteAllText(Path.Combine(persons, "settings.json"), Settings);
        bool linked;
        if (inner)
        {
            Directory.CreateDirectory(Gemini(kit));
            linked = TestLinks.TryFolderLink(TokenFolder(kit), Path.Combine(persons, "antigravity-cli"));
        }
        else linked = TestLinks.TryFolderLink(Gemini(kit), persons);
        if (!linked) Assert.Skip(NoLinks);

        var ran = await RunAsync(kit);

        Assert.Equal(PersonsOwn, File.ReadAllText(personsToken));
        Assert.Equal(Settings, File.ReadAllText(Path.Combine(persons, "settings.json")));
        Assert.Equal(RunEnd.StartFailed, ran.Outcome.End);
        Assert.False(ran.Spawned);
        Assert.Contains("is a link", ran.Outcome.Reason);
        Assert.Contains("not started", ran.Outcome.Reason);
    });

    [Fact]
    public Task AMemberMovedFromAntigravityToCodex_FindsNoSignInInItsHome_InItsFirstRun() => WithStore(async () =>
    {
        await using var kit = Kit("antigravity");
        var first = await RunAsync(kit);
        Assert.True(first.Spawned, first.Outcome.Reason);
        SetCli(kit, "codex");
        bool? seen = null;

        var ran = await RunAsync(kit, inside: () => seen = Present(TokenFile(kit)));

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.False(seen);
    });
}
