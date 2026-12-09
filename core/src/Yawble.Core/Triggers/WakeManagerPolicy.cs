using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;

namespace Yawble.Core.Triggers;

/// <summary>
/// Whether a trigger's runs wake the Manager when they end (triggers.wake_manager):
/// <c>always</c>; <c>onHandbackOrFailure</c> (the default for a new trigger); <c>never</c>. A trigger saved before the
/// choice existed keeps <c>always</c>.
///
/// The fire's instruction carries the choice as <c>wakeManager</c> (only when it is not <c>always</c>), and the run's
/// <c>agent.completed</c> or <c>agent.failed</c> row carries it on, so the pump can pass over the Manager:
/// a <c>completed</c> row under <c>onHandbackOrFailure</c> or <c>never</c>, and a <c>failed</c> row under
/// <c>never</c>. A hand-back is its own row and always wakes the Manager. Only a trigger's own fire (source
/// <c>trigger:&lt;id&gt;</c>) is read: a Manager's tell or a person's never carries the choice, and one that claims it
/// is ignored. Otherwise a member on a short schedule costs a Manager run per fire to learn nothing.
/// </summary>
public static class WakeManagerPolicy
{
    public const string Always = "always";
    public const string OnHandbackOrFailure = "onHandbackOrFailure";
    public const string Never = "never";
    public const string Field = "wakeManager";

    public static readonly IReadOnlyList<string> All = [Always, OnHandbackOrFailure, Never];

    public static bool IsValid(string? value) => value is not null && All.Contains(value, StringComparer.Ordinal);

    public static bool IsTriggerSource(string source) => source.StartsWith(BusEngine.TriggerSourcePrefix, StringComparison.Ordinal);

    /// <summary>A fire's instruction payload: the text, plus the choice when it is not <c>always</c>.</summary>
    public static string InstructionPayload(string text, string wakeManager) =>
        wakeManager == Always ? BatchText.InstructionPayload(text) : JsonSerializer.Serialize(new { text, wakeManager });

    /// <summary>The choice an instruction carries; null for <c>always</c> and for anything not a trigger's fire.</summary>
    public static string? OfInstruction(Message message) =>
        IsTriggerSource(message.Source) ? Read(message.Payload) is { } w && w != Always ? w : null : null;

    /// <summary>
    /// The choice a run's ending row carries: only when every item of the run is a trigger's fire carrying one (a
    /// Manager's tell in the same batch is waiting on the answer). Mixed choices take the louder one.
    /// </summary>
    public static string? OfRun(IReadOnlyList<Message> items)
    {
        if (items.Count == 0) return null;
        var choices = items.Select(OfInstruction).ToList();
        if (choices.Any(c => c is null)) return null;
        return choices.Contains(OnHandbackOrFailure) ? OnHandbackOrFailure : Never;
    }

    /// <summary>Adds the choice to a run's ending row's JSON when there is one.</summary>
    public static string WithChoice(string payload, string? wakeManager)
    {
        if (wakeManager is null) return payload;
        var node = JsonNode.Parse(payload)!.AsObject();
        node[Field] = wakeManager;
        return node.ToJsonString();
    }

    /// <summary>
    /// Why a member's run that ended well without handing back does not wake the Manager, in its <c>agent.completed</c>
    /// row: <see cref="QueuedForLease"/> (it was waiting in the heavy-work lease's queue when it ended: its instruction
    /// goes back on its own queue, once, and it runs again when a lease place frees) or <see cref="WakeDue"/> (it set a
    /// wake_me: the wake brings it back). Any other end without a hand-back wakes the Manager as before.
    /// </summary>
    public const string NotWokenField = "managerNotWoken";
    public const string QueuedForLease = "queuedForLease";
    public const string WakeDue = "wakeDue";

    /// <summary>The instructions (their seqs) a <see cref="QueuedForLease"/> row put back on the member's queue.</summary>
    public const string RequeuedField = "requeued";

    /// <summary>True when the Manager is passed over on this row (it holds the type only as a Manager watch).</summary>
    public static bool PassesOver(Message row)
    {
        if (row.Type is not (MessageTypes.Completed or MessageTypes.Failed)) return false;
        if (Parse(row.Payload) is not { } payload) return false;
        return (row.Type, Str(payload, Field)) switch
        {
            (MessageTypes.Completed, OnHandbackOrFailure or Never) => true,
            (MessageTypes.Failed, Never) => true,
            (MessageTypes.Completed, _) => Str(payload, NotWokenField) is QueuedForLease or WakeDue,
            _ => false,
        };
    }

    /// <summary>Why the Manager was not woken for this run-ending row; null when it was (or the row is no run's end).</summary>
    public static string? NotWokenOf(Message row) =>
        row.Type == MessageTypes.Completed && Parse(row.Payload) is { } payload ? Str(payload, NotWokenField) : null;

    /// <summary>The instructions a <see cref="QueuedForLease"/> row put back on the member's queue (empty for any other row).</summary>
    public static IReadOnlyList<long> RequeuedOf(Message row)
    {
        if (NotWokenOf(row) != QueuedForLease || Parse(row.Payload)?[RequeuedField] is not JsonArray seqs) return [];
        var list = new List<long>();
        foreach (var s in seqs)
            if (s is JsonValue v && v.TryGetValue<long>(out var seq)) list.Add(seq);
        return list;
    }

    private static string? Read(string payload) => Parse(payload) is { } node ? Str(node, Field) : null;

    private static JsonObject? Parse(string payload)
    {
        try
        {
            return JsonNode.Parse(payload) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonObject node, string field) =>
        node[field] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
