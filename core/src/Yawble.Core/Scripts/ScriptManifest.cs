using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Yawble.Core.Scripts;

/// <summary>Something wrong with a script that the person can fix, with where it is when that is known (line from 1).</summary>
public sealed class ScriptProblem(string message, string? file = null, int? line = null) : Exception(message)
{
    public string? File { get; } = file;
    public int? Line { get; } = line;
}

/// <summary>A setting a script declares: the person sets its value on the script; <c>settings.&lt;name&gt;</c> reads it.</summary>
public sealed record ScriptSetting(string Name, string Type, string Label, JsonNode? Default)
{
    public static readonly IReadOnlyList<string> Types = ["string", "int", "float", "bool"];
}

/// <summary>
/// <c>script.json</c>: what a script says about itself. The app reads it from the saved version; a run cannot change it.
/// </summary>
/// <param name="Main">The file Node.js runs (default main.js).</param>
/// <param name="Triggers">What may start it: every, cron, once, folder, event, tell, agent (default: all).</param>
/// <param name="Input">One line on the input an agent's call should give.</param>
/// <param name="Integrations">The team's integrations it calls, by their real names.</param>
public sealed partial record ScriptManifest(string Name, string Description, string Main, IReadOnlyList<string> Triggers, string Input,
    IReadOnlyList<ScriptSetting> Settings, IReadOnlyList<string> Integrations)
{
    public const string File = "script.json";
    public const string DefaultMain = "main.js";
    public static readonly IReadOnlyList<string> TriggerKinds = ["every", "cron", "once", "folder", "event", "tell", "agent"];

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex SettingName();

    public static ScriptManifest New(string name, string description) => new(name, description, DefaultMain, TriggerKinds, "", [], []);

    /// <summary>Reads script.json; throws <see cref="ScriptProblem"/> naming what is wrong.</summary>
    public static ScriptManifest Parse(string json)
    {
        JsonObject o;
        try
        {
            o = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                ?? throw new ScriptProblem("script.json must be an object", File);
        }
        catch (JsonException e)
        {
            throw new ScriptProblem("script.json is not valid JSON: " + e.Message, File, e.LineNumber is { } l ? (int)l + 1 : null);
        }
        var name = Text(o, "name") is { Length: > 0 } n ? n : throw new ScriptProblem("script.json needs a name", File);
        var main = Text(o, "main") is { Length: > 0 } m ? m : DefaultMain;
        if (!main.EndsWith(".js", StringComparison.OrdinalIgnoreCase) && !main.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase))
            throw new ScriptProblem($"main must be a .js file, not '{main}'", File);
        var triggers = Strings(o, "triggers") ?? TriggerKinds;
        if (triggers.FirstOrDefault(t => !TriggerKinds.Contains(t)) is { } unknown)
            throw new ScriptProblem($"'{unknown}' is not a trigger kind ({string.Join(", ", TriggerKinds)})", File);
        var settings = new List<ScriptSetting>();
        if (o["settings"] is { } declared)
        {
            if (declared is not JsonArray list) throw new ScriptProblem("settings must be a list", File);
            foreach (var item in list)
            {
                if (item is not JsonObject s) throw new ScriptProblem("each setting must be an object", File);
                var settingName = Text(s, "name") ?? "";
                if (!SettingName().IsMatch(settingName)) throw new ScriptProblem($"a setting's name must be letters, digits and _ ('{settingName}')", File);
                if (settings.Any(x => x.Name == settingName)) throw new ScriptProblem($"the setting '{settingName}' is declared twice", File);
                var type = Text(s, "type") ?? "string";
                if (!ScriptSetting.Types.Contains(type)) throw new ScriptProblem($"the setting '{settingName}' has the type '{type}'; use string, int, float or bool", File);
                var value = s["default"]?.DeepClone();
                if (value is not null && !Fits(type, value)) throw new ScriptProblem($"the default of the setting '{settingName}' is not a {type}", File);
                settings.Add(new ScriptSetting(settingName, type, Text(s, "label") ?? settingName, value));
            }
        }
        return new ScriptManifest(name, Text(o, "description") ?? "", main, triggers, Text(o, "input") ?? "", settings, Strings(o, "integrations") ?? []);
    }

    public string ToJson()
    {
        var o = new JsonObject { ["name"] = Name, ["description"] = Description, ["main"] = Main };
        o["triggers"] = new JsonArray([.. Triggers.Select(t => (JsonNode?)JsonValue.Create(t))]);
        if (Input.Length > 0) o["input"] = Input;
        o["settings"] = new JsonArray([.. Settings.Select(s =>
        {
            var item = new JsonObject { ["name"] = s.Name, ["type"] = s.Type, ["label"] = s.Label };
            if (s.Default is not null) item["default"] = s.Default.DeepClone();
            return (JsonNode?)item;
        })]);
        o["integrations"] = new JsonArray([.. Integrations.Select(t => (JsonNode?)JsonValue.Create(t))]);
        return o.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n";
    }

    /// <summary>The setting values a run gets: each declared setting's stored value when it fits its type, else its default.</summary>
    public JsonObject Effective(JsonObject stored)
    {
        var values = new JsonObject();
        foreach (var s in Settings)
            values[s.Name] = stored[s.Name] is { } v && Fits(s.Type, v) ? v.DeepClone() : s.Default?.DeepClone();
        return values;
    }

    public static bool Fits(string type, JsonNode value) => value is JsonValue v && type switch
    {
        "string" => v.GetValueKind() == JsonValueKind.String,
        "bool" => v.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "int" => v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<long>(out _),
        "float" => v.GetValueKind() == JsonValueKind.Number,
        _ => false,
    };

    private static string? Text(JsonObject o, string key) =>
        o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>().Trim() : null;

    private static IReadOnlyList<string>? Strings(JsonObject o, string key)
    {
        if (o[key] is null) return null;
        if (o[key] is not JsonArray list || list.Any(i => i is not JsonValue v || v.GetValueKind() != JsonValueKind.String))
            throw new ScriptProblem($"{key} must be a list of names", File);
        return [.. list.Select(i => i!.GetValue<string>().Trim()).Where(s => s.Length > 0).Distinct()];
    }
}
