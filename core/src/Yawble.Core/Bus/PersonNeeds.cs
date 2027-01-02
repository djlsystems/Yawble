using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Yawble.Core.Bus;

/// <summary>One line of the Manager's list of what a deliverable will need from the person, as stored.</summary>
/// <param name="Cards">The cards held until it is answered.</param>
/// <param name="Request">The waiting request it became ("host:97", "tool:3", "folder:2", "ask:12"); null while it is only expected.</param>
/// <param name="Done">Settled without a request.</param>
public sealed record PersonNeedLine(string Key, string Kind, string What, string? When, IReadOnlyList<long> Cards, string? Request, bool Done);

/// <summary>
/// One request, question or blocked report as the list reads it. <paramref name="AskKind"/> is question, approval, network,
/// tool, folder or blocked; <paramref name="AskId"/> is the row's id (a question's message number, a blocked report's
/// deliverable).
/// </summary>
/// <param name="Deliverable">0: of no deliverable.</param>
/// <param name="State">waiting, allowed or declined.</param>
/// <param name="LineKind">The line's kind, when no line of the Manager's names it.</param>
public sealed record PersonAsk(string AskKind, long AskId, long Deliverable, string State, DateTimeOffset? Since, string LineKind, string What)
{
    /// <summary>The id a line's <c>request</c> (and blocked's <c>requests</c>) names it by; null for a question or a blocked report.</summary>
    public string? Request => PersonNeedRules.RequestForm(AskKind, AskId);
}

/// <summary>A line with its state, as the person and the Manager see it. <paramref name="Ask"/> is set while it waits.</summary>
/// <param name="Listed">The Manager's line; false: added because something waits that no line names.</param>
public sealed record PersonNeedShown(string? Key, string Kind, string What, string? When, string State, PersonAsk? Ask, DateTimeOffset? Since,
    IReadOnlyList<long> Cards, string? Request, bool Listed);

/// <summary>The limits of the list, and the state of a line: worked out from the requests, never claimed by the Manager.</summary>
public static partial class PersonNeedRules
{
    public const int MaxLines = 20, MaxKey = 40, MaxWhat = 160, MaxWhen = 80, MaxCards = 20;

    public const string Waiting = "waiting", Allowed = "allowed", Declined = "declined", Done = "done", Expected = "expected";

    public static readonly IReadOnlyList<string> Kinds = ["program", "cloud", "host", "folder", "tool", "sign-in", "merge", "decision", "other"];

    private static readonly IReadOnlyList<string> Fields = ["key", "kind", "what", "when", "cards", "request", "done"];

    [GeneratedRegex(@"^[a-z0-9-]{1,40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    private static readonly char[] LineBreaks = ['\r', '\n', '\v', '\f', '\u0085', '\u2028', '\u2029'];

    /// <summary>The request id of a request's row; null for the kinds no line can name.</summary>
    public static string? RequestForm(string askKind, long id) => askKind switch
    {
        "network" => $"host:{id}",
        "tool" => $"tool:{id}",
        "folder" => $"folder:{id}",
        "approval" => $"ask:{id}",
        _ => null,
    };

    /// <summary>A request id ("host:97", "network:97", "tool:3", "folder:2", "ask:12") as its ask kind and row id; null when it is none.</summary>
    public static (string AskKind, long Id)? ReadRequest(string text)
    {
        var colon = text.IndexOf(':');
        if (colon < 0 || !long.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return null;
        var kind = text[..colon].ToLowerInvariant() switch
        {
            "host" or "network" => "network",
            "tool" => "tool",
            "folder" => "folder",
            "ask" => "approval",
            _ => null,
        };
        return kind is null ? null : (kind, id);
    }

    /// <summary>
    /// The lines a set call gave, checked. Anything wrong is refused with its reason and never cut, so nothing is stored.
    /// <paramref name="card"/> turns a card argument into a card id of this deliverable, refusing any other.
    /// </summary>
    public static IReadOnlyList<PersonNeedLine> Read(JsonNode? lines, Func<JsonNode?, string, long> card)
    {
        if (lines is not JsonArray array) throw Bad("lines is the whole list, a JSON array ([] when nothing is needed from the person)");
        if (array.Count > MaxLines) throw Bad($"at most {MaxLines} lines, not {array.Count}");
        var read = new List<PersonNeedLine>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var requests = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array)
        {
            var at = $"line {read.Count + 1}";
            if (item is not JsonObject o) throw Bad($"{at} must be an object with key, kind and what");
            if (o.Select(kv => kv.Key).FirstOrDefault(k => !Fields.Contains(k)) is { } unknown)
                throw Bad($"{at} has '{unknown}', which is no field of a line: {string.Join(", ", Fields)}");
            var key = Text(o, "key", at) ?? throw Bad($"{at} needs a key");
            if (!KeyPattern().IsMatch(key)) throw Bad($"{at}: key is 1 to {MaxKey} of a-z, 0-9 and '-'");
            if (!keys.Add(key)) throw Bad($"two lines have the key '{key}'");
            at = $"line '{key}'";
            var kind = Text(o, "kind", at) ?? throw Bad($"{at} needs a kind");
            if (!Kinds.Contains(kind)) throw Bad($"{at}: kind is one of {string.Join(", ", Kinds)}");
            var what = OneLine(o, "what", at, MaxWhat) ?? throw Bad($"{at} needs what: one line in plain words for the person");
            var when = OneLine(o, "when", at, MaxWhen);
            var cards = new List<long>();
            if (o["cards"] is { } given)
            {
                if (given is not JsonArray ids) throw Bad($"{at}: cards is a list of card ids");
                if (ids.Count > MaxCards) throw Bad($"{at}: at most {MaxCards} cards, not {ids.Count}");
                foreach (var n in ids)
                {
                    var id = card(n, at);
                    if (!cards.Contains(id)) cards.Add(id);
                }
            }
            string? request = null;
            if (Text(o, "request", at) is { } asked)
            {
                var (askKind, id) = ReadRequest(asked.Trim()) ?? throw Bad($"{at}: request is a request's id, like host:97, tool:3, folder:2 or ask:12");
                request = RequestForm(askKind, id)!;
                if (!requests.Add(request)) throw Bad($"{at}: {request} is already named by another line");
            }
            var done = o["done"] switch
            {
                null => false,
                JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False => v.GetValueKind() == JsonValueKind.True,
                _ => throw Bad($"{at}: done is true or false"),
            };
            read.Add(new PersonNeedLine(key, kind, what, when, cards, request, done));
        }
        return read;
    }

    /// <summary>A text field; null when unset (absent or null).</summary>
    private static string? Text(JsonObject o, string name, string at) => o[name] switch
    {
        null => null,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => throw Bad($"{at}: {name} must be text"),
    };

    private static string? OneLine(JsonObject o, string name, string at, int max)
    {
        if (Text(o, name, at) is not { } raw) return null;
        var text = raw.Trim();
        if (text.Length == 0) throw Bad($"{at}: {name} is blank");
        if (text.IndexOfAny(LineBreaks) >= 0) throw Bad($"{at}: {name} is one line, with no line break");
        if (text.Length > max) throw Bad($"{at}: {name} is at most {max} characters, not {text.Length}");
        return text;
    }

    private static BusRefusal Bad(string why) => new("bad_params", why + ". Nothing was stored.");

    public static string Write(IReadOnlyList<PersonNeedLine> lines) => new JsonArray([.. lines.Select(l => (JsonNode)new JsonObject
    {
        ["key"] = l.Key,
        ["kind"] = l.Kind,
        ["what"] = l.What,
        ["when"] = l.When,
        ["cards"] = new JsonArray([.. l.Cards.Select(c => (JsonNode)JsonValue.Create(c))]),
        ["request"] = l.Request,
        ["done"] = l.Done,
    })]).ToJsonString();

    public static IReadOnlyList<PersonNeedLine> Stored(string json) => [.. JsonNode.Parse(json)!.AsArray().OfType<JsonObject>().Select(o => new PersonNeedLine(
        o["key"]!.GetValue<string>(), o["kind"]!.GetValue<string>(), o["what"]!.GetValue<string>(), o["when"]?.GetValue<string>(),
        [.. o["cards"]!.AsArray().Select(c => c!.GetValue<long>())], o["request"]?.GetValue<string>(), o["done"]!.GetValue<bool>()))];

    /// <summary>
    /// The Manager's lines with their states, then a line for every waiting ask none of them names: waiting first (oldest
    /// first), then expected, then answered. A line added here has no key yet (the caller makes it from the shown id).
    /// <paramref name="find"/> reads the request a line names, waiting or answered; null: there is none (it is gone).
    /// </summary>
    public static IReadOnlyList<PersonNeedShown> Merge(IReadOnlyList<PersonNeedLine> lines, IReadOnlyList<PersonAsk> waiting, Func<string, PersonAsk?> find)
    {
        var shown = new List<PersonNeedShown>();
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            PersonAsk? ask = null;
            if (line.Request is { } request)
            {
                named.Add(request);
                ask = find(request);
            }
            // A named request that is gone is declined, like one that went stale.
            var state = line.Request is not null ? ask?.State ?? Declined : line.Done ? Done : Expected;
            shown.Add(new(line.Key, line.Kind, line.What, line.When, state, state == Waiting ? ask : null, ask?.Since, line.Cards, line.Request, Listed: true));
        }
        foreach (var ask in waiting.Where(a => a.Request is not { } r || !named.Contains(r)))
            shown.Add(new(null, ask.LineKind, ask.What, null, Waiting, ask, ask.Since, [], ask.Request, Listed: false));
        return [.. shown.OrderBy(l => l.State switch { Waiting => 0, Expected => 1, _ => 2 })
            .ThenBy(l => l.State == Waiting ? l.Since ?? DateTimeOffset.MaxValue : DateTimeOffset.MinValue)];
    }

    /// <summary>A text as one line of at most <see cref="MaxWhat"/> characters, for a line the core adds (the request itself is shown whole where it is answered).</summary>
    public static string Short(string text)
    {
        var line = text.Trim();
        var end = line.IndexOfAny(LineBreaks);
        if (end >= 0) line = line[..end].TrimEnd();
        return line.Length <= MaxWhat ? line : line[..(MaxWhat - 1)] + "…";
    }
}
