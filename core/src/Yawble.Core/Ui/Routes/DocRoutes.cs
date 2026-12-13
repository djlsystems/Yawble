using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using BacklogTypes = Yawble.Core.Board.BacklogTypes;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// A team's documents folder: listing, reading, writing, uploading, renaming and deleting, and moving a text document
/// to the backlog.
/// </summary>
internal sealed class DocRoutes(BusEngine engine) : BusRoutes(engine)
{
    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        routes.Read("docs.list", async (p, ct) => Docs().List(await TeamNameOf(p.Long("teamId"), ct), p.OptStr("path")));
        routes.Read("docs.read", async (p, ct) => Docs().Read(await TeamNameOf(p.Long("teamId"), ct), p.Str("path")));
        routes.Change("docs.write", async (p, ct) => Docs().Write(await TeamNameOf(p.Long("teamId"), ct), p.Str("path"), p.Str("text")));
        routes.Change("docs.upload", async (p, ct) => Docs().Upload(await TeamNameOf(p.Long("teamId"), ct), p.OptStr("path"), p.Str("name"), p.Str("base64"), p["replace"]?.GetValue<bool>() == true));
        routes.Change("docs.mkdir", async (p, ct) => Docs().MakeFolder(await TeamNameOf(p.Long("teamId"), ct), p.OptStr("path"), p.Str("name")));
        routes.Change("docs.rename", async (p, ct) => Docs().Rename(await TeamNameOf(p.Long("teamId"), ct), p.Str("path"), p.Str("name")));
        routes.Change("docs.delete", async (p, ct) => await DeleteDocAsync(p.Long("teamId"), p.Str("path"), ct));
        // { teamId, path, type }: a text document becomes a pending backlog item of that type (backlog.add's answer) and is
        // removed, all or nothing.
        routes.Change("docs.moveToBacklog", async (p, ct) => await MoveDocToBacklogAsync(p.Long("teamId"), p.Str("path"), ItemType(p["type"]), ct));
        routes.Read("docs.folder", async (p, ct) => new JsonObject { ["path"] = Docs().Root(await TeamNameOf(p.Long("teamId"), ct)) });
    }

    private Teams.TeamDocuments? _docs;

    private Teams.TeamDocuments Docs() =>
        _docs ??= bus.Repos is { } repos ? new Teams.TeamDocuments(repos) : throw new RpcException("unavailable", "team documents need the app's data folder");

    private async Task<JsonNode?> DeleteDocAsync(long teamId, string path, CancellationToken ct)
    {
        DeleteDoc(await TeamNameOf(teamId, ct), path);
        return new JsonObject { ["ok"] = true };
    }

    /// <summary>How docs.delete (and docs.moveToBacklog after its add) removes a document. Tests set a failing one.</summary>
    internal Action<string, string>? DeleteDocument { get; set; }

    private void DeleteDoc(string team, string path) => (DeleteDocument ?? Docs().Delete)(team, path);

    /// <summary>
    /// docs.moveToBacklog: reads the text document, adds it as a pending backlog item of the document's team through
    /// backlog.add (title: its first Markdown heading, else the file name without extension; body: the whole text; type:
    /// as given), then removes the document as docs.delete does. A missing or unknown type, a folder, a non-text or missing
    /// file is refused before anything changes; when the removal fails the item is taken back and the call fails with the reason.
    /// </summary>
    private async Task<JsonNode?> MoveDocToBacklogAsync(long teamId, string path, string type, CancellationToken ct)
    {
        var board = bus.Board ?? throw new RpcException("unavailable", "the backlog is not available in this core");
        var team = await TeamNameOf(teamId, ct);
        var doc = Docs().Read(team, path);
        var kind = doc["kind"]?.GetValue<string>();
        if (kind == "large")
            throw new RpcException("not_text", $"'{path}' is too large to become a backlog item (over {Teams.TeamDocuments.MaxInlineBytes / (1024 * 1024)} MB)");
        if (kind is not ("markdown" or "text") || doc["text"]?.GetValue<string>() is not { } text)
            throw new RpcException("not_text", $"'{path}' is not a text document; only a text document can become a backlog item");
        var name = doc["name"]?.GetValue<string>() ?? Path.GetFileName(path);
        var item = await board.DispatchAsync("backlog.add", new JsonObject { ["title"] = BacklogTitle(name, text), ["body"] = text, ["team"] = team, ["type"] = type }, ct) as JsonObject
            ?? throw new RpcException("failed", "the backlog item was not added");
        try
        {
            DeleteDoc(team, path);
        }
        catch (Exception e) when (e is Teams.DocumentsException or IOException or UnauthorizedAccessException)
        {
            if (item["id"] is JsonValue id && id.TryGetValue<long>(out var itemId)) board.TakeBackItem(itemId);
            throw new RpcException("io", $"'{path}' could not be removed, so it was not moved to the backlog: {e.Message}");
        }
        return item;
    }

    /// <summary>The item type given (text in any letter case), in its canonical spelling; missing, not text or unknown is refused.</summary>
    private static string ItemType(JsonNode? given) =>
        given is JsonValue v && v.TryGetValue<string>(out var s) && BacklogTypes.Canonical(s) is { } type
            ? type
            : throw new RpcException("bad_params", BacklogTypes.Refusal);

    /// <summary>A moved document's backlog title: its first Markdown heading's text (any level, outside code fences), else its file name without extension.</summary>
    internal static string BacklogTitle(string fileName, string text)
    {
        var fenced = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal)) { fenced = !fenced; continue; }
            if (fenced || line.Length - trimmed.Length > 3) continue;
            var m = System.Text.RegularExpressions.Regex.Match(trimmed, @"^#{1,6}(?:\s+(.*?))?(?:\s+#+)?\s*$");
            if (m.Success && m.Groups[1].Value.Trim() is { Length: > 0 } heading) return heading;
        }
        var stem = Path.GetFileNameWithoutExtension(fileName).Trim();
        return stem.Length > 0 ? stem : fileName.Trim();
    }
}
