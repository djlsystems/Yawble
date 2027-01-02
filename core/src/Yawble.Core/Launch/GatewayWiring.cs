using Yawble.Core.Bus;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Sandboxing;
using Yawble.Core.Policy;
using Yawble.Core.Transcripts;

namespace Yawble.Core.Launch;

// The launcher's seams (Seams.cs) on the real pieces: the per-run gateway and its log, the run-token
// registry, the MCP bus server behind bus.yawble.internal, the credential service with the host Grok home, and the
// transcripts. Nothing here holds a credential value: the gateway reads them per request.

/// <summary>Starts one <see cref="RunGateway"/> per run, with the run's vhosts and CONNECT allowlist.</summary>
/// <remarks>
/// Read the web: <paramref name="readWeb"/> is the teams' setting (teams.read_web, 0081), read at each run start. When
/// the run's team has it on and the host has the CA (<see cref="GatewayHost.ReadWebCa"/>), the gateway reads https
/// for it and the run is given the CA's public certificate (<see cref="IRunGateway.ReadWeb"/>); a CA that cannot be
/// read or made leaves the run as if it were off. <paramref name="systemRoots"/>: the roots put in the run's bundle.
/// </remarks>
public sealed class GatewayRunFactory(GatewayHost host, IReadWebSettings? readWeb = null,
    Func<IEnumerable<System.Security.Cryptography.X509Certificates.X509Certificate2>>? systemRoots = null, Action<string>? log = null) : IRunGatewayFactory
{
    private (ReadWebTeamSetting? Setting, ReadWebTrust? Trust) ReadWebFor(string team)
    {
        if (readWeb is null || host.ReadWebCa is not { } ca) return (null, null);
        ReadWebTeamSetting setting;
        try
        {
            setting = readWeb.For(team);
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            log?.Invoke($"read the web: the setting of team '{team}' could not be read ({e.Message}); off for this run");
            return (null, null);
        }
        if (!setting.On) return (null, null);
        try
        {
            return (setting, new ReadWebTrust(ca.CertificatePem(), ca.BundlePem((systemRoots ?? ReadWebCa.SystemRoots)())));
        }
        catch (Exception e) when (e is CredentialStoreException or IOException or UnauthorizedAccessException
                                      or System.Security.Cryptography.CryptographicException)
        {
            log?.Invoke($"read the web: this computer's CA could not be read or made ({e.Message}); off for this run of team '{team}'");
            return (null, null);
        }
    }

    public Task<IRunGateway> StartAsync(RunIdentity run, RunActivity activity, CancellationToken ct)
    {
        var (readWebSetting, readWebTrust) = ReadWebFor(run.Team);
        var cli = run.Cli.Id();
        var grokMode = run.Credential == CredentialMode.GrokApiKey ? GrokMode.ApiKey : GrokMode.Session;
        var copilotFromHost = run.Credential == CredentialMode.CopilotGatewaySignIn;
        var vhosts = new HashSet<string>(RunGatewaySpec.VhostsFor(cli, grokMode), StringComparer.OrdinalIgnoreCase);
        if (copilotFromHost) vhosts.Add(Vhosts.Copilot);
        var codexFromHost = run.Credential == CredentialMode.CodexGatewaySignIn;
        if (codexFromHost) vhosts.Add(Vhosts.Codex);
        // Counted by the run's gateway, told by its bus server, named in its verdict.
        var refused = new RefusedHostTally($"{run.Team}/{run.Member}", () => host.Refusals, activity.Clock);
        var spec = new RunGatewaySpec(run.RunNumber, $"{run.Team}/{run.Member}", vhosts,
            run.AllowHosts.ToList(), run.TokenLifetime)
        {
            RefusedHosts = refused,
            HostSignIn = AgentPresets.IsHostSignIn(run.Credential),
            RunKey = run.RunKey,
            ClaudeFromHost = run.Credential == CredentialMode.ClaudeGatewaySignIn,
            CopilotFromHost = copilotFromHost,
            CodexFromHost = codexFromHost,
            ModelActivity = activity.Saw,
            ModelRequest = activity.ModelRequest,
            // The compiled request's proxy URL carries the token exactly where the gateway asks for it on CONNECT.
            ConnectNeedsToken = SandboxRequestCompiler.ProxyCarriesToken(TargetOsExtensions.Host),
            ReadWeb = readWebSetting,
            NeverConnect = AgentPresets.NeverConnectHosts(run.Credential),
        };
        IBusEndpoint bus = run.Tools ?? (run.Bus is null ? new NoBusEndpoint() : new McpBusServer(run.Bus, refused));
        var since = host.Log.Now;
        var gateway = host.Start(spec, new TouchingBusEndpoint(bus, activity));
        return Task.FromResult<IRunGateway>(new GatewayAdapter(gateway, host.Log, spec, since, readWebTrust));
    }

    private sealed class GatewayAdapter(RunGateway gateway, GatewayLog log, RunGatewaySpec spec, DateTimeOffset since, ReadWebTrust? readWeb) : IRunGateway
    {
        public ReadWebTrust? ReadWeb => readWeb;

        public int Port => gateway.Port;

        public string RunToken => gateway.Token.Value;

        public string? ModelUsed => gateway.GrokModelUsed;

        /// <summary>
        /// The gateway was bound with the run's vhosts and allowlist before the compiler ran (it needs the port and
        /// token); the compiled plan must say the same, or the request and the gateway would disagree.
        /// </summary>
        public void Configure(GatewayPlan plan)
        {
            if (plan.Port != gateway.Port) throw new InvalidOperationException($"the compiled request names port {plan.Port}, the gateway is on {gateway.Port}");
            var extraHosts = plan.AllowHosts.Except(spec.AllowHosts, StringComparer.OrdinalIgnoreCase).ToList();
            if (extraHosts.Count > 0) throw new InvalidOperationException("the compiled request allows hosts the gateway does not: " + string.Join(", ", extraHosts));
            var extraVhosts = plan.Vhosts.Select(v => v.Host).Where(h => !h.Equals(Vhosts.Bus, StringComparison.OrdinalIgnoreCase) && !spec.ModelVhosts.Contains(h)).ToList();
            if (extraVhosts.Count > 0) throw new InvalidOperationException("the compiled request uses vhosts the gateway does not serve: " + string.Join(", ", extraVhosts));
        }

        public GatewayVerdict Verdict() =>
            GatewayVerdicts.From(log.Read(spec.RunId).Where(e => e.At >= since).ToList()) with { RefusedOften = spec.RefusedHosts?.Refused() ?? [] };

        public ValueTask DisposeAsync() => gateway.DisposeAsync(); // revokes the run token
    }
}

/// <summary>Reads a run's verdict from its gateway log (never from the CLI's exit code).</summary>
public static class GatewayVerdicts
{
    public static GatewayVerdict From(IReadOnlyList<GatewayEvent> events)
    {
        var denied = events.Where(e => e.Kind == GatewayEventKinds.ConnectDenied).ToList();
        var hosts = denied.Select(e => e.Target ?? "?").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // A credential problem counts unless a later forward on the same vhost succeeded (the keeper refreshed and the
        // CLI retried). "Grok login expired: sign in again" is the gateway's wording when the keeper cannot refresh.
        GatewayEvent? problem = null;
        foreach (var e in events)
        {
            if (e.Kind == GatewayEventKinds.CredentialProblem) problem = e;
            else if (problem is not null && e.Kind == GatewayEventKinds.Forward && e.Status is >= 200 and < 300
                && string.Equals(e.Vhost, problem.Vhost, StringComparison.OrdinalIgnoreCase)) problem = null;
        }
        GatewayEvent? limited = null;
        foreach (var e in events)
        {
            if (e.Kind == GatewayEventKinds.RateLimited) limited = e;
            else if (limited is not null && e.Kind == GatewayEventKinds.Forward && e.Status is >= 200 and < 300
                && string.Equals(e.Vhost, limited.Vhost, StringComparison.OrdinalIgnoreCase)) limited = null;
        }
        // A CONNECT refused again in the same run is folded onto its first row: count the refusals, not the rows.
        var (until, known, kind, untimed) = ReadLimit(limited?.Detail);
        return new GatewayVerdict(problem is not null, denied.Sum(e => e.Count), hosts, problem?.Detail)
        {
            RateLimitedUntil = until,
            RateLimitKnown = known,
            RateLimitKind = limited is null ? null : kind,
            UsageUntimed = limited is not null && untimed,
        };
    }

    /// <summary>
    /// A rate-limited event's detail (RunGateway.RateLimitDetail): the ISO instant or "untimed" first, then kind= and
    /// reset=unknown. An older detail that is only the instant reads as a known rate limit.
    /// </summary>
    internal static (DateTimeOffset? Until, bool Known, string Kind, bool Untimed) ReadLimit(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return (null, true, UsageLimitKinds.Rate, false);
        var parts = detail.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var kind = parts.FirstOrDefault(p => p.StartsWith("kind=", StringComparison.Ordinal))?[5..] ?? UsageLimitKinds.Rate;
        if (kind is not (UsageLimitKinds.Usage or UsageLimitKinds.Monthly)) kind = UsageLimitKinds.Rate;
        var known = !parts.Contains("reset=unknown", StringComparer.Ordinal);
        if (parts[0] == "untimed") return (null, false, kind, true);
        return DateTimeOffset.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
            ? (at, known, kind, false)
            : (null, true, UsageLimitKinds.Rate, false);
    }
}

/// <summary>Every bus call the run's bridge makes resets the idle watchdog (progress).</summary>
public sealed class TouchingBusEndpoint(IBusEndpoint inner, RunActivity activity) : IBusEndpoint
{
    public async Task<BusReply> HandleAsync(byte[] body, CancellationToken ct)
    {
        activity.Touch();
        try
        {
            return await inner.HandleAsync(body, ct);
        }
        finally
        {
            activity.Touch();
        }
    }
}

/// <summary>A run with no bus run (an interactive session) has no bus tools: bus.yawble.internal answers 404.</summary>
public sealed class NoBusEndpoint : IBusEndpoint
{
    public Task<BusReply> HandleAsync(byte[] body, CancellationToken ct) =>
        Task.FromResult(new BusReply(404, """{"jsonrpc":"2.0","id":null,"error":{"code":-32601,"message":"this session has no bus tools"}}"""));
}

/// <summary>
/// Host sign-in: every CLI uses its own sign-in on this computer. The app's own credential
/// store (pasted setup-token / API keys) and its private Grok home with the keeper are not a source for a run;
/// whether the person is signed in is decided per launch from the detected CLI (presence of its sign-in files).
/// Yawble Agent is the exception: it has no sign-in of its own a run may use, so its model source (Yawble Cloud, signed in on
/// the linked site, <paramref name="yawbleAgent"/>) must resolve before a run starts. Not linked or not signed in, the run is
/// refused with the one sentence saying what to do (<see cref="YawbleAgentModel.NotReady"/>).
/// </summary>
public sealed class HostSignInModes(YawbleAgentModel? yawbleAgent = null) : ICredentialModes
{
    public CredentialMode? ModeFor(AgentCli cli) => AgentPresets.HostSignInMode(cli);

    public string? NotReady(AgentCli cli)
    {
        if (cli != AgentCli.YawbleAgent || yawbleAgent is null) return null;
        if (yawbleAgent.NotReady() is { } sentence) return sentence;
        return yawbleAgent.Resolve() is { Upstream: null } refused ? $"{AgentCli.YawbleAgent.DisplayName()} cannot run: {refused.Problem}" : null;
    }
}

/// <summary>
/// The person's credential choice per CLI, from the credential service and the host Grok home. Not wired
/// into the launcher, which uses <see cref="HostSignInModes"/>.
/// </summary>
public sealed class ServiceCredentialModes(CredentialService credentials, GrokHome grokHome) : ICredentialModes
{
    public CredentialMode? ModeFor(AgentCli cli)
    {
        if (cli == AgentCli.Claude)
        {
            var (mode, value) = credentials.ClaudeCredential();
            if (value is null) return null;
            return mode == ClaudeMode.Subscription ? CredentialMode.ClaudeSubscription : CredentialMode.ClaudeApiKey;
        }
        // Grok 2.x runs only with the person's own xAI/Grok sign-in held by the gateway.
        if (cli == AgentCli.GrokUnified) return File.Exists(grokHome.AuthFile) ? CredentialMode.GrokUnifiedGatewaySignIn : null;
        if (credentials.GrokMode == GrokMode.ApiKey)
            return credentials.Get(CredentialSlot.XaiApiKey) is null ? null : CredentialMode.GrokApiKey;
        // Login mode: a Grok login in the host Grok home (expired is fine: the gateway asks the keeper to refresh it).
        return File.Exists(grokHome.AuthFile) ? CredentialMode.GrokLogin : null;
    }
}

/// <summary>One run's transcript: the raw terminal bytes, as the supervisor's pumps read them.</summary>
public interface IRunTranscript : IAsyncDisposable
{
    void Write(ReadOnlyMemory<byte> data);
}

public interface IRunTranscripts
{
    IRunTranscript Open(long runNumber, string team, string member);
}

/// <summary>The transcript store behind the launcher's seam.</summary>
public sealed class StoreTranscripts(TranscriptStore store) : IRunTranscripts
{
    public IRunTranscript Open(long runNumber, string team, string member) => new Writer(store.Open(runNumber, team, member));

    private sealed class Writer(TranscriptWriter writer) : IRunTranscript
    {
        private volatile bool _failed;

        // Called on a pump thread (blocking reads), so waiting here only paces that pump.
        public void Write(ReadOnlyMemory<byte> data)
        {
            if (_failed) return;
            try
            {
                writer.WriteAsync(data).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                _failed = true;
            }
        }

        public ValueTask DisposeAsync() => writer.DisposeAsync();
    }
}
