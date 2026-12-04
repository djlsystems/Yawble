using System.Text.Json.Nodes;

namespace Yawble.Core.Link;

/// <summary>
/// A group of things the desktop window can do that a Cloud Link viewer may do only when the person at this computer
/// turns the group on (Settings > Cloud Link). Each is one checkbox there.
/// </summary>
public enum CloudGroup
{
    /// <summary>Host terminals, local MCP servers, CLIs the app does not know, programs agents may run, custom agent changes.</summary>
    HostPrograms,
    /// <summary>Answering the Concierge's action approvals; Concierge turns from the cloud use the window's tools.</summary>
    ConciergeActions,
    /// <summary>Tool, git and agent CLI installs, app updates, and the Health fixes that install.</summary>
    Installs,
    /// <summary>Model credentials, Connections, website and OAuth sign-ins, API setup, remote MCP servers, a program's secrets from Connections.</summary>
    Credentials,
    /// <summary>Making a backup now, restoring one, and how many daily backups are kept.</summary>
    Backups,
    /// <summary>Pruning the logs and setting how long they are kept.</summary>
    Logs,
    /// <summary>An agent's Terminal / Test sessions, and a script's breakpoints and Debug runs.</summary>
    AgentTerminals,
    /// <summary>
    /// Work statistics (stats.workSeries: deliverables, agent time, script time, busy time, agents and peak agents per period). A read group: while it is on,
    /// a Visitor may read them too (<see cref="CloudAllows.ReadGroups"/>), as a Visitor reads the Deliverables page.
    /// </summary>
    WorkStats,
}

/// <summary>
/// Which <see cref="CloudGroup"/>s the person at this computer allows for Cloud Link viewers with full access (an Owner or a
/// workgroup Member). A Visitor only reads, whatever is allowed. Stored in cloud-link.json (<see cref="LinkSettings"/>).
/// </summary>
public sealed record CloudAllows(
    bool HostPrograms = false,
    bool ConciergeActions = false,
    bool Installs = false,
    bool Credentials = false,
    bool Backups = false,
    bool Logs = false,
    bool AgentTerminals = false,
    bool WorkStats = false)
{
    public static CloudAllows None { get; } = new();

    public static CloudAllows All { get; } = new(true, true, true, true, true, true, true, true);

    public static IReadOnlyList<CloudGroup> Groups { get; } = Enum.GetValues<CloudGroup>();

    /// <summary>
    /// The groups that only let viewers read: while one is on, a Visitor may make its reads too (the other groups' reads
    /// are for a full viewer only, allowed or not).
    /// </summary>
    public static IReadOnlyList<CloudGroup> ReadGroups { get; } = [CloudGroup.WorkStats];

    /// <summary>These allows as a Visitor has them: only the read groups that are on.</summary>
    public CloudAllows ForVisitor() => ReadGroups.Aggregate(None, (a, g) => a.With(g, Has(g)));

    public bool Has(CloudGroup group) => group switch
    {
        CloudGroup.HostPrograms => HostPrograms,
        CloudGroup.ConciergeActions => ConciergeActions,
        CloudGroup.Installs => Installs,
        CloudGroup.Credentials => Credentials,
        CloudGroup.Backups => Backups,
        CloudGroup.Logs => Logs,
        CloudGroup.AgentTerminals => AgentTerminals,
        CloudGroup.WorkStats => WorkStats,
        _ => false,
    };

    public CloudAllows With(CloudGroup group, bool on) => group switch
    {
        CloudGroup.HostPrograms => this with { HostPrograms = on },
        CloudGroup.ConciergeActions => this with { ConciergeActions = on },
        CloudGroup.Installs => this with { Installs = on },
        CloudGroup.Credentials => this with { Credentials = on },
        CloudGroup.Backups => this with { Backups = on },
        CloudGroup.Logs => this with { Logs = on },
        CloudGroup.AgentTerminals => this with { AgentTerminals = on },
        CloudGroup.WorkStats => this with { WorkStats = on },
        _ => this,
    };

    /// <summary>The group's name in the wire format (link.status "allows", app.overview "cloudAllows", link.setAllows).</summary>
    public static string Key(CloudGroup group) => group switch
    {
        CloudGroup.HostPrograms => "hostPrograms",
        CloudGroup.ConciergeActions => "conciergeActions",
        CloudGroup.Installs => "installs",
        CloudGroup.Credentials => "credentials",
        CloudGroup.Backups => "backups",
        CloudGroup.Logs => "logs",
        CloudGroup.AgentTerminals => "agentTerminals",
        CloudGroup.WorkStats => "workStats",
        _ => throw new ArgumentOutOfRangeException(nameof(group)),
    };

    /// <summary>The group's checkbox label in Settings > Cloud Link (the shell shows the same words).</summary>
    public static string Label(CloudGroup group) => group switch
    {
        CloudGroup.HostPrograms => "Host terminals and programs",
        CloudGroup.ConciergeActions => "Concierge actions",
        CloudGroup.Installs => "Installs and updates",
        CloudGroup.Credentials => "Credentials, connections and sign-ins",
        CloudGroup.Backups => "Backups and restore",
        CloudGroup.Logs => "Logs clean-up",
        CloudGroup.AgentTerminals => "Agent terminals and Debug runs",
        CloudGroup.WorkStats => "Work statistics",
        _ => throw new ArgumentOutOfRangeException(nameof(group)),
    };

    /// <summary>What a cloud viewer reads when a call needs a group that is off.</summary>
    public static string Refusal(CloudGroup group) =>
        $"This can only be done on the computer. Turn on '{Label(group)}' in Settings › Cloud Link on the computer to allow it here.";

    public JsonObject ToJson()
    {
        var o = new JsonObject();
        foreach (var g in Groups) o[Key(g)] = Has(g);
        return o;
    }

    /// <summary>These allows with every group named in <paramref name="changes"/> (a boolean under its key) set; other keys are ignored.</summary>
    public CloudAllows Apply(JsonObject? changes)
    {
        var next = this;
        foreach (var g in Groups)
            if (changes?[Key(g)] is JsonValue v && v.TryGetValue<bool>(out var on)) next = next.With(g, on);
        return next;
    }

    /// <summary>
    /// Whether <paramref name="actor"/> may do what <paramref name="group"/> covers: the person at this computer's window
    /// always; a Cloud Link viewer with full access when the group is on.
    /// </summary>
    public static bool Permit(Provenance.Actor? actor, CloudGroup group) =>
        actor is { Via: Provenance.Actor.App } || actor is { Via: Provenance.Actor.Cloud, ReadOnly: false } && actor.CloudAllows.Has(group);
}
