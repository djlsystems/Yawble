using System.Text.Json;
using Yawble.Core.Agents;
using Yawble.Core.Policy;

namespace Yawble.Core.Gateway;

/// <summary>
/// The model lists the agents fetched through the gateway, kept for the model pickers: a CLI with no listing command
/// (GitHub Copilot CLI asks <c>GET /models</c> at each start, and prints its list only in its interactive picker) is
/// listed from what its last run was answered. Only model ids are kept, never the reply itself; with a file, the latest
/// lists are written there (ids only) and read back at start, so a list outlives a restart.
/// </summary>
public sealed class ModelListsSeen(string? file = null)
{
    /// <summary>The largest reply read for a list (Copilot's is tens of KB).</summary>
    public const int MaxReplyBytes = 2 * 1024 * 1024;

    private readonly Lock _lock = new();
    private Dictionary<string, string[]>? _lists;

    /// <summary>Whether a reply to <paramref name="method"/> <paramref name="pathAndQuery"/> on <paramref name="vhost"/> is a model list kept here.</summary>
    public static bool IsListRequest(string vhost, string method, string pathAndQuery)
    {
        var path = pathAndQuery.Split('?', 2)[0];
        return method == "GET" && vhost == Vhosts.Copilot && path == "/models";
    }

    /// <summary>The ids in a list reply (decoded as its Content-Encoding says); nothing is kept when none could be read.</summary>
    public void Record(string vhost, byte[] reply, string? contentEncoding)
    {
        string text;
        try { text = Provenance.UsageMeter.Decode(reply, contentEncoding); }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException) { return; }
        Record(vhost, CopilotIds(text));
    }

    /// <summary>The ids a list offered, as the gateway read them (Grok's filtered list); nothing is kept when there are none.</summary>
    public void Record(string vhost, IReadOnlyList<string> ids)
    {
        ids = [.. ids.Where(AgentModels.IsValidModel).Distinct(StringComparer.Ordinal)];
        if (ids.Count == 0) return;
        lock (_lock)
        {
            var lists = Load();
            if (lists.TryGetValue(vhost, out var old) && old.SequenceEqual(ids)) return;
            lists[vhost] = [.. ids];
            Save(lists);
        }
    }

    /// <summary>
    /// The latest list <paramref name="cli"/>'s runs were answered, or null. Grok (1.0.x) picks its model from the
    /// grok.yawble.internal list; Grok (unified) is given its models in its config, so its list is not asked here.
    /// </summary>
    public IReadOnlyList<string>? For(AgentCli cli)
    {
        var vhost = cli switch { AgentCli.Copilot => Vhosts.Copilot, AgentCli.Grok => Vhosts.Grok, _ => null };
        if (vhost is null) return null;
        lock (_lock) return Load().TryGetValue(vhost, out var ids) ? ids : null;
    }

    /// <summary>
    /// Copilot's <c>/models</c> reply: <c>{"data": [{"id", "model_picker_enabled", "capabilities": {"type"}}]}</c>. The
    /// chat models its picker offers: a model marked <c>model_picker_enabled: false</c>, or of another type (embeddings),
    /// is left out. In the reply's order.
    /// </summary>
    public static IReadOnlyList<string> CopilotIds(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Array) return [];
            var ids = new List<string>();
            foreach (var m in root.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String) continue;
                if (m.TryGetProperty("model_picker_enabled", out var picker) && picker.ValueKind == JsonValueKind.False) continue;
                if (m.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Object
                    && caps.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() != "chat") continue;
                if (id.GetString() is { } s && AgentModels.IsValidModel(s) && !ids.Contains(s, StringComparer.Ordinal)) ids.Add(s);
            }
            return ids;
        }
        catch (JsonException) { return []; }
    }

    private Dictionary<string, string[]> Load()
    {
        if (_lists is not null) return _lists;
        _lists = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (file is null) return _lists;
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(file)) is { } read)
                foreach (var (vhost, ids) in read)
                    if (ids is not null) _lists[vhost] = [.. ids.Where(AgentModels.IsValidModel)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return _lists;
    }

    private void Save(Dictionary<string, string[]> lists)
    {
        if (file is null) return;
        try
        {
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(lists));
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
