using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Storage;

namespace Yawble.Core.Integrations;

/// <summary>
/// The setup note of a Connection or an integration (0120): a line, at most <see cref="MaxSetupNote"/> characters, about how to set it up.
/// It goes into a team file next to the description (cleaned there of anything that looks like a secret), so it is for the person who
/// imports the team, not for a secret. RPC: integrations.setupNote {type, id, note} -> {ok: true}; '' clears it.
/// </summary>
public sealed partial class IntegrationService
{
    public const int MaxSetupNote = 500;

    /// <summary>The table of each sort the note is kept in.</summary>
    private static string? SetupNoteTable(string? type) => type switch
    {
        "connection" => "connections",
        "cli" => "integrations",
        "mcp" => "mcp_servers",
        "api" or "website" => "apis",
        "email" => "email_integrations",
        _ => null,
    };

    /// <summary>The note a row has ('' when none); the lists the dialogs read carry it as <c>setupNote</c>.</summary>
    private string SetupNoteOf(string table, long id)
    {
        using var c = Open();
        return c.Query($"SELECT setup_note FROM {table} WHERE id = $i;", r => r.GetString(0), ("$i", id)).FirstOrDefault() ?? "";
    }

    private JsonNode SetupNoteSet(JsonObject? p)
    {
        var type = OptStr(p, "type");
        var table = SetupNoteTable(type) ?? throw new ArgumentException("type is connection, cli, mcp, api, website or email");
        var id = OptLong(p, "id") ?? throw new RpcException("bad_params", "which one (id)?");
        var note = p?["note"] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : p?["note"] is null ? "" : throw new ArgumentException("the note is text");
        if (note.Length > MaxSetupNote) throw new ArgumentException($"the note is too long ({MaxSetupNote} characters at most)");
        using var c = Open();
        // an api and a website share a table: the type must be the row's own
        var kindOk = type switch
        {
            "api" => " AND kind = 'http'",
            "website" => " AND kind = 'website'",
            _ => "",
        };
        var changed = c.Exec($"UPDATE {table} SET setup_note = $n WHERE id = $i{kindOk};", ("$n", note), ("$i", id));
        if (changed == 0) throw new ArgumentException($"no {type} with that id");
        return new JsonObject { ["ok"] = true };
    }
}
