using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Credentials;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Agents;
using Yawble.Core.Tests.Credentials;
using Yawble.Core.Tests.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Policy;

/// <summary>
/// The sandbox of a GitHub Copilot run on macOS (Seatbelt) and Linux (bubblewrap), for each kind of install, from the
/// detector's answer to the compiled request: what it may read and start, what stays blocked, its network and its
/// environment. Fake hosts: nothing is started.
/// <para>
/// The sandbox library writes the last form of a grant. Release 1.1.0 gives every readonlyPaths entry the same one, a file
/// or a folder: Seatbelt (allow file-read* (subpath "P")), which covers P and what is below P, so a file alone and never
/// one beside it (profile_builder.rs, write_path_rule); bubblewrap --ro-bind P P, which for a file binds that file
/// (bwrap_command.rs, build_args_classified_with_mode). <see cref="Profile.Reads"/> follows these rules.
/// </para>
/// </summary>
public class CopilotProfileTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Detection also looks for the sign-in: never in this computer's own store.
    public CopilotProfileTests() => SignInCatalog.CopilotReader = new NoCopilotSignInReader();

    private const string CopilotHome = "/data/copilot-home";
    private const string UserBus = "/run/user/1000/bus";

    private static string HomeOf(TargetOs os) => PolicyFixtures.Machine(os).Home;

    private static byte[] Native(TargetOs os) => os == TargetOs.MacOS ? FakeHost.MachO : FakeHost.Elf;

    /// <summary>One kind of install: the command a run starts, and all it is granted for it.</summary>
    private sealed record Kind(string[] Command, string[] Grants);

    private static Kind Install(TargetOs os, string kind, FakeHost f)
    {
        var home = HomeOf(os);
        var brew = os == TargetOs.MacOS ? "/opt/homebrew" : "/home/linuxbrew/.linuxbrew";
        Kind OneFile(string exe)
        {
            f.File(exe, Native(os));
            return new Kind([exe], [exe]);
        }
        switch (kind)
        {
            case "npm":
                const string package = "/usr/local/lib/node_modules/@github/copilot";
                f.OnPath("/usr/local/bin").File(package + "/npm-loader.js", "#!/usr/bin/env node\n").File("/usr/local/bin/node", Native(os))
                    .Link("/usr/local/bin/copilot", "../lib/node_modules/@github/copilot/npm-loader.js");
                return new Kind(["/usr/local/bin/node", package + "/npm-loader.js"], [package, "/usr/local/bin/node"]);
            case "homebrew":
                var cask = brew + "/Caskroom/copilot-cli/1.0.73";
                f.File(cask + "/copilot", Native(os)).Link(brew + "/bin/copilot", cask + "/copilot");
                return new Kind([cask + "/copilot"], [cask]);
            case "~/.local/bin":
                return OneFile(home + "/.local/bin/copilot");
            case "/usr/local/bin":
                return OneFile("/usr/local/bin/copilot");
            case "gh":
                var folder = home + "/.local/share/gh/copilot";
                f.File(folder + "/copilot", Native(os)).File("/usr/bin/gh", Native(os));
                return new Kind([folder + "/copilot"], [folder]);
            default:
                throw new ArgumentException(kind);
        }
    }

    public static TheoryData<TargetOs, string> Cases()
    {
        var data = new TheoryData<TargetOs, string>();
        foreach (var os in new[] { TargetOs.MacOS, TargetOs.Linux })
            foreach (var kind in new[] { "npm", "homebrew", "~/.local/bin", "/usr/local/bin", "gh" }) data.Add(os, kind);
        return data;
    }

    /// <summary>A compiled run, read as the sandbox library applies it.</summary>
    private sealed record Profile(TargetOs Os, CompiledRun Run, RunSpec Spec, Kind Kind)
    {
        // What every sandbox of release 1.1.0 reads without a grant (SYSTEM_READ_ALLOW, BASELINE_RO_BIND_PATHS).
        private static readonly string[] s_mac = ["/bin", "/sbin", "/usr/bin", "/usr/sbin", "/usr/lib", "/usr/libexec", "/usr/share", "/System", "/Library", "/private/etc"];
        private static readonly string[] s_linux = ["/bin", "/sbin", "/lib", "/lib64", "/usr/bin", "/usr/sbin", "/usr/lib", "/usr/lib64", "/usr/libexec", "/usr/share", "/etc"];

        public List<string> List(string key) => [.. Run.Request["filesystem"]![key]!.AsArray().Select(n => n!.GetValue<string>())];

        /// <summary>P itself and everything below it, by whole names: "/a/copilot" does not cover "/a/copilot-other".</summary>
        private static bool Covers(string p, string path) => path == p || path.StartsWith(p + "/", StringComparison.Ordinal);

        public bool Denied(string path) => List("deniedPaths").Any(d => Covers(d, path));

        /// <summary>Whether the run can read a file's content or list a folder.</summary>
        public bool Reads(string path) => !Denied(path)
            && (Os == TargetOs.MacOS ? s_mac : s_linux).Concat(List("readonlyPaths")).Concat(List("readwritePaths")).Any(g => Covers(g, path));

        public bool Writes(string path) => !Denied(path) && !List("readonlyPaths").Any(g => Covers(g, path)) && List("readwritePaths").Any(g => Covers(g, path));

        public Dictionary<string, string> Env => Run.Request["process"]!["env"]!.AsArray().Select(n => n!.GetValue<string>().Split('=', 2)).ToDictionary(e => e[0], e => e[1]);
    }

    private static async Task<Profile> CompileAsync(TargetOs os, string kind, IReadOnlyDictionary<string, string>? teamEnv = null)
    {
        var home = HomeOf(os);
        var f = new FakeHost(os, home) { VersionOutput = "GitHub Copilot CLI 1.0.73" }.OnPath("/usr/bin", "/bin");
        // The person's own environment: none of it may reach the run.
        f.Vars["COPILOT_HOME"] = CopilotHome;
        foreach (var name in new[] { "GH_TOKEN", "GITHUB_TOKEN", "COPILOT_GITHUB_TOKEN" }) f.Vars[name] = FakeSecrets.CopilotToken;
        f.Vars["COPILOT_GH"] = "true";
        f.Vars["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=" + UserBus;
        f.Vars["XDG_RUNTIME_DIR"] = "/run/user/1000";
        var expected = Install(os, kind, f);
        var found = await new CopilotDetector().DetectAsync(f.Host(), Ct);
        Assert.True(found.Found);

        // As the launcher does for a sign-in the gateway holds: nothing of it goes into the run's layout.
        var install = CliInstall.FromDetected(os, home, found with { SignIn = null },
            new FakeFolders(os, [.. expected.Command, home + "/.copilot/config.json", CopilotHome + "/config.json"]));
        var m = PolicyFixtures.Machine(os);
        var layout = RunLayout.Standard(os, m.Home, m.AppData, m.Install, PolicyFixtures.Me, AgentCli.Copilot, install, PolicyFixtures.Everyone) with
        {
            UserTempDir = os == TargetOs.MacOS ? PolicyFixtures.MacUserTemp : null,
            ResolverMasks = os == TargetOs.Linux ? LinuxResolverMasks.Candidates : [],
        };
        var run = PolicyFixtures.Run(TargetOs.Windows, CredentialMode.CopilotGatewaySignIn) with { Layout = layout, TeamEnv = teamEnv };
        return new Profile(os, SandboxRequestCompiler.Compile(NoHosts, null, null, run), run, expected);
    }

    private static GlobalPolicy NoHosts => GlobalPolicy.Default with { Network = new NetworkPolicy([]) };

    // ------------------------------------------------------------------ what it may read

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TheInstallIsGrantedExactly_AndTheProgramCanBeReadAndStarted(TargetOs os, string kind)
    {
        var p = await CompileAsync(os, kind);
        var l = p.Spec.Layout;
        Assert.Equal([.. p.Kind.Grants, l.AppBinDir, l.RoleTextDir], p.List("readonlyPaths"));
        Assert.StartsWith(CommandLine.Join(os, p.Kind.Command) + " ", p.Run.Request["process"]!["commandLine"]!.GetValue<string>());
        foreach (var program in p.Kind.Command)
        {
            Assert.True(p.Reads(program), program);
            Assert.False(p.Writes(program), program);
            // Looking up a path reads each parent folder's metadata. Seatbelt allows that everywhere but below a denied
            // path, and bubblewrap makes the parents as empty folders: so none may be denied.
            for (var dir = program[..program.LastIndexOf('/')]; dir.Length > 0; dir = dir[..dir.LastIndexOf('/')]) Assert.False(p.Denied(dir), dir);
        }
        // The library itself takes the request (its parser; the profile is only built on the system it is for).
        var checkedByLibrary = SandboxRequestValidator.Validate(p.Run.RequestJson);
        Assert.True(checkedByLibrary.Accepted, checkedByLibrary.Detail);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task NothingElseOfASharedFolderIsGranted(TargetOs os, string kind)
    {
        var p = await CompileAsync(os, kind);
        var home = HomeOf(os);
        foreach (var folder in new[] { home, home + "/.local", home + "/.local/bin", home + "/.local/share", "/usr/local", "/usr/local/bin", "/usr/local/lib", "/usr/local/lib/node_modules" })
        {
            Assert.False(p.Reads(folder), folder);
            foreach (var other in new[] { "other-tool", "copilot-other", "node-other" }) Assert.False(p.Reads(folder + "/" + other), folder + "/" + other);
        }
        // Only the install that is used: not another copy of Copilot, nor node where Copilot does not need it.
        foreach (var program in new[] { home + "/.local/bin/copilot", "/usr/local/bin/copilot", "/usr/local/bin/node", home + "/.local/share/gh/copilot/copilot" })
            Assert.Equal(p.Kind.Command.Contains(program), p.Reads(program));
    }

    // ------------------------------------------------------------------ what stays blocked

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ThePersonsSignInsStayBlocked(TargetOs os, string kind)
    {
        var p = await CompileAsync(os, kind);
        var home = HomeOf(os);
        // Denied by name, whatever a policy grants.
        foreach (var folder in new[] { home + "/.copilot", CopilotHome }) Assert.Contains(folder, p.List("deniedPaths"));
        List<string> blocked =
        [
            home + "/.copilot/config.json", CopilotHome + "/config.json",
            home + "/.config/gh", home + "/.config/gh/hosts.yml", home + "/.local/share/gh", home + "/.local/share/gh/extensions",
            home + "/.local/share/keyrings/login.keyring",
        ];
        if (os == TargetOs.MacOS)
        {
            Assert.Contains(home + "/Library/Keychains", p.List("deniedPaths"));
            Assert.False(p.Run.Request["seatbelt"]!["keychainAccess"]!.GetValue<bool>());
            blocked.Add(home + "/Library/Keychains/login.keychain-db");
        }
        else
        {
            Assert.Contains("/run/dbus", p.List("deniedPaths"));
            blocked.AddRange([UserBus, "/run/user/1000/keyring/control", "/run/dbus/system_bus_socket"]);
        }
        Assert.All(blocked, b => Assert.False(p.Reads(b) || p.Writes(b), b));
        Assert.DoesNotContain(p.Env.Keys, k => k is "DBUS_SESSION_BUS_ADDRESS" or "XDG_RUNTIME_DIR" or "COPILOT_HOME");
    }

    // ------------------------------------------------------------------ network and environment

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TheNetworkIsTheGatewaysCopilotHost_AsOnWindows(TargetOs os, string kind)
    {
        var p = await CompileAsync(os, kind);
        var windows = SandboxRequestCompiler.Compile(NoHosts, null, null, PolicyFixtures.Run(TargetOs.Windows, CredentialMode.CopilotGatewaySignIn));
        Assert.Empty(p.Run.Gateway.AllowHosts);
        Assert.Equal([AgentPresets.CopilotHost], p.Run.Gateway.Vhosts.Where(v => v.Kind == "model").Select(v => v.Host));
        Assert.True(JsonNode.DeepEquals(windows.LaunchJson()["gateway"], p.Run.LaunchJson()["gateway"]));

        // Nothing leaves but through the gateway, and nothing comes in.
        var network = p.Run.Request["network"]!;
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["default"] = "deny" }, network["egress"]));
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["default"] = "deny", ["hostLoopback"] = "deny" }, network["ingress"]));
        Assert.Equal(SandboxRequestCompiler.NetworkProxy(os, PolicyFixtures.Port, PolicyFixtures.Token), p.Run.Request["runtimeConfig"]!["networkProxy"]!.GetValue<string>());
        Assert.Equal("http://copilot.yawble.internal", p.Env["COPILOT_API_URL"]);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TheEnvironmentHoldsTheRunTokenOnly(TargetOs os, string kind)
    {
        // The person is signed in, and a team tries to set the names too.
        SignInCatalog.CopilotReader = os == TargetOs.MacOS
            ? new MacCopilotSignInReader(new FakeMacKeychain().Add("https://github.com:alice", FakeSecrets.CopilotToken).Permit("https://github.com:alice"))
            : new LinuxCopilotSignInReader(new FakeSecretService().Add("/1", "https://github.com:alice", FakeSecrets.CopilotToken), HomeOf(os) + "/.copilot", _ => null);
        Assert.Equal(FakeSecrets.CopilotToken, SignInCatalog.CopilotReader.Read().Token);
        string[] never = ["GH_TOKEN", "GITHUB_TOKEN", "COPILOT_GH"];
        var p = await CompileAsync(os, kind, never.Append(AgentPresets.CopilotTokenVariable).ToDictionary(n => n, _ => FakeSecrets.CopilotToken));

        Assert.Equal("gho_" + PolicyFixtures.Token, p.Env["COPILOT_GITHUB_TOKEN"]);
        Assert.Equal("false", p.Env["COPILOT_AUTO_UPDATE"]);
        Assert.DoesNotContain(p.Env.Keys, k => never.Contains(k, StringComparer.OrdinalIgnoreCase));
        Assert.DoesNotContain(FakeSecrets.CopilotToken, p.Run.RequestJson);
        Assert.DoesNotContain(FakeSecrets.CopilotToken, p.Run.LaunchJson().ToJsonString());
    }

    // ------------------------------------------------------------------ the shared fixture

    [Theory]
    [InlineData(TargetOs.MacOS)]
    [InlineData(TargetOs.Linux)]
    public async Task ThePolicyFixture_IsWhatTheDetectorReports(TargetOs os)
    {
        var fixture = PolicyFixtures.Cli(os, AgentCli.Copilot, "copilot");
        var detected = (await CompileAsync(os, "npm")).Spec.Layout.CliInstall;
        Assert.Equal(detected.ReadOnlyFolders, fixture.ReadOnlyFolders);
        Assert.Equal(detected.Command, fixture.Command);
        Assert.Equal(detected.InstallKind, fixture.InstallKind);
    }
}
