using System.Globalization;
using System.Text.Json.Nodes;
using static Yawble.Core.Bus.MessageFields;

namespace Yawble.Core.Bus;

/// <summary>
/// Automatic resume after a usage limit: a run the model API's limit stopped records when
/// the API said to come back. Once that time has passed, the deliverable's Manager is told to pick it up, at most
/// <see cref="MaxAutomaticResumes"/> times per deliverable; after that only a person's nudge restarts it. Everything is
/// read again from the log each sweep (markers on the resume rows), so there is no state to lose. The sweep is
/// <see cref="TriggerSweep"/>'s; the limit and the marker are named here.
/// </summary>
public sealed partial class BusEngine
{
    public const int MaxAutomaticResumes = 6;
    public const string AutomaticResumeMarker = "automaticResume";

    /// <summary>An automatic resume's payload field: when the limit's hold ended (ISO, UTC); the text names no time.</summary>
    public const string HoldUntilField = "holdUntil";
}
