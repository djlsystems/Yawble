using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yawble.Core.Teams;

/// <summary>
/// What a team needs on a computer to work there, written into a team package's manifest as <c>needs</c>: the programs
/// it may run and the toolchains they use, the agent CLIs and models its members use, the Connections it uses, and the
/// folders it binds. The destination checks each against an <see cref="IDependencyProbe"/> before a move, and after an
/// import a program whose dependency is still missing waits for it.
/// </summary>
public sealed record TeamNeeds
{
    [JsonPropertyName("programs")] public IReadOnlyList<TeamProgramNeed> Programs { get; init; } = [];
    [JsonPropertyName("agents")] public IReadOnlyList<TeamAgentNeed> Agents { get; init; } = [];
    [JsonPropertyName("connections")] public IReadOnlyList<TeamConnectionNeed> Connections { get; init; } = [];
    [JsonPropertyName("folders")] public IReadOnlyList<TeamFolderNeed> Folders { get; init; } = [];

    /// <summary>
    /// Set by the source of a move between computers in its preview: its "grok" is the one Grok agent (2.x). Not there: the source is
    /// from before that. A package does not carry it: its list of schema steps says it (<see cref="TeamOneGrok.MadeBefore"/>).
    /// </summary>
    [JsonPropertyName("oneGrok")] public bool? OneGrok { get; init; }

    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    /// <summary>The needs read from a manifest's <c>needs</c> text; a missing list reads as empty.</summary>
    public static TeamNeeds Parse(string json) => Normalized(JsonSerializer.Deserialize<TeamNeeds>(json, Options) ?? new TeamNeeds());

    private static TeamNeeds Normalized(TeamNeeds n) => n with
    {
        Programs = [.. (n.Programs ?? []).Select(p => p with { Toolchains = p.Toolchains ?? [] })],
        Agents = n.Agents ?? [],
        Connections = n.Connections ?? [],
        Folders = n.Folders ?? [],
    };
}

/// <summary>
/// One program the team may run on the host: its entry's <c>name</c>, the <c>program</c> as written (a name found on
/// the PATH, or a path), the repository or folder it runs in, and the toolchains it needs.
/// </summary>
public sealed record TeamProgramNeed
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("program")] public string Program { get; init; } = "";
    [JsonPropertyName("repo")] public string? Repo { get; init; }
    [JsonPropertyName("folder")] public string? Folder { get; init; }
    [JsonPropertyName("toolchains")] public IReadOnlyList<TeamToolchainNeed> Toolchains { get; init; } = [];

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static TeamProgramNeed Parse(string json)
    {
        var p = JsonSerializer.Deserialize<TeamProgramNeed>(json, JsonOptions) ?? new TeamProgramNeed();
        return p with { Toolchains = p.Toolchains ?? [] };
    }

    internal static readonly JsonSerializerOptions JsonOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
}

/// <summary>A toolchain by its probe name (<see cref="Toolchains"/>) and, when it matters, the lowest version that works.</summary>
public sealed record TeamToolchainNeed
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("minVersion")] public string? MinVersion { get; init; }
}

/// <summary>The agent CLI and model one member runs on.</summary>
public sealed record TeamAgentNeed
{
    [JsonPropertyName("member")] public string Member { get; init; } = "";
    [JsonPropertyName("cli")] public string Cli { get; init; } = "";
    [JsonPropertyName("model")] public string? Model { get; init; }
}

/// <summary>A Connection the team uses, and whether the package carries it sealed (else it must exist on the destination).</summary>
public sealed record TeamConnectionNeed
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("carriedSealed")] public bool CarriedSealed { get; init; }
}

/// <summary>A folder the team binds: the binding's name and the path it had on the source computer.</summary>
public sealed record TeamFolderNeed
{
    [JsonPropertyName("binding")] public string Binding { get; init; } = "";
    [JsonPropertyName("sourcePath")] public string SourcePath { get; init; } = "";
}
