namespace Yawble.Core.Link;

/// <summary>
/// The least access a Cloud Link viewer needs to receive each push the core sends up. Every pushed message
/// ({type:"event", event, data}) carries it as "access": "read" for a push a read-only viewer (a workgroup Visitor) may
/// see, "full" for one only a full viewer may. The site delivers a "full" push to full viewers only.
/// <para>
/// A push is "read" only when it is listed so here: an event whose name is not in the table is "full", so a new event
/// reaches read-only viewers only once it is listed as a read. A push is a read when a Visitor may already read what it
/// carries through a call (<see cref="RemoteAccess.Kinds"/>).
/// </para>
/// </summary>
public static class PushAccess
{
    /// <summary>The field of a pushed message that names its least access.</summary>
    public const string Field = "access";

    /// <summary>Every event the core publishes, with the least access that receives it over the Cloud Link.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Levels = Table(
        read:
        [
            // "Something changed, ask again", with no data: the lists behind them are reads (board.list, app.overview,
            // network.asks, tools.asks, folder.asks).
            Board.BoardService.ChangedEvent,
            Bus.HeavyLease.LeaseChangedEvent,
            Integrations.NetworkAskService.ChangedEvent,
            Integrations.ToolAskService.ChangedEvent,
            Integrations.FolderAskService.ChangedEvent,
            // The same for the screens' own reads (teams.agents, monitor.snapshot, deliverables.list, app.overview), with no data.
            Ui.ChangeEvents.TeamsEvent,
            Ui.ChangeEvents.OverviewEvent,
            // A Concierge chat's reply as it streams, the updates posted to it and its plan: what concierge.get reads.
            Concierge.ConciergeService.TurnEvent,
            Concierge.ConciergeService.UpdateEvent,
            Concierge.ConciergeService.PlanEvent,
            // The org dashboard's summary and the live logs a viewer watches (org.summary.watch, logs.tail: reads).
            OrgSummaryService.ChangedEvent,
            Logs.LogTail.EntryEvent,
            // A change in a member's code, for a code browser session a cloud viewer opened (code.open, code.read: reads).
            Yawble.CodeBrowser.CodeBrowserService.ChangedEvent,
            // A script run's state and its output as it prints: what scripts.runs and scripts.runGet read.
            Ui.ScriptsRpc.RunEvent,
            Ui.ScriptsRpc.OutputEvent,
            // A script's working files changed (its id, the file's path and hash): ask again (scripts.get and scripts.read are reads).
            Ui.ScriptsRpc.FilesEvent,
            // A Manager proposed a script, or a proposal was answered: ask again (scripts.proposals is a read).
            Ui.ScriptsRpc.ProposalsEvent,
            // A turn of a script's code concierge as it streams: what scripts.codeChat reads.
            Scripts.ScriptCodeConcierge.TurnEvent,
            // A script's Explain words changed, or a pass over them started or ended: what scripts.explain reads.
            Scripts.ScriptExplain.WordsEvent,
            // A Debug run paused (the place only: its file, line and reason, what scripts.debugState gives any viewer) or
            // went on, and a script's breakpoints changed (scripts.breakpoints is a read).
            Ui.ScriptsRpc.DebugPausedEvent,
            Ui.ScriptsRpc.DebugResumedEvent,
            Ui.ScriptsRpc.BreakpointsEvent,
            // A team's drain changed (team name, state, prior state, what it waits for, in words): what teams.drainStatus reads.
            Bus.BusEngine.DrainEvent,
            // A background export or import changed: what teams.backgroundOps reads.
            Bus.BusEngine.BackgroundOpsEvent,
        ],
        full:
        [
            // Terminals: what a shell or an agent prints, and a session's state. A Visitor is refused every terminal call.
            Ui.TerminalHub.OutputEvent,
            Ui.TerminalHub.StateEvent,
            // The Cloud Link's own state (the site, who is viewing): link. calls are the computer's alone.
            CloudLink.StateEvent,
            // How an attach request ended (the window's notice): only while not attached, so it never reaches a viewer.
            CloudLink.EndedEvent,
            // The enrolled devices (fingerprints per person) and the enrol requests waiting: approving a device is the
            // person's own, in the window. It never goes up (CloudLink.Forwards); full should that ever change.
            DeviceKeys.ChangedEvent,
            // The org actions asking this computer and their Activity: answering one is the person's own, in the window.
            // It never goes up (CloudLink.Forwards); full should that ever change.
            ActionDeliveryClient.ChangedEvent,
            // Connections hold sign-ins: their calls are the computer's alone.
            Connections.ConnectionService.ChangedEvent,
            // An installer's progress on this computer (tools.install is the window's and a full viewer's).
            Integrations.ToolAskService.ProgressEvent,
            // For the app's own window: the install was removed, a website action to run, companion clients (which never go
            // up: CloudLink.Forwards); an agent's Terminal / Test sessions starting and ending, for a full viewer.
            Lifetime.RemovalWatch.EventName,
            Integrations.ShellWebsiteHost.RequestEvent,
            Companion.CompanionService.ChangedEvent,
            Agents.AgentTestSessions.ChangedEvent,
            // Team keys another team of the org holds (found by a confirm): the person's own to settle in the window.
            // It never goes up (CloudLink.Forwards); full should that ever change.
            Bus.BusEngine.KeyClashesEvent,
        ]);

    /// <summary>The least access that receives this event: <see cref="RemoteAccess.Read"/> when listed so, else <see cref="RemoteAccess.Full"/>.</summary>
    public static string Of(string? eventName) =>
        eventName is not null && Levels.TryGetValue(eventName, out var access) ? access : RemoteAccess.Full;

    private static Dictionary<string, string> Table(string[] read, string[] full)
    {
        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in read) table.Add(e, RemoteAccess.Read);
        foreach (var e in full) table.Add(e, RemoteAccess.Full);
        return table;
    }
}
