using System.Text.Json.Nodes;
using static Yawble.Core.Ui.Routes.RouteResults;

namespace Yawble.Core.Ui.Routes;

/// <summary>The model credentials: what is stored, entering and removing a key or token, and each agent CLI's mode.</summary>
internal sealed class CredentialRoutes(IModelCredentials credentials)
{
    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        routes.Read("credentials.status", (p, ct) => S(credentials.Status()));
        routes.Change("credentials.setClaudeSetupToken", (p, ct) => Then(() => credentials.SetClaudeSetupToken(p.Str("token"))));
        routes.Change("credentials.setAnthropicApiKey", (p, ct) => Then(() => credentials.SetAnthropicApiKey(p.Str("key"))));
        routes.Change("credentials.setXaiApiKey", (p, ct) => Then(() => credentials.SetXaiApiKey(p.Str("key"))));
        // Kept for a window from before Yawble Agent was Yawble Cloud only: always refused bad_params, nothing stored.
        routes.Change("credentials.setYawbleAgentKey", (p, ct) => Then(() => credentials.SetYawbleAgentKey(p.Str("baseUrl"), p.Str("key"))));
        routes.Change("credentials.remove", (p, ct) => Then(() => credentials.Remove(p.Str("which"))));
        routes.Change("credentials.setMode", (p, ct) => Then(() => credentials.SetMode(p.Str("cli"), p.Str("mode"))));
        // Yawble Agent's Yawble Cloud sign-in: the code and page to open; the core polls, the screens read credentials.status.
        routes.Change("credentials.startYawbleCloudSignIn", async (p, ct) => S(await credentials.StartYawbleCloudSignInAsync(ct)));
        routes.Change("credentials.cancelYawbleCloudSignIn", (p, ct) => Then(credentials.CancelYawbleCloudSignIn));
    }

    private JsonNode? Then(Action action)
    {
        action();
        return S(credentials.Status());
    }
}
