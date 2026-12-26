using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yawble.Core.Integrations;

namespace Yawble.Core.Teams;

/// <summary>
/// Cleans the parameter schemas of one API's actions for <c>setup.json</c>, so that no secret written into a spec leaves this computer:
/// <list type="bullet">
/// <item>a description or title keeps its words, and the part that looked like a secret is replaced as in every other text;</item>
/// <item>a default, example, const, enum or any other value that looks like a secret, or belongs to a parameter named like one, is left out whole;</item>
/// <item>what a call is built from (the parameters' names, where they go, which are required, the types and the nesting) is never changed. When a name
/// itself holds a secret there is no schema (null): the action is left out.</item>
/// </list>
/// A refresh of the API on the new computer reads the whole schema again. Texts are remembered, since the actions of an API repeat them.
/// </summary>
internal sealed partial class TeamLinkSchema
{
    private static readonly HashSet<string> SchemaMaps = new(StringComparer.Ordinal) { "properties", "patternProperties", "$defs", "definitions", "dependentSchemas" };

    private static readonly HashSet<string> Schemas = new(StringComparer.Ordinal)
    {
        "items", "additionalProperties", "additionalItems", "not", "contains", "propertyNames", "if", "then", "else", "unevaluatedItems", "unevaluatedProperties", "contentSchema",
        "allOf", "anyOf", "oneOf", "prefixItems",
    };

    private static readonly HashSet<string> Texts = new(StringComparer.Ordinal) { "description", "title", "summary", "$comment" };

    // What a call is built from: kept as it is, or the action is not carried.
    private static readonly HashSet<string> Structure = new(StringComparer.Ordinal) { "type", "x-in", "x-name", "x-body", "required", "dependentRequired" };

    // They describe the shape of a value and hold none, so a parameter named like a secret keeps them.
    private static readonly HashSet<string> Constraints = new(StringComparer.Ordinal)
    {
        "format", "pattern", "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "minLength", "maxLength", "minItems", "maxItems", "minProperties", "maxProperties",
        "contentEncoding", "contentMediaType", "collectionFormat", "style", "xml", "discriminator", "externalDocs",
    };

    private static readonly HashSet<string> HookWords = new(StringComparer.OrdinalIgnoreCase) { "webhook", "webhooks", "hook", "hooks", "incoming" };

    [GeneratedRegex(@"[/?&=#;,()\s{}""'<>]+")]
    private static partial Regex WordBreak();

    [GeneratedRegex(@"[-_.~+:]+")]
    private static partial Regex PieceBreak();

    [GeneratedRegex("[0-9]+")]
    private static partial Regex DigitRun();

    [GeneratedRegex("[0-9][a-z]")]
    private static partial Regex DigitThenLower();

    [GeneratedRegex(@"^([0-9A-Fa-f]{32,}|[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}|[A-Za-z]*[0-9]{5,}:[A-Za-z0-9_\-]{10,})$")]
    private static partial Regex HexUuidOrBotToken();

    [GeneratedRegex("^[TBUW](?=.*[0-9])[A-Z0-9]{8,12}$")]
    private static partial Regex ChatId();

    private readonly Dictionary<string, string> _texts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _names = new(StringComparer.Ordinal);
    private bool _nameHeld;

    /// <summary>The cleaned schema; null when a name in it holds a secret. <paramref name="changed"/>: something was replaced or left out.</summary>
    public JsonObject? Params(JsonObject schema, out bool changed)
    {
        _nameHeld = false;
        changed = false;
        var clean = Schema(schema, false, ref changed);
        return _nameHeld ? null : clean;
    }

    // ------------------------------------------------------------------ the walk

    /// <param name="secret">The parameter, or one it is a part of, is named like a secret.</param>
    private JsonObject Schema(JsonObject schema, bool secret, ref bool changed)
    {
        secret = secret || (schema["x-name"] is JsonValue w && w.TryGetValue<string>(out var wire) && TeamLinkClean.SecretName(wire));
        var o = new JsonObject();
        foreach (var (key, value) in schema)
        {
            if (SchemaMaps.Contains(key) && value is JsonObject map)
            {
                var copy = new JsonObject();
                foreach (var (name, inner) in map)
                {
                    if (NameHoldsSecret(name)) _nameHeld = true;
                    if (Part(inner, secret || TeamLinkClean.SecretName(name), ref changed, out var part)) copy[name] = part;
                }
                o[key] = copy;
            }
            else if (Schemas.Contains(key) && value is JsonObject or JsonArray)
            {
                if (Part(value, secret, ref changed, out var part)) o[key] = part;
            }
            else if (Texts.Contains(key) && value is JsonValue t && t.TryGetValue<string>(out var text))
            {
                var clean = Text(text);
                changed |= clean != text;
                o[key] = clean;
            }
            else if (Structure.Contains(key))
            {
                if (Strings(value).Any(NameHoldsSecret)) _nameHeld = true;
                o[key] = value?.DeepClone();
            }
            else if (Holds(value, secret && !Constraints.Contains(key) && !IsChoice(key, value))) changed = true;
            else
            {
                if (NameHoldsSecret(key)) { changed = true; continue; }
                o[key] = value?.DeepClone();
            }
        }
        return o;
    }

    /// <summary>A schema, a list of them, or what stands where one belongs (true, or nothing); false: it held a secret and is left out.</summary>
    private bool Part(JsonNode? node, bool secret, ref bool changed, out JsonNode? part)
    {
        part = null;
        switch (node)
        {
            case JsonObject o:
                part = Schema(o, secret, ref changed);
                return true;
            case JsonArray a:
                var list = new JsonArray();
                foreach (var n in a)
                    if (Part(n, secret, ref changed, out var one)) list.Add(one);
                part = list;
                return true;
            default:
                if (Holds(node, secret)) { changed = true; return false; }
                part = node?.DeepClone();
                return true;
        }
    }

    /// <summary>An enum of several values is what may be chosen, also for a parameter called "sortKey"; one of a single value is a value.</summary>
    private static bool IsChoice(string key, JsonNode? value) => key == "enum" && value is JsonArray { Count: > 1 };

    private static IEnumerable<string> Strings(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => [s],
        JsonArray a => a.SelectMany(Strings),
        JsonObject o => o.SelectMany(p => Strings(p.Value).Prepend(p.Key)),
        _ => [],
    };

    /// <summary>Whether a value, at any depth, looks like a secret or stands under a name of one (<paramref name="secret"/>, or a key in the value).</summary>
    private bool Holds(JsonNode? node, bool secret) => node switch
    {
        JsonObject o => o.Any(p => NameHoldsSecret(p.Key) || Holds(p.Value, secret || TeamLinkClean.SecretName(p.Key))),
        JsonArray a => a.Any(n => Holds(n, secret)),
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length > 0 && (secret || LooksSecret(s)),
        JsonValue v => secret && v.GetValueKind() == System.Text.Json.JsonValueKind.Number,
        _ => false,
    };

    // ------------------------------------------------------------------ texts, values and names

    /// <summary>The text with each part that looked like a secret replaced; a text without one stays exactly as it was.</summary>
    private string Text(string text)
    {
        if (_texts.TryGetValue(text, out var known)) return known;
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var clean = TeamLinkClean.Text(text, hidden, "label");
        if (hidden.Count == 0) clean = text;
        foreach (var word in WordBreak().Split(clean).Where(w => w.Length > 0 && SecretWord(w.Trim('.', ':'))).Distinct(StringComparer.Ordinal).ToList())
            clean = clean.Replace(word, TeamLinkClean.Hidden, StringComparison.Ordinal);
        return _texts[text] = clean;
    }

    private bool LooksSecret(string value)
    {
        if (_values.TryGetValue(value, out var known)) return known;
        return _values[value] = TeamLinkClean.TokenLike(value) || Text(value) != value || NameHoldsSecret(value);
    }

    /// <summary>
    /// Whether an action's id or route, or the name of a parameter, holds a secret. Stricter about what a secret is than the cleaning of a text: a long id
    /// made of words ("ListAccountsByAccountId") or a dated version is none, since an action whose name is taken for one is lost.
    /// </summary>
    public bool NameHoldsSecret(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (_names.TryGetValue(name, out var known)) return known;
        return _names[name] = Check(name);
    }

    private static bool Check(string name)
    {
        string plain;
        try { plain = Uri.UnescapeDataString(name); }
        catch (UriFormatException) { plain = name; }
        if (CliRunner.Redact(name) != name || CliRunner.Redact(plain) != plain) return true;
        if (WordBreak().Split(plain).Any(SecretWord)) return true;

        var query = plain.IndexOf('?');
        if (query >= 0)
            foreach (var pair in plain[(query + 1)..].Split('&', ';'))
                if (pair.IndexOf('=') is var eq and > 0 && eq + 1 < pair.Length && pair[eq + 1] != '{' && TeamLinkClean.SecretName(pair[..eq])) return true;

        // Right after a word such as "token", and anywhere after "hooks", a shorter piece counts too; a "{parameter}" never does.
        bool hook = false, after = false;
        foreach (var segment in (query >= 0 ? plain[..query] : plain).Split('/').Skip(1))
        {
            if (hook && ChatId().IsMatch(segment)) return true;
            if ((hook || after) && segment.Length >= 8 && segment.All(char.IsAsciiLetterOrDigit) && DigitRun().Count(segment) >= 2) return true;
            hook |= HookWords.Contains(segment);
            after = !segment.Contains('{') && TeamLinkClean.SecretName(segment);
        }
        return false;
    }

    /// <summary>A word that is a key or token by its shape alone: hex, a UUID, a bot token, or a long run in which digits stand between the letters.</summary>
    private static bool SecretWord(string word)
    {
        if (word.Length < 16) return false;
        if (HexUuidOrBotToken().IsMatch(word)) return true;
        foreach (var piece in PieceBreak().Split(word))
        {
            if (piece.Length < 16) continue;
            // In an id made of words a digit ends a word ("V1Users2Fa"), so it takes one more of them there.
            var words = piece.Any(char.IsLower) && piece.Any(char.IsUpper) && !DigitThenLower().IsMatch(piece);
            if (DigitRun().Count(piece) >= (words ? 4 : 3)) return true;
        }
        return word.Length >= 32 && word.Any(char.IsLower) && word.Any(char.IsUpper) && DigitRun().Count(word) >= 6;
    }
}
