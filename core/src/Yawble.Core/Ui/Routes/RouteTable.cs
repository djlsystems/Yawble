using System.Text.Json.Nodes;
using Yawble.Core.Ipc;

namespace Yawble.Core.Ui.Routes;

/// <summary>What a route does to what the app keeps.</summary>
internal enum RouteKind
{
    /// <summary>Changes nothing.</summary>
    Read,

    /// <summary>Changes something.</summary>
    Change,

    /// <summary>Reads a setting, or sets it when the call carries the setting's value (<see cref="Route.SetKey"/>).</summary>
    ReadOrSet,
}

/// <summary>One method of the screens: its name, what it does, and what answers a call of it.</summary>
/// <param name="SetKey">For <see cref="RouteKind.ReadOrSet"/>, the argument that carries the value to set; otherwise null.</param>
internal sealed record Route(string Method, RouteKind Kind, string? SetKey, Func<RpcArgs, CancellationToken, Task<JsonNode?>> Handler);

/// <summary>
/// The routes by method name. An area adds each of its routes with the route's kind: <see cref="Read(string, Func{RpcArgs, CancellationToken, Task{JsonNode}})"/>,
/// <see cref="Change(string, Func{RpcArgs, CancellationToken, Task{JsonNode}})"/> or
/// <see cref="ReadOrSet(string, string, Func{RpcArgs, CancellationToken, Task{JsonNode}})"/>. A name is added once.
/// </summary>
internal sealed class RouteTable
{
    private readonly Dictionary<string, Route> _routes = new(StringComparer.Ordinal);

    public IReadOnlyCollection<Route> All => _routes.Values;

    /// <summary>The route of a method name; null when there is none.</summary>
    public Route? Find(string method) => _routes.GetValueOrDefault(method);

    public void Read(string method, Func<RpcArgs, CancellationToken, Task<JsonNode?>> handler) => Add(method, RouteKind.Read, null, handler);

    public void Read(string method, Func<RpcArgs, CancellationToken, JsonNode?> handler) => Add(method, RouteKind.Read, null, Now(handler));

    public void Change(string method, Func<RpcArgs, CancellationToken, Task<JsonNode?>> handler) => Add(method, RouteKind.Change, null, handler);

    public void Change(string method, Func<RpcArgs, CancellationToken, JsonNode?> handler) => Add(method, RouteKind.Change, null, Now(handler));

    public void ReadOrSet(string method, string setKey, Func<RpcArgs, CancellationToken, Task<JsonNode?>> handler) => Add(method, RouteKind.ReadOrSet, setKey, handler);

    public void ReadOrSet(string method, string setKey, Func<RpcArgs, CancellationToken, JsonNode?> handler) => Add(method, RouteKind.ReadOrSet, setKey, Now(handler));

    private void Add(string method, RouteKind kind, string? setKey, Func<RpcArgs, CancellationToken, Task<JsonNode?>> handler) =>
        _routes.Add(method, new Route(method, kind, setKey, handler));

    /// <summary>A handler that answers without waiting, as one that is awaited.</summary>
    private static Func<RpcArgs, CancellationToken, Task<JsonNode?>> Now(Func<RpcArgs, CancellationToken, JsonNode?> handler) =>
        (p, ct) => Task.FromResult(handler(p, ct));
}
