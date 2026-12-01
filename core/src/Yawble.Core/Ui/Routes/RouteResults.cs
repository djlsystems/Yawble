using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Ipc;

namespace Yawble.Core.Ui.Routes;

/// <summary>How the routes shape their answers: a value in the wire's JSON, and { ok: true } for work that answers nothing.</summary>
internal static class RouteResults
{
    internal static JsonNode? S<T>(T value) => JsonSerializer.SerializeToNode(value, RpcDispatcher.Json);

    internal static JsonNode? Done(Action action)
    {
        action();
        return new JsonObject { ["ok"] = true };
    }

    internal static async Task<JsonNode?> Then(Task work)
    {
        await work;
        return new JsonObject { ["ok"] = true };
    }
}
