using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Yawble.Core.Email;

/// <summary>One argument of a mailbox operation: its name, its type ("string", "boolean", "integer" or "date-time"), whether it must be given, and what it means.</summary>
public sealed record MailArgument(string Name, string Type, bool Required, string Description);

/// <summary>One operation on a mailbox: its name, whether it changes the mailbox (a read does not), and its arguments in order.</summary>
public sealed record MailOperation(string Name, bool Changes, IReadOnlyList<MailArgument> Arguments);

/// <summary>
/// The operations a mailbox integration has (pinned in docs/connections-and-integrations.md): list, get, search and
/// thread read; markRead, move and send change. There is no reply or delete. Each takes its arguments by name as a JSON
/// object and gives plain JSON: list gives { messages, cursorReset }, get, markRead and move give one message, search
/// and thread give a list of messages, send gives { sent, to, cc, subject, messageId }. send goes over the Connection's SMTP
/// under the team's send policy (<see cref="MailSend"/>); it is not run by <see cref="RunAsync"/>.
/// </summary>
public static partial class MailOperations
{
    public const string List = "list";
    public const string Get = "get";
    public const string Search = "search";
    public const string Thread = "thread";
    public const string MarkRead = "markRead";
    public const string Move = "move";
    public const string Send = "send";

    public const string Text = "string";
    public const string Bool = "boolean";
    public const string Whole = "integer";
    public const string Instant = "date-time";

    /// <summary>One text, or a list of texts (each one bare address or one full file path; a list in one text is refused later).</summary>
    public const string Texts = "string-list";

    public static readonly IReadOnlyList<MailOperation> All =
    [
        new(List, false,
        [
            new("folder", Text, true, "The folder, e.g. INBOX."),
            new("since", Instant, false, "ISO-8601. Without after (or when after no longer applies): a plain time filter, only messages received later than this (exclusive), the oldest first. Ignored while after applies."),
            new("unreadOnly", Bool, false, "Only unread messages."),
            new("max", Whole, false, "Return the first this many (at most 200); with after, the rest come on the next poll."),
            new("after", Text, false, "For polling: the id of a message from an earlier list of this folder; only messages that arrived after it, in arrival (UID) order. If the folder was renumbered (UIDVALIDITY changed) it no longer applies: cursorReset is true and the list is the since list, or empty without since."),
        ]),
        new(Get, false,
        [
            new("id", Text, true, "The message's id."),
            new("folder", Text, false, "Where to look (optional; the id is enough)."),
        ]),
        new(Search, false,
        [
            new("folder", Text, true, "The folder, e.g. INBOX."),
            new("query", Text, true, "Gmail: Gmail's search syntax. Otherwise: words anywhere in the message."),
        ]),
        new(Thread, false,
        [
            new("threadId", Text, true, "A message's threadId."),
        ]),
        new(MarkRead, true,
        [
            new("id", Text, true, "The message's id."),
            new("folder", Text, false, "Where to look (optional; the id is enough)."),
        ]),
        new(Move, true,
        [
            new("id", Text, true, "The message's id."),
            new("folder", Text, true, "The folder to move it to (Gmail: the label)."),
        ]),
        new(Send, true,
        [
            new("to", Texts, true, "One bare address (name@example.com) or a list of them. Each must be allowed by the team's send policy."),
            new("cc", Texts, false, "Copies: one bare address or a list; each allowed like to."),
            new("subject", Text, true, "One line, no line breaks."),
            new("text", Text, true, "The plain-text body."),
            new("html", Text, false, "An HTML body besides the text."),
            new("attach", Texts, false, "Full paths of files in the team's documents or a folder granted to the script or team, within the size cap."),
        ]),
    ];

    public static MailOperation? Find(string name) => All.FirstOrDefault(o => o.Name == name);

    /// <summary>
    /// The arguments against the operation: no other argument, the required ones there and not blank, each of its type
    /// (an optional one may be null). Throws <see cref="ArgumentException"/> naming the argument.
    /// </summary>
    public static void Check(MailOperation operation, JsonObject args)
    {
        foreach (var (key, _) in args)
            if (operation.Arguments.All(a => a.Name != key))
                throw new ArgumentException($"no argument '{Clip(key)}' (it takes {string.Join(", ", operation.Arguments.Select(a => a.Name))})");
        foreach (var a in operation.Arguments)
        {
            var value = args[a.Name];
            if (value is null)
            {
                if (a.Required) throw new ArgumentException($"'{a.Name}' is required");
                continue;
            }
            var kind = value.GetValueKind();
            switch (a.Type)
            {
                case Bool when kind is not (JsonValueKind.True or JsonValueKind.False):
                    throw new ArgumentException($"'{a.Name}' is not true or false");
                case Whole when kind != JsonValueKind.Number || !IsWhole(value):
                    throw new ArgumentException($"'{a.Name}' is not a whole number");
                case Text or Instant when kind != JsonValueKind.String:
                    throw new ArgumentException($"'{a.Name}' is not text");
                case Texts when kind == JsonValueKind.String:
                    break;
                case Texts when value is not JsonArray list || list.Any(i => i?.GetValueKind() != JsonValueKind.String):
                    throw new ArgumentException($"'{a.Name}' is not text or a list of texts");
                case Text when a.Required && value.GetValue<string>().Trim().Length == 0:
                    throw new ArgumentException($"'{a.Name}' is empty");
                case Instant:
                    InstantOf(args, a.Name);
                    break;
            }
        }
        if (WholeOf(args, "max") is < 0) throw new ArgumentException("max cannot be negative");
    }

    /// <summary>Runs the operation on a signed-in mailbox and gives its result as JSON. A bad argument throws <see cref="ArgumentException"/>, the server failing <see cref="MailException"/>.</summary>
    public static async Task<JsonNode?> RunAsync(EmailMailbox m, MailOperation operation, JsonObject a, CancellationToken ct) => operation.Name switch
    {
        List => (await m.ListAsync(TextOf(a, "folder")!, InstantOf(a, "since"), BoolOf(a, "unreadOnly") ?? false, WholeOf(a, "max"), TextOf(a, "after"), ct)).ToJson(),
        Get => (await m.GetAsync(TextOf(a, "id")!, TextOf(a, "folder"), ct)).ToJson(),
        Search => Many(await m.SearchAsync(TextOf(a, "folder")!, TextOf(a, "query")!, ct)),
        Thread => Many(await m.ThreadAsync(TextOf(a, "threadId")!, ct)),
        MarkRead => (await m.MarkReadAsync(TextOf(a, "id")!, TextOf(a, "folder"), ct)).ToJson(),
        Move => (await m.MoveAsync(TextOf(a, "id")!, TextOf(a, "folder")!, null, ct)).ToJson(),
        Send => throw new ArgumentException("send goes over SMTP under the team's send policy, not on the IMAP mailbox"),
        _ => throw new ArgumentException($"no operation '{Clip(operation.Name)}'"),
    };

    private static JsonArray Many(IReadOnlyList<EmailMessage> list) => new(list.Select(m => (JsonNode)m.ToJson()).ToArray());

    private static string? TextOf(JsonObject a, string key) => a[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool? BoolOf(JsonObject a, string key) => a[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    /// <summary>A number argument as a whole number (a fraction is cut off); null when it is not a number.</summary>
    public static int? WholeOf(JsonObject a, string key) =>
        a[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && decimal.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? (int)Math.Clamp(decimal.Truncate(d), int.MinValue, int.MaxValue) : null;

    private static bool IsWhole(JsonNode value) =>
        decimal.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d == decimal.Truncate(d);

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}[Tt ]\d{2}:\d{2}")]
    private static partial Regex InstantShape();

    /// <summary>A date-time argument: ISO-8601, read as UTC when it names no offset.</summary>
    private static DateTimeOffset? InstantOf(JsonObject a, string key)
    {
        if (TextOf(a, key) is not { } s) return null;
        return InstantShape().IsMatch(s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            ? at : throw new ArgumentException($"{key} '{Clip(s)}' is not a date-time");
    }

    private static string Clip(string s) => s.Length <= 60 ? s : s[..60] + "...";
}
