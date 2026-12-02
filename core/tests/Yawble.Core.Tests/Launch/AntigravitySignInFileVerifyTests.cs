using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Agents;
using Yawble.Core.Credentials;
using Yawble.Core.Launch;
using Yawble.Core.Ops;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Agents;
using Yawble.Core.Tests.Credentials;
using Yawble.Core.Tests.Guardrail;
using Yawble.Core.Tests.Ops;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Bypass inputs against the removal of the Antigravity Google sign-in copy
/// (<see cref="AntigravitySignInFile"/>) that the developer's <see cref="AntigravitySignInFileTests"/> do not cover:
/// a hard link at the token's name (both ways), a symbolic link there when an Antigravity run writes, case variants of the
/// path, a cancel after the write, a run on another CLI started while an Antigravity run of the same member is live,
/// another member's home, and the other files of .gemini\antigravity-cli. The app's own wiring, a fake store, fake CLIs,
/// a scripted sandbox; nothing real is run.
/// </summary>
[Collection(SignInStoreCollection.Name)]
public class AntigravitySignInFileVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Entry = "{\"access_token\":\"ya29.FAKE-agy-verify-access\",\"refresh_token\":\"1//FAKE-agy-verify-refresh\",\"token_type\":\"Bearer\"}";
    private const string PersonsOwn = "{\"refresh_token\":\"1//FAKE-the-persons-own-agy-token-verify\"}";
    private const string Kept = "FAKE kept file";
    private const string NoLinks = "this computer refuses to make the link (no right to make links here)";

    private static string MemberHome(GuardrailKit kit, string name) => Path.Combine(kit.App, "teams", "payments", "members", name, "home");
    private static string Home(GuardrailKit kit) => MemberHome(kit, "eve");
    private static string Gemini(GuardrailKit kit) => Path.Combine(Home(kit), ".gemini");
    private static string TokenFolder(GuardrailKit kit) => Path.Combine(Gemini(kit), "antigravity-cli");
    private static string TokenFile(GuardrailKit kit) => Path.Combine(TokenFolder(kit), "antigravity-oauth-token");

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("libc", SetLastError = true)]
    private static extern int link(string oldpath, string newpath);

    /// <summary>Null when the hard link is made; otherwise why the file system refused it (for the skip).</summary>
    private static string? TryHardLink(string linkPath, string existing)
    {
        try
        {
            var made = OperatingSystem.IsWindows() ? CreateHardLinkW(linkPath, existing, IntPtr.Zero) : link(existing, linkPath) == 0;
            return made ? null : $"this file system refuses to make the hard link (error {Marshal.GetLastPInvokeError()})";
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return "no hard-link call here: " + e.Message; }
    }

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
                ["access_token"] = "FAKE-agy-verify-codex-access",
                ["refresh_token"] = "FAKE-agy-verify-codex-refresh",
                ["account_id"] = "acct-1",
            },
            ["last_refresh"] = "2026-11-06T23:16:40Z",
        }.ToJsonString();
    }

    /// <summary>Members eve (on <paramref name="cli"/>) and frank (on Antigravity), Antigravity and Codex installed and signed in.</summary>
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
            cmd.CommandText = "INSERT INTO members (team_id, name, role, cli, created_at) VALUES (1, 'eve', 'member', $c, '2026-11-06T00:00:00Z'), " +
                "(1, 'frank', 'member', 'antigravity', '2026-11-06T00:00:00Z');";
            cmd.Parameters.AddWithValue("$c", cli);
            cmd.ExecuteNonQuery();
        }
        foreach (var name in new[] { "eve", "frank" })
            foreach (var sub in new[] { "repo", "home", "tmp" })
                Directory.CreateDirectory(Path.Combine(kit.App, "teams", "payments", "members", name, sub));
        return kit;
    }

    private static void SetCli(GuardrailKit kit, string cli)
    {
        using var c = new SqliteConnection(kit.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE members SET cli = $c WHERE name = 'eve';";
        cmd.Parameters.AddWithValue("$c", cli);
        cmd.ExecuteNonQuery();
    }

    private static async Task WithStore(Func<Task> run)
    {
        var before = SignInCatalog.Store;
        SignInCatalog.Store = new FakeKeychain().Set(SignInCatalog.AntigravityTarget, Entry);
        try { await run(); }
        finally { SignInCatalog.Store = before; }
    }

    private sealed record Ran(LaunchOutcome Outcome, bool Spawned, List<string> Log);

    private static async Task<Ran> RunAsync(GuardrailKit kit, Action? inside = null, string member = "eve")
    {
        var backend = new ScriptedBackend();
        backend.Script = (_, p) =>
        {
            try { inside?.Invoke(); }
            finally { p.Exit(0); }
            return Task.CompletedTask;
        };
        var log = new List<string>();
        var launcher = kit.Launcher(backend, new HostSignInModes(), log: line => { lock (log) log.Add(line); });
        var outcome = await launcher.RunAsync(new LaunchRequest("payments", member, RunKind.Headless, "hi", null), Ct);
        return new Ran(outcome, backend.Requests.Count > 0, log);
    }

    private static bool Present(string path) => File.Exists(path) || new FileInfo(path).LinkTarget is not null;

    // ---- Hard links ----

    /// <summary>
    /// A hard link at the token's name to a file outside the home (an agent can make one only to a file it can write,
    /// but the core runs as the person): the other CLI's run removes the name, and the file it shares keeps its bytes.
    /// </summary>
    [Fact]
    public Task AnotherClisRun_WithTheCopyAHardLinkToAFileOutsideTheHome_RemovesTheNameOnly_AndTheFileKeepsItsBytes() => WithStore(async () =>
    {
        await using var kit = Kit("codex");
        var outside = Path.Combine(kit.Home, "persons-agy-token-hard");
        File.WriteAllText(outside, PersonsOwn);
        Directory.CreateDirectory(TokenFolder(kit));
        if (TryHardLink(TokenFile(kit), outside) is { } refused) Assert.Skip(refused);
        bool? seen = null;

        var ran = await RunAsync(kit, inside: () => seen = Present(TokenFile(kit)));

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.False(seen);
        Assert.Equal(PersonsOwn, File.ReadAllText(outside));
    });

    /// <summary>
    /// A hard link at the token's name before an Antigravity run writes its copy: the write replaces the name (temp file
    /// and rename), so the person's file is not written through; and the run's end removes the name.
    /// </summary>
    [Fact]
    public Task AnAntigravityRun_WithTheTokenNameAHardLinkToAFileOutsideTheHome_NeverWritesTheSignInIntoThatFile() => WithStore(async () =>
    {
        await using var kit = Kit("antigravity");
        var outside = Path.Combine(kit.Home, "persons-agy-token-hard");
        File.WriteAllText(outside, PersonsOwn);
        Directory.CreateDirectory(TokenFolder(kit));
        if (TryHardLink(TokenFile(kit), outside) is { } refused) Assert.Skip(refused);
        string? during = null;

        var ran = await RunAsync(kit, inside: () => during = File.ReadAllText(TokenFile(kit)));

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.Equal(Entry, during);
        Assert.Equal(PersonsOwn, File.ReadAllText(outside));
        Assert.False(Present(TokenFile(kit)));
    });

    /// <summary>A symbolic link at the token's name before an Antigravity run: the write replaces the link, the person's file keeps its bytes.</summary>
    [Fact]
    public Task AnAntigravityRun_WithTheTokenNameASymbolicLinkToAFileOutsideTheHome_NeverWritesThroughIt() => WithStore(async () =>
    {
        await using var kit = Kit("antigravity");
        var outside = Path.Combine(kit.Home, "persons-agy-token-sym");
        File.WriteAllText(outside, PersonsOwn);
        Directory.CreateDirectory(TokenFolder(kit));
        if (!TestLinks.TryFileLink(TokenFile(kit), outside)) Assert.Skip(NoLinks);

        var ran = await RunAsync(kit);

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.Equal(PersonsOwn, File.ReadAllText(outside));
        Assert.False(Present(TokenFile(kit)));
    });

    // ---- Case variants (Windows) ----

    [Theory]
    [InlineData(".GEMINI", "ANTIGRAVITY-CLI", "ANTIGRAVITY-OAUTH-TOKEN")]
    [InlineData(".Gemini", "Antigravity-Cli", "antigravity-oauth-token")]
    public Task AnotherClisRun_WithALeftoverWrittenUnderAnotherCase_RemovesIt(string gemini, string folder, string file) => WithStore(async () =>
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("case variants of a path name the same file only on Windows (and default macOS)");
        await using var kit = Kit("codex");
        var variant = Path.Combine(Home(kit), gemini, folder, file);
        Directory.CreateDirectory(Path.GetDirectoryName(variant)!);
        File.WriteAllText(variant, Entry);
        bool? seen = null;

        var ran = await RunAsync(kit, inside: () => seen = Present(TokenFile(kit)) || Present(variant));

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.False(seen);
    });

    // ---- A cancel after the write ----

    /// <summary>The run is cancelled just as the copy lands (between its temp file and the rename): the copy still goes.</summary>
    [Fact]
    public Task AnAntigravityRun_CancelledAsTheCopyIsWritten_LeavesNoSignInInTheMembersHome() => WithStore(async () =>
    {
        await using var kit = Kit("antigravity");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var token = TokenFile(kit);
        var hooked = false;
        HostWrites.BeforeRename.Value = target =>
        {
            if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(token), StringComparison.OrdinalIgnoreCase)) return;
            hooked = true;
            cts.Cancel();
        };
        var backend = new ScriptedBackend();
        backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        var launcher = kit.Launcher(backend, new HostSignInModes());
        try
        {
            try { await launcher.RunAsync(new LaunchRequest("payments", "eve", RunKind.Headless, "hi", null), cts.Token); }
            catch (OperationCanceledException) { }
        }
        finally
        {
            HostWrites.BeforeRename.Value = null;
        }

        Assert.True(hooked, "the copy was written");
        Assert.False(Present(token));
    });

    // ---- Another CLI's run while an Antigravity run of the same member is live ----

    /// <summary>
    /// The bus never starts a second run of a member while one runs (BusEngine: one active run or session per member),
    /// but the launcher alone does not refuse it: a run on another CLI started beside a live Antigravity run of the same
    /// member removes the live copy first, so it never finds the Google sign-in; the Antigravity run ends cleanly.
    /// </summary>
    [Fact]
    public Task AnotherClisRun_StartedWhileAnAntigravityRunOfTheSameMemberIsLive_NeverFindsTheSignIn() => WithStore(async () =>
    {
        await using var kit = Kit("antigravity");
        var live = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agBackend = new ScriptedBackend();
        agBackend.Script = async (_, p) =>
        {
            live.TrySetResult();
            await release.Task;
            p.Exit(0);
        };
        var agLog = new List<string>();
        var agLauncher = kit.Launcher(agBackend, new HostSignInModes(), log: line => { lock (agLog) agLog.Add(line); });
        var agRun = agLauncher.RunAsync(new LaunchRequest("payments", "eve", RunKind.Headless, "hi", null), Ct);
        try
        {
            await live.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            Assert.True(File.Exists(TokenFile(kit)), "the Antigravity run has its copy while it runs");

            SetCli(kit, "codex");
            bool? seen = null;
            var codex = await RunAsync(kit, inside: () => seen = Present(TokenFile(kit)));

            Assert.True(codex.Spawned, codex.Outcome.Reason);
            Assert.False(seen);
        }
        finally
        {
            release.TrySetResult();
        }
        var ag = await agRun.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.True(agBackend.Requests.Count > 0, ag.Reason);
        Assert.False(Present(TokenFile(kit)));
        lock (agLog) Assert.DoesNotContain(agLog, l => l.Contains("FAKE-agy-verify", StringComparison.Ordinal));
    });

    // ---- What is never touched ----

    /// <summary>Another member's copy (frank, also on Antigravity) is never removed by eve's runs, on either CLI.</summary>
    [Theory]
    [InlineData("codex")]
    [InlineData("antigravity")]
    public Task EvesRun_NeverTouchesAnotherMembersHome(string cli) => WithStore(async () =>
    {
        await using var kit = Kit(cli);
        var franks = Path.Combine(MemberHome(kit, "frank"), ".gemini", "antigravity-cli", "antigravity-oauth-token");
        Directory.CreateDirectory(Path.GetDirectoryName(franks)!);
        File.WriteAllText(franks, PersonsOwn);

        var ran = await RunAsync(kit);

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.Equal(PersonsOwn, File.ReadAllText(franks));
    });

    /// <summary>The other files of .gemini and of .gemini\antigravity-cli, and the folder itself, stay (both removal points).</summary>
    [Theory]
    [InlineData("codex")]
    [InlineData("antigravity")]
    public Task TheRemoval_KeepsTheOtherFilesOfGeminiAndOfItsAntigravityFolder(string cli) => WithStore(async () =>
    {
        await using var kit = Kit(cli);
        Directory.CreateDirectory(TokenFolder(kit));
        var others = new[]
        {
            Path.Combine(Gemini(kit), "oauth_creds.json"),
            Path.Combine(Gemini(kit), "GEMINI.md"),
            Path.Combine(TokenFolder(kit), "installation_id"),
            Path.Combine(TokenFolder(kit), "antigravity-oauth-token.bak"),
            Path.Combine(TokenFolder(kit), "antigravity-oauth-token2"),
        };
        foreach (var f in others) File.WriteAllText(f, Kept);
        if (cli == "codex") File.WriteAllText(TokenFile(kit), Entry);

        var ran = await RunAsync(kit);

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.False(Present(TokenFile(kit)));
        Assert.True(Directory.Exists(TokenFolder(kit)));
        foreach (var f in others) Assert.Equal(Kept, File.ReadAllText(f));
    });
}
