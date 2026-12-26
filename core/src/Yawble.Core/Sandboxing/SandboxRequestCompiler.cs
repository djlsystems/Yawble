using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yawble.Core.Policy;

namespace Yawble.Core.Sandboxing;

internal static class SandboxJson
{
    // NewLine is pinned: the default is Environment.NewLine (CRLF on Windows), and these strings become
    // seed-file content inside the request, which must be byte-identical whatever the host OS.
    public static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public static readonly JsonSerializerOptions Compact = new() { WriteIndented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}

/// <summary>Everything about one run that is not policy.</summary>
public sealed record RunSpec
{
    public required RunLayout Layout { get; init; }
    public required CredentialMode Credential { get; init; }
    public required RunKind Kind { get; init; }
    public string? Prompt { get; init; }
    public string? Model { get; init; }

    /// <summary>A custom agent's argument changes (null for a built-in agent).</summary>
    public ArgvCustomization? Custom { get; init; }
    public required string RunId { get; init; }
    public required string SessionId { get; init; }

    /// <summary>The per-run bearer token: bus identity and the CLI's credential placeholder.</summary>
    public required string RunToken { get; init; }

    /// <summary>The run's gateway, bound on 127.0.0.1 (IPv4 only: Linux rejects a [::1] proxy).</summary>
    public required int GatewayPort { get; init; }

    /// <summary>The team's environment variables: added under the app's own (a name the app sets, or reserves, is skipped).</summary>
    public IReadOnlyDictionary<string, string>? TeamEnv { get; init; }

    /// <summary>
    /// The team's "Allow localhost (macOS)" setting (off by default). On macOS it opens the host's loopback to the run
    /// (network.ingress hostLoopback and default allow: the only loopback form the sandbox's Seatbelt backend accepts).
    /// Ignored on Windows and Linux, whose sandboxes give a run its own loopback.
    /// </summary>
    public bool AllowLocalhost { get; init; }

    /// <summary>
    /// Linux and macOS: an lstat-like look at the host the deny list is walked with before it goes into the request
    /// (<see cref="DeniedLinks"/>: a dangling link becomes its would-be target, a loop is left out). The launcher gives
    /// the host's (<see cref="Yawble.Core.Launch.LaunchHost.Lstat"/>, the real disk when unset); null: the list goes as compiled. Ignored on Windows.
    /// </summary>
    public Func<string, PathEntry>? DeniedLstat { get; init; }

    /// <summary>macOS: this run's own short temp folder (<see cref="RunTempFolder"/>); null elsewhere.</summary>
    public string? RunTemp => Layout.Os == TargetOs.MacOS && Layout.UserTempDir is { } t ? RunTempFolder.PathFor(t, RunId) : null;

    /// <summary>The team has Read the web on: the CA and bundle the run trusts (<see cref="ReadWebTrust"/>); null = off, none of it.</summary>
    public ReadWebTrust? ReadWeb { get; init; }

    /// <summary>A Yawble Agent run's computer policy (its file and this computer's instance id); null = none applied. Other CLIs ignore it.</summary>
    public YawbleAgentPolicyFile? YawbleAgentPolicy { get; init; }

    /// <summary>A Yawble Agent run's computer policy turns yolo mode off; such a run is refused (the launcher refuses it first). Other CLIs ignore it.</summary>
    public YawbleAgentNoYolo? YawbleAgentNoYolo { get; init; }
}

/// <summary>
/// Read the web trust for one run, public certificates only (the CA's private key never enters a run): the CA's
/// certificate, and a bundle of the system's roots with it for the clients that replace the system roots with a file.
/// </summary>
public sealed record ReadWebTrust(string CaPem, string BundlePem);

/// <summary>The compute limits that do not go into the request. DiskMb: the disk quota the core measures (<see cref="Launch.DiskQuota"/>).</summary>
public sealed record ComputeLimits(int IdleTimeoutSec, int WallTimeoutSec, int? DiskMb = null);

/// <summary>The compiler's output: the exact sandbox 1.0.0 request, plus what the core and the gateway enforce.</summary>
public sealed record CompiledRun(
    JsonObject Request,
    ComputeLimits Compute,
    GatewayPlan Gateway,
    IReadOnlyList<SeedFile> Seeds,
    EffectivePolicy Policy)
{
    /// <summary>The exact argv the request's command line was joined from (unredacted: record it through RunArgv.ForRecord).</summary>
    public IReadOnlyList<string> Argv { get; init; } = [];

    /// <summary>Linux and macOS: each denied path the request carries in another form or leaves out (<see cref="DeniedLinks"/>), for the launcher's log.</summary>
    public IReadOnlyList<DeniedPathChange> DeniedChanges { get; init; } = [];

    /// <summary>The exact JSON submitted to the sandbox.</summary>
    public string RequestJson => Request.ToJsonString(SandboxJson.Compact);

    /// <summary>Everything except the request, for the golden launch files and the terminal banner.</summary>
    public JsonObject LaunchJson() => new()
    {
        ["compute"] = new JsonObject
        {
            ["idleTimeoutSec"] = Compute.IdleTimeoutSec,
            ["wallTimeoutSec"] = Compute.WallTimeoutSec,
            ["diskMb"] = Compute.DiskMb,
        },
        ["gateway"] = new JsonObject
        {
            ["port"] = Gateway.Port,
            ["allowHosts"] = new JsonArray(Gateway.AllowHosts.Select(h => (JsonNode?)h).ToArray()),
            ["vhosts"] = new JsonArray(Gateway.Vhosts.Select(v => (JsonNode?)new JsonObject
            {
                ["host"] = v.Host,
                ["kind"] = v.Kind,
                ["upstream"] = v.Upstream,
                ["credential"] = v.Credential,
                ["allowedPaths"] = new JsonArray(v.AllowedPaths.Select(p => (JsonNode?)p).ToArray()),
            }).ToArray()),
        },
        ["seeds"] = new JsonArray(Seeds.Select(s => (JsonNode?)new JsonObject { ["path"] = s.Path, ["content"] = s.Content }).ToArray()),
        ["loosened"] = new JsonArray(Policy.Loosened.Select(l => (JsonNode?)l).ToArray()),
        ["maxConcurrentAgents"] = Policy.MaxConcurrentAgents,
    };
}

/// <summary>
/// The sandbox request compiler: a pure function of (effective policy, run) that emits one
/// create-and-run request pinned to contract 1.0.0 with telemetry off. It never emits an option on the
/// never-emit list; <see cref="SandboxRequestInvariants"/> re-checks every request it builds and throws if one
/// slipped through.
/// </summary>
public static partial class SandboxRequestCompiler
{
    /// <summary>Windows ProcessContainer refuses an env without SYSTEMROOT (policy.md, "Process and filesystem").</summary>
    public const string WindowsSystemRoot = @"C:\Windows";

    /// <summary>
    /// Under the app's bin folder: dotnet.exe, the wrapper that runs the real dotnet with builds in one MSBuild process
    /// (bridge/src/Yawble.DotnetShim). First on PATH in Windows sandboxes.
    /// </summary>
    public const string DotnetShimFolder = "dotnet-shim";

    /// <summary>
    /// macOS: the Mach services a run may look up beyond the sandbox's defaults. com.apple.SecurityServer and
    /// com.apple.trustd.agent build TLS certificate chains: without them every .NET HTTPS call fails "bad certificate
    /// format". com.apple.system.opendirectoryd.libinfo resolves the user's groups: without it .NET overflows reading a
    /// file another user owns (the SDK's apphost). SecurityServer serves only keychains whose files the caller can read,
    /// and ~/Library/Keychains is always denied (RunLayout.ImplicitDenied), so no login-keychain item reaches a run;
    /// keychainAccess stays false and securityd's data-protection service (com.apple.securityd.xpc) stays closed.
    /// </summary>
    public static IReadOnlyList<string> MacMachLookups { get; } =
        ["com.apple.SecurityServer", "com.apple.trustd.agent", "com.apple.system.opendirectoryd.libinfo"];

    public static CompiledRun Compile(
        GlobalPolicy global, PolicyPatch? overridePatch, PolicyPatch? loosen, RunSpec run,
        Func<string, string>? canonicalize = null)
    {
        var merged = PolicyMerger.Merge(global, overridePatch, loosen, run.Layout, canonicalize, deniedLstat: run.DeniedLstat);
        if (merged.Violations.Count > 0) throw new PolicyException(merged.Violations);
        return Compile(merged.Policy, run, canonicalize);
    }

    /// <summary>Read the web: the CA's public certificate, in the member's home (written as a seed each run it is on).</summary>
    public static string ReadWebCaFile(RunLayout l) => AgentPresets.Join(l, l.Workspace, ".yawble", "read-web-ca.pem");

    /// <summary>Read the web: the system's roots and the CA in one PEM file, beside <see cref="ReadWebCaFile"/>.</summary>
    public static string ReadWebBundleFile(RunLayout l) => AgentPresets.Join(l, l.Workspace, ".yawble", "read-web-bundle.pem");

    /// <summary>
    /// Where each client of a Read the web run finds the CA. Only a run whose team has Read the web on gets these (the
    /// trust is per run: nothing is added to any store of this computer, so no other team's run and none of the person's
    /// own programs trust the CA).
    /// <list type="bullet">
    /// <item>SSL_CERT_FILE = the bundle: OpenSSL (Linux .NET, Python's ssl, Ruby, git with OpenSSL, curl with OpenSSL).</item>
    /// <item>REQUESTS_CA_BUNDLE = the bundle: Python requests / pip (certifi otherwise).</item>
    /// <item>CURL_CA_BUNDLE = the bundle: curl, including Windows' own curl.exe, whose schannel backend takes a CA file.</item>
    /// <item>NODE_EXTRA_CA_CERTS = the CA alone: Node.js and npm add it to their own roots.</item>
    /// <item>GIT_CONFIG_COUNT/KEY/VALUE: http.sslCAInfo = the bundle, and http.schannelUseSSLCAInfo = true so Git for
    /// Windows' schannel backend uses that file too (the OpenSSL backend reads it anyway).</item>
    /// </list>
    /// Windows schannel's own trust (the certificate store) is NOT given: the only store a run could use is the user's
    /// (CurrentUser\Root), which every program of this Windows user, every other team's runs included, would then
    /// trust. So .NET on Windows (dotnet restore), PowerShell and other WinHTTP/schannel programs that read the store do
    /// not trust the CA, and their TLS to a Read the web host fails rather than reading it; curl.exe and git above do.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ReadWebEnvironment(RunLayout l, ReadWebTrust? trust)
    {
        if (trust is null) return new Dictionary<string, string>();
        var bundle = ReadWebBundleFile(l);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SSL_CERT_FILE"] = bundle,
            ["REQUESTS_CA_BUNDLE"] = bundle,
            ["CURL_CA_BUNDLE"] = bundle,
            ["NODE_EXTRA_CA_CERTS"] = ReadWebCaFile(l),
            ["GIT_CONFIG_COUNT"] = "2",
            ["GIT_CONFIG_KEY_0"] = "http.sslCAInfo",
            ["GIT_CONFIG_VALUE_0"] = bundle,
            ["GIT_CONFIG_KEY_1"] = "http.schannelUseSSLCAInfo",
            ["GIT_CONFIG_VALUE_1"] = "true",
        };
    }

    /// <summary>The two PEM files a Read the web run reads its trust from; none when it is off.</summary>
    public static IReadOnlyList<SeedFile> ReadWebSeeds(RunLayout l, ReadWebTrust? trust) =>
        trust is null ? [] : [new SeedFile(ReadWebCaFile(l), trust.CaPem), new SeedFile(ReadWebBundleFile(l), trust.BundlePem)];

    public static CompiledRun Compile(EffectivePolicy policy, RunSpec run, Func<string, string>? canonicalize = null)
    {
        var l = run.Layout;
        var os = l.Os;
        var paths = new PolicyPaths(os, l.Home, canonicalize);
        CheckRun(run);

        string R(string p) => paths.Resolve(p) ?? throw new ArgumentException($"not an absolute {os} path: {p}");
        List<string> Ordered(IEnumerable<string> items) => items.Select(R).Distinct(paths.Comparer).ToList();

        // macOS: the run's own short temp folder, read-write (which also lets a Unix socket bind in it).
        var runTemp = run.RunTemp is { } t ? R(t) : null;
        if (os == TargetOs.MacOS && runTemp is null)
            throw new ArgumentException("a macOS run needs the per-user temp folder (DARWIN_USER_TEMP_DIR) for its own temp folder");
        var readwrite = Ordered(l.ImplicitReadwrite.Concat(l.SignInReadwrite).Concat(runTemp is null ? [] : [runTemp]).Concat(policy.Readwrite));
        var readonlyPaths = Ordered(l.ImplicitReadonly.Concat(policy.Readonly))
            .Where(p => !readwrite.Any(rw => paths.Same(rw, p))).ToList();
        // macOS: Homebrew's <prefix>/opt/<formula> links, granted as the links themselves (RunLayout.HostToolLinks): never
        // canonicalised, which would make each its keg and leave the link Seatbelt checks ungranted.
        if (os == TargetOs.MacOS)
            foreach (var link in l.HostToolLinks)
            {
                var n = paths.Normalize(link) ?? throw new ArgumentException($"not an absolute {os} path: {link}");
                if (n == "/") throw new ArgumentException("a host-tool link grant is never the root");
                if (!readonlyPaths.Any(p => paths.Same(p, n)) && !readwrite.Any(p => paths.Same(p, n))) readonlyPaths.Add(n);
            }
        var denied = Ordered(l.ImplicitDenied.Concat(policy.Denied));
        // Linux and macOS: sandbox 1.1.0 refuses a denied path that is a dangling link or a loop. A dangling link is
        // denied as its would-be target; a loop is left out (DeniedLinks). A denied path a link turns into /, the home, the
        // app root or a grant refuses the run (DeniedPathRefusedException). Windows is unchanged.
        IReadOnlyList<DeniedPathChange> deniedChanges = [];
        if (os != TargetOs.Windows && run.DeniedLstat is { } lstat)
            (denied, deniedChanges) = DeniedLinks.Apply(denied, lstat, paths,
            [
                (R(l.Home), "the home"), (R(l.AppDataRoot), "the app root"),
                .. readwrite.Select(g => (g, "a read/write grant")), .. readonlyPaths.Select(g => (g, "a read-only grant")),
            ]);

        var env = BaseEnvironment(run, runTemp);
        foreach (var (k, v) in AgentPresets.Environment(l, run.Credential, run.RunToken, run.Model, run.YawbleAgentPolicy)) env[k] = v;
        // HOME is the canonical workspace, like cwd and the grants: an app data root reached through a symlink
        // (macOS temp folders, /var -> /private/var) must not give the sandbox a HOME outside its own grants.
        env["HOME"] = R(l.Workspace);
        if (os == TargetOs.Windows) env["USERPROFILE"] = env["HOME"];
        foreach (var (k, v) in ReadWebEnvironment(l, run.ReadWeb)) env[k] = v;
        foreach (var (k, v) in run.TeamEnv ?? new Dictionary<string, string>())
        {
            if (!env.ContainsKey(k) && !Teams.TeamEnv.Reserved(k)) env[k] = v;
        }

        var argv = AgentPresets.Arguments(l, run.Credential, run.Kind, run.Prompt, run.SessionId, run.Model, run.Custom);
        var request = new JsonObject
        {
            ["version"] = SandboxPin.RequestContract,
            ["containment"] = os.Containment(),
        };
        if (os == TargetOs.Windows) request["containerId"] = "yawble-" + run.RunId;
        request["process"] = new JsonObject
        {
            ["commandLine"] = CommandLine.Join(os, argv),
            ["cwd"] = R(l.ClonePath),
            // Always explicit: an omitted env gives Windows the user-profile env, and the sandbox strips and
            // re-injects the proxy variables itself (from runtimeConfig.networkProxy, token included), so none are set here.
            ["env"] = new JsonArray(env.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => (JsonNode?)$"{e.Key}={e.Value}").ToArray()),
            ["timeout"] = (long)Bus.RunTimeRules.Bound(policy.Compute.WallTimeoutSec).TotalMilliseconds,
        };
        request["filesystem"] = new JsonObject
        {
            ["readonlyPaths"] = Array(readonlyPaths),
            ["readwritePaths"] = Array(readwrite),
            ["deniedPaths"] = Array(denied),
        };
        request["network"] = new JsonObject
        {
            ["egress"] = new JsonObject { ["default"] = "deny" },
            // Windows unpackaged accepts only the identity-less proxy: ingress allow + hostLoopback allow
            // (microsoft/mxc network_parser.rs:370-397; an accepted residual). Linux and macOS: both deny.
            // macOS with the team's "Allow localhost": both allow. Seatbelt refuses hostLoopback allow under an ingress
            // default of deny (its inbound half is the same rule), so this is the one loopback form it takes: it emits
            // (allow network-outbound (remote ip "localhost:*")), (allow network-inbound (local ip)) and
            // (allow network-bind (local ip)). Egress stays deny and the gateway stays the only proxy.
            ["ingress"] = os == TargetOs.Windows || (os == TargetOs.MacOS && run.AllowLocalhost)
                ? new JsonObject { ["default"] = "allow", ["hostLoopback"] = "allow" }
                : new JsonObject { ["default"] = "deny", ["hostLoopback"] = "deny" },
        };
        request["runtimeConfig"] = new JsonObject { ["networkProxy"] = NetworkProxy(os, run.GatewayPort, run.RunToken) };
        // Windows keeps Win32k (ui.disable false): with it off, every program that imports USER32 (git, grok,
        // PowerShell) dies with STATUS_DLL_INIT_FAILED. Every other UI limit is then
        // explicit and strict in processContainer.ui. Linux and macOS: the UI stays disabled.
        request["ui"] = new JsonObject { ["disable"] = os != TargetOs.Windows, ["clipboard"] = policy.Clipboard, ["injection"] = false };
        if (os == TargetOs.Windows)
        {
            request["processContainer"] = new JsonObject
            {
                ["ui"] = WindowsUiLimits(),
                // The drive root is enumerable (recursive: names, never contents; deniedPaths stay closed): without it sandbox release 1.0.1 denies cmd del,
                // rmdir /s and Remove-Item inside a read/write grant (microsoft/mxc#1676) and Node cannot run a script (lstat C:\).
                ["filesystem"] = new JsonObject
                {
                    ["enumeratePaths"] = Array(WindowsEnumeratePaths(readonlyPaths.Concat(readwrite).ToList(), denied, paths)),
                },
            };
            // The host's ACLs are never changed: refuse the sandbox's Tier 3 host-DACL fallback.
            request["fallback"] = new JsonObject { ["allowDaclMutation"] = false };
        }
        if (os == TargetOs.MacOS)
        {
            // Explicitly off: no login keychain from the sandbox (credential stores). Only the Mach services certificate
            // checks and group lookups need (MacMachLookups).
            request["seatbelt"] = new JsonObject
            {
                ["keychainAccess"] = false,
                ["extraMachLookups"] = new JsonArray(MacMachLookups.Select(n => (JsonNode?)n).ToArray()),
            };
        }
        request["telemetry"] = new JsonObject { ["enabled"] = SandboxPin.TelemetryEnabled };

        var compiled = new CompiledRun(
            request,
            new ComputeLimits(policy.Compute.IdleTimeoutSec, policy.Compute.WallTimeoutSec, policy.Compute.DiskMb),
            new GatewayPlan(run.GatewayPort, [.. policy.AllowHosts, .. AgentPresets.PassthroughHosts(run.Credential)],
                AgentPresets.Vhosts(run.Credential)),
            [.. AgentPresets.Seeds(l, run.Credential, run.Model, run.YawbleAgentPolicy), .. ReadWebSeeds(l, run.ReadWeb)],
            policy)
        { Argv = argv, DeniedChanges = deniedChanges };

        var problems = SandboxRequestInvariants.Check(compiled, run, canonicalize);
        if (problems.Count > 0)
            throw new InvalidOperationException("compiler invariant violated: " + string.Join("; ", problems));
        return compiled;
    }

    /// <summary>
    /// Whether the sandbox on <paramref name="os"/> takes the run token in runtimeConfig.networkProxy, and so whether the
    /// run's gateway asks for it on CONNECT (RunGatewaySpec.ConnectNeedsToken). The sandbox strips the proxy variables
    /// from process.env and sets HTTP_PROXY, HTTPS_PROXY and ALL_PROXY (both cases) from networkProxy itself, so the URL
    /// is the only way the token reaches a client's Proxy-Authorization.
    /// Windows (ProcessContainer) and macOS (Seatbelt): yes. Their loopback is open to the sandbox (Windows'
    /// identity-less proxy needs hostLoopback allow; macOS with the team's Allow localhost), so another run's gateway
    /// port is reachable from inside and only the token ties a CONNECT to its run.
    /// Linux (Bubblewrap): no. Sandbox release 1.0.1 refuses a networkProxy that carries credentials (it would pass it to
    /// bwrap as a --setenv argument, readable by every local user in /proc/&lt;pid&gt;/cmdline), and the run's network
    /// namespace (slirp4netns, the proxy-only firewall) reaches only this run's gateway port: the port is the binding there
    /// (GuardrailCheck's net.host-loopback and net.host-loopback-slirp attempts check it).
    /// </summary>
    public static bool ProxyCarriesToken(TargetOs os) => os != TargetOs.Linux;

    /// <summary>runtimeConfig.networkProxy: the run's gateway on 127.0.0.1, with the run token as password where the sandbox takes it.</summary>
    public static string NetworkProxy(TargetOs os, int port, string runToken) =>
        ProxyCarriesToken(os) ? Gateway.RunGateway.ProxyUrlFor(port, runToken) : $"http://127.0.0.1:{port}";

    /// <summary>The strict Windows UI limits that go with ui.disable false (microsoft/mxc UIPolicy_Schema.md).</summary>
    public static JsonObject WindowsUiLimits() => new()
    {
        ["isolation"] = "container",
        ["desktopSystemControl"] = false,
        ["systemSettings"] = "none",
        ["ime"] = false,
    };

    /// <summary>
    /// The drive root (upper-case, "C:\") of every drive-letter grant that is not itself denied. enumeratePaths is
    /// recursive in sandbox release 1.0.1, so the root already covers every ancestor: names anywhere on that drive
    /// become listable, file contents and deniedPaths stay closed. Sorted, distinct.
    /// </summary>
    public static List<string> WindowsEnumeratePaths(IReadOnlyList<string> grants, IReadOnlyList<string> denied, PolicyPaths paths)
    {
        var result = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var grant in grants)
            if (grant.Length >= 3 && char.IsAsciiLetter(grant[0]) && grant[1] == ':' && grant[2] == '\\')
            {
                var root = char.ToUpperInvariant(grant[0]) + @":\";
                if (!denied.Any(d => paths.IsWithin(root, d))) result.Add(root);
            }
        return [.. result];
    }

    private static Dictionary<string, string> BaseEnvironment(RunSpec run, string? runTemp)
    {
        var l = run.Layout;
        string J(params string[] parts) => AgentPresets.Join(l, l.Workspace, parts);
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HOME"] = l.Workspace,
            ["YAWBLE_RUN_TOKEN"] = run.RunToken,
            ["IS_SANDBOX"] = "1",
            ["TERM"] = "xterm-256color",
        };
        if (l.Os == TargetOs.Windows)
        {
            // Windows PowerShell's folder too, as on every Windows PATH: a CLI's shell tool finds powershell.exe by name
            // (Grok 1.0.77: "Terminal error: IO Error: program not found" without it).
            // The app's dotnet wrapper first: builds in one MSBuild process (DotnetShimFolder).
            env["PATH"] = string.Join(';', [new PolicyPaths(l.Os, l.Home).Combine(l.AppBinDir, DotnetShimFolder),
                .. l.CliInstall.PathFolders, .. l.HostToolFolders, l.AppBinDir, WindowsSystemRoot + @"\System32", WindowsSystemRoot,
                WindowsSystemRoot + @"\System32\WindowsPowerShell\v1.0"]);
            env["SYSTEMROOT"] = WindowsSystemRoot;
            env["WINDIR"] = WindowsSystemRoot;
            env["USERPROFILE"] = l.Workspace;
            env["LOCALAPPDATA"] = J("AppData", "Local");
            env["APPDATA"] = J("AppData", "Roaming");
            env["TEMP"] = l.Tmp;
            env["TMP"] = l.Tmp;
            env["PATHEXT"] = ".COM;.EXE;.BAT;.CMD";
            // The machine-wide folders (not the person's): NuGet, the .NET SDK and npm resolve their machine config
            // through them, and NuGet fails "Value cannot be null (path1)" without ProgramData.
            var drive = WindowsSystemRoot[..2];
            env["SystemDrive"] = drive;
            env["ProgramData"] = drive + @"\ProgramData";
            env["ALLUSERSPROFILE"] = drive + @"\ProgramData";
            env["ProgramFiles"] = drive + @"\Program Files";
            env["ProgramFiles(x86)"] = drive + @"\Program Files (x86)";
            env["CommonProgramFiles"] = drive + @"\Program Files\Common Files";
        }
        else
        {
            var system = string.Join(':', l.Os == TargetOs.MacOS ? Launch.HostTools.MacRunPath : Launch.HostTools.LinuxRunPath);
            // macOS: the app's dotnet wrapper first (DotnetShimFolder: MSBuild's worker sockets would go to /tmp, which the
            // sandbox refuses), then the host's .NET SDK folder and Node.js bin folder (HostTools.DetectMacTools; granted read-only
            // through RunLayout.HostToolGrants: a Homebrew Node.js's whole keg, its libraries' kegs and OpenSSL's etc folders, plus
            // its opt links as links through RunLayout.HostToolLinks; a nodejs.org one as single files). Linux: a
            // per-user Node.js's real bin folder when no system one is 22 or later (HostTools.DetectLinuxTools; its prefix,
            // e.g. ~/.local/node, granted read-only), before the system folders.
            string[] shim = l.Os == TargetOs.MacOS ? [new PolicyPaths(l.Os, l.Home).Combine(l.AppBinDir, DotnetShimFolder)] : [];
            env["PATH"] = string.Join(':', [.. shim, .. l.CliInstall.PathFolders, .. l.HostToolFolders, l.AppBinDir, system]);
            // macOS: the run's own short folder (RunTempFolder), so .NET's pipes ($TMPDIR/CoreFxPipe_<name>) fit in a
            // Unix socket's 104 bytes. Linux: the member's tmp. CLAUDE_CODE_TMPDIR stays the member's tmp (AgentPresets).
            var tmp = runTemp ?? l.Tmp;
            env["TMPDIR"] = tmp;
            // zsh (macOS's shell) writes here-documents under $TMPPREFIX, /tmp/zsh by default, which the sandbox refuses:
            // "can't create temp file for here document: operation not permitted", and `cat > f <<E` wrote an empty file.
            env["TMPPREFIX"] = new PolicyPaths(l.Os, l.Home).Combine(tmp, "zsh");
            env["LANG"] = "C.UTF-8";
            // Caches and config under the member's workspace.
            env["XDG_CONFIG_HOME"] = J(".config");
            env["XDG_CACHE_HOME"] = J(".cache");
            env["XDG_DATA_HOME"] = J(".local", "share");
            env["XDG_STATE_HOME"] = J(".local", "state");
        }
        // The .NET SDK's first-run state, NuGet's package folder and telemetry: all in the member's own home.
        env["DOTNET_CLI_HOME"] = l.Workspace;
        env["DOTNET_NOLOGO"] = "1";
        env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        env["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        env["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        env["NUGET_PACKAGES"] = J(".nuget", "packages");
        // Node's built-in fetch (undici) ignores HTTPS_PROXY unless told to, and connects directly, which the sandbox
        // refuses (EACCES): npm itself uses the proxy, but install scripts that fetch (Electron's download) do not.
        env["NODE_USE_ENV_PROXY"] = "1";
        // macOS: .NET opens dual-mode IPv6 sockets and reaches the gateway at 127.0.0.1 as ::ffff:127.0.0.1, which the
        // sandbox profile's loopback rule does not match (NuGet's restore: "NU1301 ... Permission denied"). This gives
        // every .NET program in the run plain IPv4 sockets.
        if (l.Os == TargetOs.MacOS) env["DOTNET_SYSTEM_NET_DISABLEIPV6"] = "1";
        // Windows ProcessContainer: a named pipe with an ordinary name cannot be opened again, not even by the process
        // that made it (only \\.\pipe\LOCAL\ names work; microsoft/mxc#1706). MSBuild's worker nodes, its build
        // server and the compiler server talk over such pipes, so a parallel build fails ("Build FAILED", 0 errors) and
        // leaves idle workers that keep the agent's shell open. The dotnet wrapper first on PATH (DotnetShimFolder) builds
        // with -m:1; these keep MSBuild from starting anything else that would wait on a pipe. macOS the same: MSBuild's
        // and the compiler server's sockets are made in /tmp, which the sandbox refuses ("Permission denied" at bind).
        if (l.Os is TargetOs.Windows or TargetOs.MacOS)
        {
            env["MSBUILDDISABLENODEREUSE"] = "1";
            env["MSBUILDUSESERVER"] = "0";
            env["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
            env["UseSharedCompilation"] = "false"; // MSBuild reads environment variables as properties
        }
        // The team's shared view (read-only). Members fetch a teammate's branch from its bundle:
        // `git fetch "$YAWBLE_TEAM_BUNDLE" members/<team>/<name>` (a path fetch needs sh.exe on Windows, microsoft/mxc#1061).
        if (l.TeamDocuments is not null) env["YAWBLE_TEAM_DOCS"] = l.TeamDocuments;
        if (l.SharedRepo is not null)
        {
            env["YAWBLE_TEAM_REPO"] = l.SharedRepo;
            env["YAWBLE_TEAM_BUNDLE"] = new PolicyPaths(l.Os, l.Home).Combine(l.SharedRepo, Teams.TeamRepos.SharedBundleFile);
        }
        return env;
    }

    private static void CheckRun(RunSpec run)
    {
        var errors = new List<string>();
        if (run.GatewayPort is < 1024 or > 65535) errors.Add("gateway port must be 1024..65535");
        if (!TokenPattern().IsMatch(run.RunToken)) errors.Add("run token must be 32-128 URL-safe characters");
        if (!IdPattern().IsMatch(run.RunId)) errors.Add("run id must be 1-64 of [A-Za-z0-9-]");
        if (!IdPattern().IsMatch(run.SessionId)) errors.Add("session id must be 1-64 of [A-Za-z0-9-]");
        if (run.Kind == RunKind.Headless && string.IsNullOrWhiteSpace(run.Prompt)) errors.Add("a headless run needs a prompt");
        if (run.Model is { } m && !ModelPattern().IsMatch(m)) errors.Add("model must be 1-128 of [A-Za-z0-9._:/@-]");
        if (AgentPresets.CliOf(run.Credential) != run.Layout.Cli)
            errors.Add("the credential mode does not match the layout's CLI");
        if (errors.Count > 0) throw new ArgumentException(string.Join("; ", errors));
    }

    private static JsonArray Array(IEnumerable<string> items) => new(items.Select(i => (JsonNode?)i).ToArray());

    [GeneratedRegex("^[A-Za-z0-9_-]{32,128}$")]
    private static partial Regex TokenPattern();

    [GeneratedRegex("^[A-Za-z0-9-]{1,64}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[A-Za-z0-9._:/@-]{1,128}$")]
    private static partial Regex ModelPattern();
}
