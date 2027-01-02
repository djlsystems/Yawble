using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Integrations;

/// <summary>
/// What the guided setup asks before anything from a team file runs: which file a name would start (<c>integrations.setupLook</c>), the check
/// that the approved program is still the one that starts (<c>expectPath</c>, <c>expect</c>), and what an entry here looks like
/// (<c>integrations.linkTarget</c>). Nothing in this file starts a program or writes a row.
/// </summary>
public sealed partial class IntegrationService
{
    /// <summary>The refusal of detect and mcpCheck when what would run is not what the person approved.</summary>
    public const string ProgramChangedCode = "program_changed";

    /// <summary>What a caller that is neither the window nor a cloud viewer reads for setupLook.</summary>
    public const string SetupLookRefusal = "Only the person can look up what a program's name would start on this computer";

    internal static RpcException ProgramChanged() =>
        new(ProgramChangedCode, "What would run now is not what you approved, so it was not run. Look at the program again and approve it");

    /// <summary>The program of a local MCP server as the person approved it: the file, and the command and arguments it came from.</summary>
    private sealed record McpProgram(string Path, string Command, IReadOnlyList<string> Args);

    /// <summary>The file that runs for a CLI, or null: the stored one (the one its calls run) while it exists, then the lookup. Used by detect and by setupLook.</summary>
    private string? CliFileOf(CliEntry entry)
    {
        var stored = Rows().FirstOrDefault(r => string.Equals(r.Name, entry.Name, StringComparison.OrdinalIgnoreCase))?.Path;
        return (stored is { Length: > 0 } && File.Exists(stored) ? stored : null) ?? CliRunner.Find(entry.Name);
    }

    /// <summary>
    /// integrations.setupLook { kind: "cli"|"mcp", command }: the file that would run, the folder it would start in (the core's own: neither detect nor
    /// an MCP server's start sets one) and the app's own install instructions. The window or a full viewer.
    /// </summary>
    private JsonNode SetupLook(JsonObject? p)
    {
        if (!RemoteAccess.Permits(Actor.Current))
            throw new RpcException("forbidden", Actor.Current is { Via: Actor.Cloud } ? RemoteAccess.ReadOnlyRefusal : SetupLookRefusal);
        var a = new RpcArgs(p);
        var kind = a.OneOf("kind", ["cli", "mcp"], "kind is cli or mcp");
        var command = a.Text("command");
        var path = kind == "cli" ? CliFileOf(AddableEntry(command)) : CliRunner.Find(command);
        var install = CliCatalog.InstallOf(command, CliLookupHost.ForThisComputer.Os);
        return new JsonObject
        {
            ["path"] = path, ["folder"] = Environment.CurrentDirectory,
            ["install"] = install is null ? null : new JsonObject { ["page"] = install.Page, ["command"] = install.Command },
        };
    }

    /// <summary>An optional text parameter: null when it is absent or null; another type is refused.</summary>
    private static string? OptTextStrict(JsonObject? p, string name) =>
        p?[name] is not { } node ? null
        : node is JsonValue v && v.TryGetValue<string>(out var s) ? s
        : throw new RpcException("bad_params", $"{name} is text");

    /// <summary>mcpCheck's <c>expect</c>: null when it is absent or null; anything but { path, command, args } of texts is refused.</summary>
    private static McpProgram? ExpectedProgram(JsonObject? p)
    {
        if (p?["expect"] is not { } node) return null;
        var bad = new RpcException("bad_params", "expect is { path, command, args }: two texts and a list of texts");
        if (node is not JsonObject o || OptTextStrict(o, "path") is not { } path || OptTextStrict(o, "command") is not { } command || o["args"] is not JsonArray list) throw bad;
        return new McpProgram(path, command, [.. list.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw bad)]);
    }

    /// <summary>
    /// Refuses unless the server would run exactly what was approved: a local one, with that command and those arguments, whose lookup finds that file.
    /// A remote server runs no program here, so it is never the one approved.
    /// </summary>
    private static void CheckProgram(McpServerRow s, McpProgram expect)
    {
        if (s.Transport != "stdio" || s.Command != expect.Command || !s.Args.SequenceEqual(expect.Args, StringComparer.Ordinal) || CliRunner.Find(s.Command) != expect.Path)
            throw ProgramChanged();
    }

    /// <summary>
    /// The tools of the approved program, which was checked (<see cref="CheckProgram"/>): the file checked is the file started. A client under this name
    /// that runs something else is stopped first; one that another call started from something else meanwhile is refused.
    /// </summary>
    private async Task<JsonArray> ListApprovedToolsAsync(McpServerRow s, McpProgram expect, CancellationToken ct)
    {
        bool Approved(IMcpClient c) => c is McpClient m && m.IsFor(expect.Path, expect.Command, expect.Args);
        if (_clients.TryGetValue(s.Name, out var old) && !Approved(old) && _clients.TryRemove(KeyValuePair.Create(s.Name, old))) await old.DisposeAsync();
        return Client(s) is McpClient client && Approved(client) ? await client.ListToolsAsync(expect.Path, ct) : throw ProgramChanged();
    }

    /// <summary>integrations.linkTarget { type, id }: an entry here in the words a candidate has; its service is the text <c>confirmedService</c> is compared with. Database only.</summary>
    private JsonNode LinkTargetLook(JsonObject? p)
    {
        var a = new RpcArgs(p);
        var type = a.OneOf("type", TeamLinks.Types, $"type is one of: {string.Join(", ", TeamLinks.Types)}");
        var id = a.Long("id");
        using var c = Db.OpenReadOnly(connectionString);
        var t = TeamLinkMatch.Target(type, id, TeamLinks.Candidates(c)) ?? throw new ArgumentException($"the {type} is not on this computer any more");
        return new JsonObject { ["id"] = t.Id, ["name"] = t.Name, ["service"] = t.Service.Line(), ["account"] = t.Account, ["works"] = t.Works };
    }
}
