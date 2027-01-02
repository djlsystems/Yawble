using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Policy;

namespace Yawble.Core.Agents;

/// <summary>
/// What the Agents dialog sees (agents.detect): the detection, with Grok's sign-in turned to not signed in while the
/// gateway's latest Grok request was refused as a credential problem. Only the window's view gets this: the
/// launcher keeps the plain detection, so a refusal never stops a run that could clear it once the person signs in again.
/// The same for GitHub Copilot while the stored token is one GitHub refused (<see cref="CopilotRefusedSignIn"/>):
/// signIn.reason "expired" and <see cref="CopilotSignInCheck.Expired"/> as the detail.
/// The shell reads it in the fields it already has: signIn.status ("not-signed-in") and signIn.detail (starting with
/// <see cref="SignInCatalog.GrokNotSignedIn"/>).
/// Yawble Agent's sign-in is its model source's status (<see cref="SignInCatalog.YawbleAgent"/>), read here from
/// <paramref name="yawbleAgent"/> at each detection: "signed-in" when this computer is linked to Yawble Cloud and signed in there.
/// </summary>
public sealed class GatewaySignInOverlay(ICliDetector inner, GrokSignInWatch? grok, Func<string, string?>? readFile = null,
    YawbleAgentModel? yawbleAgent = null) : ICliDetector
{
    private readonly Func<string, string?> _read = readFile ?? ReadFile;

    public async Task<IReadOnlyList<DetectedCli>> DetectAllAsync(CancellationToken ct) =>
        [.. (await inner.DetectAllAsync(ct)).Select(Apply)];

    public async Task<DetectedCli?> DetectOneAsync(string cliId, CancellationToken ct) =>
        await inner.DetectOneAsync(cliId, ct) is { } found ? Apply(found) : null;

    private DetectedCli Apply(DetectedCli cli)
    {
        if (yawbleAgent is not null && string.Equals(cli.CliId, AgentClis.YawbleAgent, StringComparison.OrdinalIgnoreCase))
            return cli with { SignIn = SignInCatalog.YawbleAgent(yawbleAgent) };
        if (string.Equals(cli.CliId, AgentClis.Copilot, StringComparison.OrdinalIgnoreCase)) return Copilot(cli);
        if (grok is null || !(string.Equals(cli.CliId, AgentClis.Grok, StringComparison.OrdinalIgnoreCase) || string.Equals(cli.CliId, AgentClis.GrokUnified, StringComparison.OrdinalIgnoreCase))) return cli;
        if (cli.SignIn is not { Status: SignInStatus.SignedIn } signIn || signIn.Files.FirstOrDefault() is not { } file) return cli;
        var refusal = grok.Current(GrokHome.Parse(_read(file.Path)));
        return refusal is null ? cli : cli with { SignIn = SignInCatalog.GrokRefused(signIn, refusal, unified: string.Equals(cli.CliId, AgentClis.GrokUnified, StringComparison.OrdinalIgnoreCase)) };
    }

    // The token is read only while a refusal is remembered, never asking the person. A Mac that needs permission is not
    // signed in as detected, so it keeps saying that.
    private static DetectedCli Copilot(DetectedCli cli)
    {
        var refused = CopilotRefusedSignIn.Current;
        if (!refused.Any || cli.SignIn is not { Status: SignInStatus.SignedIn } signIn) return cli;
        var where = signIn.Files.FirstOrDefault(f => f.Access == SignInAccess.HostStore)?.Path;
        return SignInCatalog.CopilotReader.Read(where).Token is { } stored && refused.StillHolds(stored)
            ? cli with { SignIn = signIn with { Status = SignInStatus.NotSignedIn, Detail = CopilotSignInCheck.Expired, Reason = GrokSignInReason.Expired } }
            : cli;
    }

    private static string? ReadFile(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
