using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Provenance;

namespace Yawble.Core.Teams;

/// <summary>The audit_log line for a finished team move: one on the source ("moved out to ..."), one on the target ("moved in from ...").</summary>
internal static class MoveAudit
{
    public static void Record(BusEngine engine, string team, string method, string outcome) =>
        engine.Audit?.Record(new Actor(Actor.Host, null), method, new JsonObject { ["team"] = team }, outcome);
}
