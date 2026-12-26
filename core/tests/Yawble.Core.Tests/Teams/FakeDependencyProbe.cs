using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A computer described by hand, for tests of the dependency check and of programs waiting for a dependency: nothing
/// is installed until a test adds it, and a test can add or remove it between two calls. Never looks at the real computer.
/// </summary>
public sealed class FakeDependencyProbe : IDependencyProbe
{
    private readonly object _gate = new();

    /// <summary>Program as written (a name or a full path) to the full path it resolves to.</summary>
    public Dictionary<string, string> Programs { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Toolchain name to its installed version.</summary>
    public Dictionary<string, string> Toolchains { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>This computer's agents, for a test with custom ones; null: only the built-ins, by id.</summary>
    public Yawble.Core.Agents.Profiles.IAgentResolver? Agents { get; set; }

    public HashSet<string> InstalledClis { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SignedInClis { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<(long TeamId, string Name)> Connections { get; } = [];
    public HashSet<string> MappableFolders { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>(cli, model) pairs the CLI here does not offer; every other model is known.</summary>
    public HashSet<(string Cli, string Model)> UnknownModels { get; } = [];

    /// <summary>Every question asked, in order ("toolchain:dotnet", "program:git"), so a test can see what was checked.</summary>
    public List<string> Asked { get; } = [];

    public FakeDependencyProbe WithProgram(string program, string resolved) { lock (_gate) Programs[program] = resolved; return this; }
    public FakeDependencyProbe WithToolchain(string name, string version) { lock (_gate) Toolchains[name] = version; return this; }

    private T Ask<T>(string what, Func<T> answer) { lock (_gate) { Asked.Add(what); return answer(); } }

    public string? ResolveProgram(string program) => Ask($"program:{program}", () => Programs.GetValueOrDefault(program));
    public string? Toolchain(string name) => Ask($"toolchain:{name}", () => Toolchains.GetValueOrDefault(name));
    public bool CliInstalled(string cli) => Ask($"cli:{cli}", () => InstalledClis.Contains(cli));
    public bool CliSignedIn(string cli) => Ask($"signin:{cli}", () => SignedInClis.Contains(cli));
    public bool ConnectionExists(long teamId, string name) => Ask($"connection:{name}", () => Connections.Contains((teamId, name)));

    /// <summary>What asking the credential store about the Connection of this name throws; null (or an answer of null): the store answers.</summary>
    public Func<string, Exception?>? StoreFails { get; set; }

    /// <summary>The Connections not confirmed at this computer's window; every other one is.</summary>
    public HashSet<string> Unconfirmed { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What <see cref="StoreFailure"/> says: it must not reach an item.</summary>
    public const string StoreFailureText = "store-path-marker-17";

    /// <summary>The ways a credential store fails: "io" (its file is in use), "store" (it is locked), "access" (its file may not be read).</summary>
    public static Exception StoreFailure(string how) => how switch
    {
        "io" => new IOException(StoreFailureText),
        "store" => new Yawble.Core.Credentials.CredentialStoreException(StoreFailureText),
        "access" => new UnauthorizedAccessException(StoreFailureText),
        _ => throw new ArgumentException(how),
    };

    public ConnectionState ConnectionStateOf(long teamId, string name, IReadOnlyCollection<string> fields)
    {
        if (StoreFails?.Invoke(name) is { } failure) throw failure;
        return ConnectionExists(teamId, name) ? ConnectionState.Ready : ConnectionState.Missing;
    }

    public bool ConnectionConfirmed(long teamId, string name) => !Unconfirmed.Contains(name);

    public bool FolderMappable(long teamId, string binding) => Ask($"folder:{binding}", () => MappableFolders.Contains(binding));
    public bool ModelKnown(string cli, string model) => Ask($"model:{cli}/{model}", () => !UnknownModels.Contains((cli, model)));
}
