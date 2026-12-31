namespace Yawble.Core.Bus;

/// <summary>
/// The person's own words behind a deliverable_complete for a deliverable other than the run's own: they must stand in a
/// message the person stored to this team.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>The fewest words, and characters (single spaces), the person's words must have: anything shorter would match almost any message.</summary>
    public const int PersonSaidMinWords = 3, PersonSaidMinChars = 15;

    /// <summary>
    /// Under the gate: refuses (<c>no_person_words</c>) unless <paramref name="personSaid"/> is long enough and stands, ignoring
    /// letter case and the spacing between words, in a message whose source is the person and which was told to a member of
    /// <paramref name="team"/>. A message another agent wrote never counts, even when it quotes the person.
    /// </summary>
    private void RequirePersonSaid(string team, string? personSaid)
    {
        var words = PersonWords.Normalize(personSaid);
        if (words.Length == 0)
            throw new BusRefusal("no_person_words", "completing another deliverable needs personSaid: the person's own words that it is finished, copied from their message");
        if (words.Length < PersonSaidMinChars || words.Split(' ').Length < PersonSaidMinWords)
        {
            throw new BusRefusal("no_person_words",
                $"personSaid is too short to show what the person said: copy at least {PersonSaidMinWords} words and {PersonSaidMinChars} characters of their message");
        }
        var said = _store.PersonMessagesToTeam(team).Any(m => PersonWords.Normalize(PersonWords.TextOf(m)).Contains(words, StringComparison.OrdinalIgnoreCase));
        if (!said)
        {
            throw new BusRefusal("no_person_words",
                "personSaid is not in any message the person sent to this team; copy their words exactly (a teammate's message that quotes them does not count)");
        }
    }
}

/// <summary>The person's words as compared: no padding, one space between words, no quote marks around them.</summary>
internal static class PersonWords
{
    /// <summary>The words of an instruction (its payload's text); empty when it has none.</summary>
    public static string? TextOf(Message m)
    {
        try { return System.Text.Json.Nodes.JsonNode.Parse(m.Payload) is System.Text.Json.Nodes.JsonObject o && o["text"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) ? s : null; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Trim('"', '\'', '\u201C', '\u201D', '\u2018', '\u2019');
    }
}
