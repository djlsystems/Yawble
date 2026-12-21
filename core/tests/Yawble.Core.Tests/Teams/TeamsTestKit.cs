using System.Diagnostics;
using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>Git as an AGENT runs it inside its sandbox: cwd = its clone, HOME = its workspace, nothing else inherited.</summary>
internal static class AgentGit
{
    public static GitResult Run(MemberCheckout checkout, params string[] args) => Run(checkout.ClonePath, checkout.Workspace, args);

    /// <summary>An empty git config file every test git reads as its global config (made once, in the test temp root).</summary>
    public static string EmptyConfig { get; } = MakeEmptyConfig();

    private static string MakeEmptyConfig()
    {
        var dir = Path.Combine(TestTemp.Root, "yawble-test-gitconfig-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "empty.gitconfig");
        File.WriteAllText(file, "");
        return file;
    }

    /// <summary>How many times a git that reaches another repository by path is tried when its transport fails to start.</summary>
    public const int TransportAttempts = 4;

    /// <summary>
    /// One git, tried again (up to <see cref="TransportAttempts"/>, a growing pause between) when git's own words say
    /// the local transport never came up: on a busy computer the shell git starts for a path remote now and then fails
    /// to start, and git says only "Could not read from remote repository". Any other failure is answered at once.
    /// </summary>
    public static GitResult Run(string cwd, string home, params string[] args)
    {
        for (var attempt = 1; ; attempt++)
        {
            var r = RunOnce(cwd, home, args);
            if (r.ExitCode == 0 || attempt >= TransportAttempts || !HostGit.IsTransportFailure(r.Stderr)) return r;
            Thread.Sleep(TimeSpan.FromSeconds(attempt));
        }
    }

    private static GitResult RunOnce(string cwd, string home, string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        psi.Environment.Clear();
        psi.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH");
        psi.Environment["HOME"] = home;
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        // Neither the computer's nor the person's git config applies (no hook, signing, credential helper, safe.directory):
        // the only global config is the one in the given home, when a test put one there, else an empty file.
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        var homeConfig = Path.Combine(home, ".gitconfig");
        psi.Environment["GIT_CONFIG_GLOBAL"] = File.Exists(homeConfig) ? homeConfig : EmptyConfig;
        psi.Environment["GCM_INTERACTIVE"] = "never";
        if (OperatingSystem.IsWindows())
        {
            // As the compiler gives a Windows sandbox (SYSTEMROOT, WINDIR): Git for Windows' own runtime needs them.
            foreach (var name in new[] { "SystemRoot", "windir" })
                if (Environment.GetEnvironmentVariable(name) is { } value) psi.Environment[name] = value;
        }
        // Long paths on: a test repository below a deep temp root (TestTemp) must not fail as "Filename too long".
        foreach (var o in TestTemp.GitOptions) psi.ArgumentList.Add(o);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        // Compared as LF text on every OS (Git for Windows could print CRLF through a wrapper).
        return new GitResult(p.ExitCode, stdout.ReplaceLineEndings("\n").TrimEnd(), stderr.ReplaceLineEndings("\n").TrimEnd());
    }

    public static string Ok(MemberCheckout checkout, params string[] args)
    {
        var r = Run(checkout, args);
        if (r.ExitCode != 0) SandboxGit.SkipIfShCouldNotStart(r.Stderr);
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)} failed ({r.ExitCode}): {r.Stderr}");
        return r.Stdout;
    }

    /// <summary>Host git with extra environment (a temporary GIT_INDEX_FILE, say), for building test branches.</summary>
    public static string HostWithEnv(string cwd, IReadOnlyDictionary<string, string> env, params string[] args)
    {
        for (var attempt = 1; ; attempt++)
        {
            var r = HostWithEnvOnce(cwd, env, args);
            if (r.ExitCode == 0 || attempt >= TransportAttempts || !HostGit.IsTransportFailure(r.Stderr))
            {
                if (r.ExitCode != 0) SandboxGit.SkipIfShCouldNotStart(r.Stderr);
                Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)} failed ({r.ExitCode}): {r.Stderr}");
                return r.Stdout;
            }
            Thread.Sleep(TimeSpan.FromSeconds(attempt));
        }
    }

    private static GitResult HostWithEnvOnce(string cwd, IReadOnlyDictionary<string, string> env, string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        psi.Environment.Clear();
        psi.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH");
        psi.Environment["HOME"] = Path.GetTempPath();
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        psi.Environment["GIT_CONFIG_GLOBAL"] = EmptyConfig;
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (OperatingSystem.IsWindows())
            foreach (var name in new[] { "SystemRoot", "windir" })
                if (Environment.GetEnvironmentVariable(name) is { } value) psi.Environment[name] = value;
        foreach (var (k, v) in env) psi.Environment[k] = v;
        foreach (var o in TestTemp.GitOptions) psi.ArgumentList.Add(o);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return new GitResult(p.ExitCode, stdout.ReplaceLineEndings("\n").TrimEnd(), stderr.ReplaceLineEndings("\n").TrimEnd());
    }

    /// <summary>The host's view, for assertions: plain git with no config from anywhere.</summary>
    public static string Host(string cwd, params string[] args)
    {
        var r = Run(cwd, Path.GetTempPath(), ["-c", "protocol.allow=never", "-c", "protocol.file.allow=always", .. args]);
        if (r.ExitCode != 0) SandboxGit.SkipIfShCouldNotStart(r.Stderr);
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)} failed ({r.ExitCode}): {r.Stderr}");
        return r.Stdout;
    }
}

/// <summary>A temp app data root with its database, for TeamRepos tests.</summary>
internal sealed class TeamsFixture : IDisposable
{
    public Bus.TempDb Db { get; } = new();
    public string AppRoot { get; }
    public TeamRepos Repos { get; }
    public List<string> Log { get; } = [];

    public TeamsFixture(TimeProvider? clock = null)
    {
        AppRoot = Path.Combine(Db.Dir, "app");
        Directory.CreateDirectory(AppRoot);
        // The person's own git config never applies to a test's temp repositories (no hooks, no credential helper).
        var emptyGlobal = Path.Combine(Db.Dir, "empty.gitconfig");
        File.WriteAllText(emptyGlobal, "");
        Repos = new TeamRepos(AppRoot, Db.ConnectionString, clock, log: line => { lock (Log) Log.Add(line); })
        {
            Pusher = new PersonGitPush(globalConfig: emptyGlobal),
        };
    }

    public (MemberRef Manager, MemberRef Ada, MemberRef Ben) Team(string team = "Alpha")
    {
        using var store = Db.OpenStore();
        var id = store.CreateTeam(team);
        MemberRef Add(string name, MemberRole role, string cli)
        {
            // As BusEngine.AddMember does: the member's instruction type, the Manager's watches, a cursor.
            var m = store.AddMember(id, name, role, cli);
            store.Subscribe(m.Qualified, MessageTypes.Instruction(m));
            if (role == MemberRole.Manager) foreach (var type in MessageTypes.ManagerWatches) store.Subscribe(m.Qualified, type);
            store.InitCursor(m.Qualified);
            return m;
        }
        return (Add("Manager", MemberRole.Manager, "claude"), Add("Ada", MemberRole.Member, "claude"), Add("Ben", MemberRole.Member, "grok"));
    }

    /// <summary>
    /// <see cref="TeamRepos.PrepareAsync"/>, tried again when git's local transport failed to start (see
    /// <see cref="AgentGit.Run(string, string, string[])"/>): the clone is made from a path, as the other fixture gits are.
    /// </summary>
    public async Task<MemberCheckout> PrepareAsync(MemberRef member, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await Repos.PrepareAsync(member, ct); }
            catch (GitException e) when (attempt < AgentGit.TransportAttempts && HostGit.IsTransportFailure(e.Message))
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
            }
        }
    }

    /// <summary>A fetch back that must fetch: a refusal fails with its error text, never a bare "Expected True".</summary>
    public async Task FetchedAsync(MemberRef member, CancellationToken ct)
    {
        FetchResult result;
        for (var attempt = 1; ; attempt++)
        {
            result = await Repos.FetchBackAsync(member, ct);
            if (result.Fetched || attempt >= AgentGit.TransportAttempts || result.Error is not { } error || !HostGit.IsTransportFailure(error)) break;
            await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
        }
        Assert.True(result.Fetched, $"fetch back for {member.Name} fetched nothing (error: {result.Error ?? "none"}); core log: {string.Join(" | ", Log.TakeLast(5))}");
    }

    /// <summary>A publish, tried again when its push failed only because git's local transport did not start.</summary>
    public async Task<TeamPublishReport> PublishAsync(MemberRef member, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var report = await Repos.PublishAsync(member, ct);
            if (report.Result != TeamPublishResult.PushFailed || attempt >= AgentGit.TransportAttempts
                || report.Reason is not { } reason || !HostGit.IsTransportFailure(reason)) return report;
            await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
        }
    }

    /// <summary>The expected publish result, or a failure that carries git's own reason and the branches involved.</summary>
    public static void AssertPublished(TeamPublishResult expected, TeamPublishReport report) =>
        Assert.True(report.Result == expected, $"publish: expected {expected}, got {report.Result}; branches [{string.Join(", ", report.Branches)}]; git said: {report.Reason ?? "nothing"}");

    public void Dispose() => Db.Dispose();
}
