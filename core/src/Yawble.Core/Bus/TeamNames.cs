using System.Text;

namespace Yawble.Core.Bus;

/// <summary>
/// The one way a team's name is written and compared: trimmed, with every run of white space (spaces, tabs, no-break
/// spaces, line breaks) as one plain space. Two names are the same team when their normalised forms match ignoring
/// letter case.
/// </summary>
public static class TeamNames
{
    /// <summary>The name trimmed, each run of white space one ' '. Null gives "".</summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var sb = new StringBuilder(name.Length);
        var pending = false;
        foreach (var c in name)
        {
            if (char.IsWhiteSpace(c) || c == (char)0x200B || c == (char)0xFEFF) { pending = sb.Length > 0; continue; }
            if (pending) { sb.Append(' '); pending = false; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Whether the two names are one team's name: normalised, then equal ignoring letter case.</summary>
    public static bool Same(string? a, string? b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
}
