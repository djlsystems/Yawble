using System.Text.Json.Nodes;

namespace Yawble.Core.Bus;

/// <summary>
/// The scripts enabled on a team as its agents use them: the script tools of a run (scripts_list, script_run, script_result,
/// script_propose) and the lines about the team's scripts in every run's prompt. Refusals are <see cref="BusRefusal"/>.
/// </summary>
public interface IScriptTools
{
    /// <summary>The lines a run's prompt gets about its team's saved scripts; none when the team has none.</summary>
    IReadOnlyList<string> PromptLines(MemberRef member);

    /// <summary>The caller's team's scripts, each with what it does, the input it takes and its last run.</summary>
    string List(MemberRef caller);

    /// <summary>Runs a saved script of the caller's team, waits for it a while, and gives its outcome, result and last output lines.</summary>
    Task<string> RunAsync(RunContext run, string name, JsonNode? input, CancellationToken ct);

    /// <summary>A script run of the caller's team as it stands now.</summary>
    string Result(MemberRef caller, long runId);

    /// <summary>The Manager proposes a script to the person, or that one that exists be enabled on its team; nothing is made or enabled until the person says so.</summary>
    string Propose(MemberRef caller, string name, string does, string replaces, string? trigger, JsonObject? files);
}

public sealed partial class BusEngine
{
    /// <summary>The scripts' tools for agents (set by the app); null: the script tools are refused as unavailable.</summary>
    public IScriptTools? Scripts { get; set; }

    /// <summary>What the Concierge's and a paired program's script tools work on (set by the app); null: those tools are refused as unavailable.</summary>
    public Yawble.Core.Scripts.ScriptServices? ScriptServices { get; set; }
}
