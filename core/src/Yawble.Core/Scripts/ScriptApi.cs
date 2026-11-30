using System.Text.Json.Nodes;
using Yawble.Core.Integrations;

namespace Yawble.Core.Scripts;

/// <summary>
/// What a script's web API call needs from the integrations. <see cref="IntegrationScriptApi"/> is the real one; tests fake it.
/// </summary>
public interface IScriptApi
{
    /// <summary><see cref="IntegrationService.CallForScriptAsync"/>: throws <see cref="ScriptApiRefusedException"/> when the call is not made.</summary>
    Task<ScriptApiResult> CallAsync(ScriptCaller caller, string integration, string action, JsonObject args, CancellationToken ct);
}

/// <summary>
/// <see cref="IScriptApi"/> over the app's <see cref="IntegrationService"/>. The service is made after the script runner in the app, so it
/// comes as a task: a call waits for it.
/// </summary>
public sealed class IntegrationScriptApi(Task<IntegrationService> service) : IScriptApi
{
    public IntegrationScriptApi(IntegrationService service) : this(Task.FromResult(service)) { }

    public async Task<ScriptApiResult> CallAsync(ScriptCaller caller, string integration, string action, JsonObject args, CancellationToken ct)
    {
        var svc = await service.WaitAsync(ct);
        return await svc.CallForScriptAsync(caller, integration, action, args, ct);
    }
}
