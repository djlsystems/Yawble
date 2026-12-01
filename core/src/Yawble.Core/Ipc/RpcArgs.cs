using System.Globalization;
using System.Text.Json.Nodes;

namespace Yawble.Core.Ipc;

/// <summary>
/// How a handler's argument errors read: the error code and the sentences, each with {0} for the argument's name.
/// A handler whose callers know other words than the standard ones keeps its own instance.
/// </summary>
/// <param name="Code">The <see cref="RpcException.Code"/> of every argument error.</param>
/// <param name="Required">Said when a required text argument is absent.</param>
/// <param name="Number">Said when a required number is absent or is not a whole number.</param>
public sealed record ArgErrors(string Code = ArgErrors.BadParams, string Required = "{0} is required", string Number = "{0} must be a number")
{
    /// <summary>The code of an argument error.</summary>
    public const string BadParams = "bad_params";

    /// <summary>The standard words, under <see cref="BadParams"/>.</summary>
    public static ArgErrors Standard { get; } = new();

    /// <summary>
    /// The words of a tool an agent calls: the argument's name in quotes, and each error an
    /// <see cref="ArgumentException"/>, which a tool's host answers as the tool's error text.
    /// </summary>
    public static ArgErrors Tool { get; } = new(Required: "'{0}' is required", Number: "'{0}' must be a number") { AsArgument = true };

    /// <summary>Whether an argument error is an <see cref="ArgumentException"/>, which has no code, and not an <see cref="RpcException"/>.</summary>
    public bool AsArgument { get; init; }
}

/// <summary>
/// Reads one call's arguments by name and type. The arguments are a JSON object; null, or a node that is not an
/// object, reads as a call with no arguments.
/// <para>
/// An optional read (Opt..., <see cref="Flag"/>, the lists) answers null, false or an empty list when the argument is
/// absent, null, or of another type. A required read throws an <see cref="RpcException"/> then, with the code and
/// words of this reader's <see cref="ArgErrors"/>, or with <c>message</c> when the call gives one. A value that is of
/// the right type and still not acceptable (a number outside its range, a word outside its set, a list with an item
/// of another type) always throws. A reader whose errors are <see cref="ArgErrors.AsArgument"/> throws an
/// <see cref="ArgumentException"/> with the same words wherever this says RpcException.
/// </para>
/// <para>
/// A JSON object converts to a reader with the standard errors on its own, so a method that takes a reader is called
/// with the object.
/// </para>
/// </summary>
public readonly struct RpcArgs
{
    private readonly ArgErrors? _errors;

    public RpcArgs(JsonNode? args, ArgErrors? errors = null)
    {
        Object = args as JsonObject;
        _errors = errors;
    }

    public static implicit operator RpcArgs(JsonObject? args) => new(args);

    /// <summary>The arguments as they came; null when the call has none.</summary>
    public JsonObject? Object { get; }

    private ArgErrors Errors => _errors ?? ArgErrors.Standard;

    /// <summary>The argument as it came; null when it is absent or null.</summary>
    public JsonNode? this[string key] => Object?[key];

    /// <summary>Whether the argument is there with a value other than null.</summary>
    public bool Has(string key) => Object?[key] is not null;

    // ------------------------------------------------------------------ text

    /// <summary>A text argument exactly as it came (the empty text included).</summary>
    public string? OptStr(string key) => Object?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <inheritdoc cref="OptStr"/>
    public string Str(string key, string? message = null) => OptStr(key) ?? throw Missing(key, message);

    /// <summary>A text argument of at least one character, exactly as it came; the empty text counts as absent.</summary>
    public string? OptFilled(string key) => OptStr(key) is { Length: > 0 } s ? s : null;

    /// <inheritdoc cref="OptFilled"/>
    public string Filled(string key, string? message = null) => OptFilled(key) ?? throw Missing(key, message);

    /// <summary>
    /// A text argument that says something: text of spaces only counts as absent, and the spaces around it are cut
    /// unless <paramref name="trim"/> is false.
    /// </summary>
    public string? OptText(string key, bool trim = true) =>
        OptStr(key) is { } s && !string.IsNullOrWhiteSpace(s) ? (trim ? s.Trim() : s) : null;

    /// <inheritdoc cref="OptText"/>
    public string Text(string key, bool trim = true, string? message = null) => OptText(key, trim) ?? throw Missing(key, message);

    /// <summary>A text argument that is one of <paramref name="allowed"/> (compared exactly); any other text throws.</summary>
    public string? OptOneOf(string key, IReadOnlyCollection<string> allowed, string? message = null) =>
        OptStr(key) is not { } s ? null
        : allowed.Contains(s) ? s
        : throw Bad(message ?? $"{key} must be one of: {string.Join(", ", allowed)}");

    /// <inheritdoc cref="OptOneOf"/>
    public string OneOf(string key, IReadOnlyCollection<string> allowed, string? message = null) =>
        OptOneOf(key, allowed, message) ?? throw Missing(key, message);

    // ------------------------------------------------------------------ numbers

    /// <summary>
    /// A whole number argument (see <see cref="WholeNumber"/>). With <paramref name="fromText"/>, text that reads as a
    /// whole number counts too ("12").
    /// </summary>
    public long? OptLong(string key, bool fromText = false) =>
        Object?[key] is not JsonValue v ? null
        : WholeNumber(v, out var l) ? l
        : fromText && v.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out l) ? l
        : null;

    /// <inheritdoc cref="OptLong"/>
    public long Long(string key, bool fromText = false, string? message = null) =>
        OptLong(key, fromText) ?? throw Bad(message ?? string.Format(CultureInfo.InvariantCulture, Errors.Number, key));

    /// <summary>A whole number argument from <paramref name="min"/> to <paramref name="max"/>; a number outside them throws.</summary>
    public int? OptInt(string key, int min = int.MinValue, int max = int.MaxValue, string? message = null) =>
        OptLong(key) is not { } l ? null
        : l >= min && l <= max ? (int)l
        : throw Bad(message ?? string.Create(CultureInfo.InvariantCulture, $"{key} must be from {min} to {max}"));

    /// <inheritdoc cref="OptInt"/>
    public int Int(string key, int min = int.MinValue, int max = int.MaxValue, string? message = null) =>
        OptInt(key, min, max, message) ?? throw Bad(message ?? string.Format(CultureInfo.InvariantCulture, Errors.Number, key));

    /// <summary>
    /// A whole number, however the value was made: parsed from JSON (the window, the cloud) or built in memory by the
    /// core itself (a tool passes an int, which a JsonValue does not convert to long on its own). A number written
    /// with a fraction of zero counts (3.0); one with a fraction, or too large to be exact, does not.
    /// </summary>
    public static bool WholeNumber(JsonValue v, out long l)
    {
        if (v.TryGetValue(out l)) return true;
        if (v.TryGetValue<int>(out var i)) { l = i; return true; }
        if (v.TryGetValue<double>(out var d) && d == Math.Floor(d) && Math.Abs(d) < 9e15) { l = (long)d; return true; }
        l = 0;
        return false;
    }

    // ------------------------------------------------------------------ true or false

    /// <summary>
    /// A true-or-false argument. With <paramref name="fromText"/>, text that reads as one counts too ("true",
    /// "False", with or without spaces around it).
    /// </summary>
    public bool? OptBool(string key, bool fromText = false) =>
        Object?[key] is not JsonValue v ? null
        : v.TryGetValue<bool>(out var b) ? b
        : fromText && v.TryGetValue<string>(out var s) && bool.TryParse(s, out var t) ? t
        : null;

    /// <inheritdoc cref="OptBool"/>
    public bool Bool(string key, string? message = null, bool fromText = false) =>
        OptBool(key, fromText) ?? throw Bad(message ?? $"{key} must be true or false");

    /// <summary>Whether the argument is true (see <see cref="OptBool"/>); false when it is absent or anything else.</summary>
    public bool Flag(string key, bool fromText = false) => OptBool(key, fromText) == true;

    // ------------------------------------------------------------------ lists and objects

    /// <summary>A list of texts; empty when the argument is absent or not a list. An item that is not text throws.</summary>
    public List<string> Strings(string key, string? message = null)
    {
        var list = new List<string>();
        if (Object?[key] is not JsonArray a) return list;
        foreach (var n in a)
            list.Add(n is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw Bad(message ?? $"{key} must be a list of texts"));
        return list;
    }

    /// <summary>A list of whole numbers; empty when the argument is absent or not a list. An item that is not a whole number throws.</summary>
    public List<long> Longs(string key, string? message = null)
    {
        var list = new List<long>();
        if (Object?[key] is not JsonArray a) return list;
        foreach (var n in a)
            list.Add(n is JsonValue v && WholeNumber(v, out var l) ? l : throw Bad(message ?? $"{key} must be a list of numbers"));
        return list;
    }

    /// <summary>An object argument.</summary>
    public JsonObject? OptObj(string key) => Object?[key] as JsonObject;

    /// <inheritdoc cref="OptObj"/>
    public JsonObject Obj(string key, string? message = null) => OptObj(key) ?? throw Missing(key, message);

    /// <summary>A reader of an object argument, with this reader's errors; one with no arguments when it is absent.</summary>
    public RpcArgs Sub(string key) => new(OptObj(key), _errors);

    /// <summary>A reader for each object in a list argument, with this reader's errors; items that are not objects are left out.</summary>
    public IEnumerable<RpcArgs> Subs(string key)
    {
        var errors = _errors;
        return (Object?[key] as JsonArray ?? []).OfType<JsonObject>().Select(o => new RpcArgs(o, errors));
    }

    // ------------------------------------------------------------------ errors

    /// <summary>An argument error of this reader's kind (see <see cref="ArgErrors"/>), for a check the handler makes itself.</summary>
    public Exception Bad(string message) => Errors.AsArgument ? new ArgumentException(message) : new RpcException(Errors.Code, message);

    private Exception Missing(string key, string? message) =>
        Bad(message ?? string.Format(CultureInfo.InvariantCulture, Errors.Required, key));
}
