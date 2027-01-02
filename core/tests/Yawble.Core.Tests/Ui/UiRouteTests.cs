using System.Text.Json.Nodes;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Ui;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Ui;

/// <summary>
/// The routes of the screens (UiRpc's route table). Each route says whether it reads or changes; the audit log
/// (which records changes) and the Cloud Link (which refuses a Visitor's changes) each keep their own list of the
/// same methods. These tests hold the three together: the methods and how the audit sees each are written out here,
/// and a route's kind is what the audit log and the Cloud Link make of its method, but for the few listed with why.
/// </summary>
public class UiRouteTests
{
    /// <summary>
    /// Every method of the screens with how the audit log sees it: a read (not recorded), a change (recorded), or a
    /// setting that is read without its value and changed with it. A method added, removed or renamed, or one the
    /// audit starts or stops recording, fails this test until the list says so too.
    /// </summary>
    private const string Pinned = """
        alerts.dismiss: change
        alerts.dismissed: read
        app.membersSort: read
        app.membersView: read
        app.needsYou: read
        app.overview: read
        app.setMembersSort: change
        app.setMembersView: change
        app.setTeamTiles: change
        app.setTeamsSort: change
        app.setTeamsView: change
        app.teamTiles: read
        app.teamsSort: read
        app.teamsView: read
        bus.answer: change
        bus.closeDeliverable: change
        bus.closeObsolete: change
        bus.decisions: read
        bus.deliverableExtend: change
        bus.deliverables: read
        bus.nudgeDeliverable: change
        bus.oldDecisions: read
        bus.openPath: change
        bus.replyBlocked: change
        bus.stopDeliverable: change
        bus.tellManager: change
        bus.usageHoldResume: change
        bus.usageHolds: read
        computer.killSwitch: change
        computer.killSwitchOn: change
        credentials.remove: change
        credentials.setAnthropicApiKey: change
        credentials.setClaudeSetupToken: change
        credentials.setMode: change
        credentials.setXaiApiKey: change
        credentials.setYawbleAgentKey: change
        credentials.status: read
        deliverableExtend: change
        deliverables.get: read
        deliverables.list: read
        docs.delete: change
        docs.folder: change
        docs.list: read
        docs.mkdir: change
        docs.moveToBacklog: change
        docs.read: read
        docs.rename: change
        docs.upload: change
        docs.write: change
        git.askTeam: change
        git.branchBackupDelete: change
        git.branchBackups: read
        git.branchRealign: change
        git.branchRestart: change
        git.branchRestore: change
        git.bringCurrent: change
        git.commitDiff: read
        git.commitRange: read
        git.commitShow: read
        git.commitsResolve: read
        git.deleteBranches: change
        git.deletePreview: read
        git.fetch: change
        git.merge: change
        git.mergeDiff: read
        git.mergePreview: read
        git.status: read
        git.sync: change
        git.tidyPlan: read
        git.webLink: read
        goals.assign: change
        goals.delete: change
        goals.list: read
        goals.save: change
        hostTerminal.start: change
        members.add: change
        members.get: read
        members.handOver: change
        members.remove: change
        members.update: change
        monitor.codeEvents: read
        monitor.message.get: read
        monitor.messages: read
        monitor.readWeb: read
        monitor.snapshot: read
        monitor.steps: read
        needs.outlook: read
        policy.addTeamFolder: change
        policy.addTeamHost: change
        policy.checkHosts: read
        policy.getGlobal: read
        policy.getMember: read
        policy.previewLoosen: read
        policy.removeTeamFolder: change
        policy.removeTeamHost: change
        policy.saveGlobal: change
        policy.saveLoosen: change
        policy.saveOverride: change
        policy.teamFolders: read
        policy.teamHosts: read
        policy.view: read
        roles.list: read
        roles.remove: change
        roles.save: change
        runs.cloudPace: read
        runs.processes: read
        skills.conciergeLessons: read
        skills.delete: change
        skills.list: read
        skills.restore: change
        skills.save: change
        skills.versions: read
        stats.workSeries: read
        teams.addApproval: change
        teams.addReadWebPassthrough: change
        teams.addRepo: change
        teams.agents: read
        teams.allowHiring: read, change with on
        teams.approvals: read
        teams.archive: change
        teams.backgroundOp.cancel: change
        teams.backgroundOp.dismiss: change
        teams.backgroundOps: read
        teams.bottleneck: read
        teams.cancelDrain: change
        teams.checkBranchName: read
        teams.checkRepos: change
        teams.create: change
        teams.dataCleanup: change
        teams.dataCleanupStatus: read
        teams.dataDiagnostics: read
        teams.dataRemoveHomeEntry: change
        teams.dataRemoveMemberFolder: change
        teams.defaults: read
        teams.delete: change
        teams.deliverableExpiry: read, change with days
        teams.dismissKeyNotice: change
        teams.drain: change
        teams.drainStatus: read
        teams.env: read
        teams.exportEstimate: read
        teams.exportLinks: read
        teams.exportStart: change
        teams.exportTeam: change
        teams.generateNames: change
        teams.githubRepos: change
        teams.hireList: read
        teams.importApply: change
        teams.importCheckPassphrase: change
        teams.importPreview: change
        teams.importStart: change
        teams.keyClashes: read
        teams.keyClashes.recheck: change
        teams.keyNotice: read
        teams.keys: read
        teams.lessons: read
        teams.list: read
        teams.localhost: read, change with on
        teams.makeMain: change
        teams.makeMainPreview: read
        teams.moveFailureDismiss: change
        teams.moveKeyAnswer: change
        teams.moveKeyPending: read
        teams.moveNotesDismiss: change
        teams.movePeerForget: change
        teams.movePeers: read
        teams.moveRemoveCreated: change
        teams.moveRemovePreview: read
        teams.moveSecretsAnswer: change
        teams.moveUncheckedAnswer: change
        teams.packageProgress: read
        teams.pause: change
        teams.push: read, change with on
        teams.quiet: read
        teams.readWeb: read, change with on
        teams.readWebSites: read
        teams.readyChecklist: read
        teams.readyKeepValue: change
        teams.readyLink: change
        teams.releaseCheckAgain: change
        teams.releaseChecklists: read
        teams.releaseKey: change
        teams.releaseUpdateCheckout: change
        teams.removeApproval: change
        teams.removeReadWebPassthrough: change
        teams.removeRepo: change
        teams.rename: change
        teams.repos: read
        teams.reset: change
        teams.resume: change
        teams.secretsManifest: read
        teams.setDefaults: change
        teams.setEnv: change
        teams.setHireList: change
        teams.setKey: change
        teams.setRepo: change
        teams.setRepoOrigin: change
        teams.setRepoPullRequests: change
        teams.stopDrainWork: change
        teams.suggestKey: read
        teams.syncToBase: read, change with on
        teams.unarchive: change
        terminal.attach: read
        terminal.banner: read
        terminal.input: read
        terminal.openInteractive: change
        terminal.resize: read
        terminal.stop: change
        triggers.delete: change
        triggers.list: read
        triggers.preview: read
        triggers.runNow: change
        triggers.save: change
        """;

    /// <summary>
    /// Routes whose kind is not how the audit log sees their method, with how it does. Typing into a terminal and
    /// resizing it change something and are not recorded (the audit keeps no keystrokes). docs.folder answers where
    /// the team's documents folder is and is recorded, though the Cloud Link counts it a read.
    /// </summary>
    private static readonly Dictionary<string, string> AuditSeesOtherwise = new(StringComparer.Ordinal)
    {
        ["terminal.input"] = "read",
        ["terminal.resize"] = "read",
        ["docs.folder"] = "change",
    };

    /// <summary>
    /// Routes whose kind is not how the Cloud Link sees their method, with how it does. Attaching to a terminal changes
    /// nothing, and a Visitor is refused it: a read-only terminal view is not offered. The key codes of team moves, and what
    /// removing the entries a move made would do, are read at the computer's own window only.
    /// </summary>
    private static readonly Dictionary<string, string> CloudLinkSeesOtherwise = new(StringComparer.Ordinal)
    {
        ["terminal.attach"] = "change",
        ["teams.moveKeyPending"] = "change",
        ["teams.moveRemovePreview"] = "change",
        ["teams.movePeers"] = "change",
    };

    /// <summary>
    /// Routes the Cloud Link's table does not list. A method it does not list is a change to it; these are not on
    /// its allow list either (bus.deliverableExtend is the name a viewer calls; the calls of a team move are RemoteAccess.MoveWindowOnly).
    /// </summary>
    private static readonly string[] NotInTheCloudLinksTable = ["deliverableExtend", "teams.moveFailureDismiss", "teams.moveKeyAnswer", "teams.moveKeyPending", "teams.movePeerForget",
        "teams.movePeers", "teams.moveRemoveCreated", "teams.moveRemovePreview", "teams.moveSecretsAnswer", "teams.moveUncheckedAnswer", "teams.readyKeepValue"];

    [Fact]
    public void TheScreensMethods_AndHowTheAuditSeesEach_AreTheseExactly()
    {
        var expected = Pinned.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var actual = Routes().Select(r => r.Method).Order(StringComparer.Ordinal).Select(m => $"{m}: {AuditKind(m)}").ToList();
        Assert.True(actual.Count > 100, $"only {actual.Count} methods found");
        Assert.True(expected.SequenceEqual(actual),
            "the screens' methods are not the pinned ones.\nMissing: " + string.Join(", ", expected.Except(actual))
            + "\nNot pinned: " + string.Join(", ", actual.Except(expected)));
    }

    [Fact]
    public void ARoutesKind_IsHowTheAuditLogSeesItsMethod_ButForTheListed()
    {
        var differ = Routes().Where(r => AuditKind(r.Method) != KindText(r)).ToDictionary(r => r.Method, r => AuditKind(r.Method), StringComparer.Ordinal);
        Assert.True(Same(AuditSeesOtherwise, differ),
            "routes whose kind is not how AuditLog sees them: " + Text(differ) + "; listed here: " + Text(AuditSeesOtherwise)
            + ". Give the route the kind of what it does; a read whose last word is not a read verb is named in AuditLog.ReadMethods.");
    }

    [Fact]
    public void ARoutesKind_IsHowTheCloudLinkSeesItsMethod_ButForTheListed()
    {
        var routes = Routes();
        var unlisted = routes.Where(r => !RemoteAccess.Kinds.ContainsKey(r.Method)).Select(r => r.Method).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(NotInTheCloudLinksTable, unlisted);
        Assert.All(unlisted, m => Assert.False(RemoteAccess.OnAllowList(m), m));
        var differ = routes.Where(r => CloudLinkKind(r.Method) != KindText(r)).ToDictionary(r => r.Method, r => CloudLinkKind(r.Method), StringComparer.Ordinal);
        Assert.True(Same(CloudLinkSeesOtherwise, differ),
            "routes whose kind is not how RemoteAccess sees them: " + Text(differ) + "; listed here: " + Text(CloudLinkSeesOtherwise)
            + ". A route is put in RemoteAccess.Kinds as what its kind says.");
    }

    /// <summary>A setting's route reads without its value, for the audit log and the Cloud Link alike, and changes with it.</summary>
    [Fact]
    public void ASettingsRoute_ReadsWithoutItsValue_AndChangesWithIt()
    {
        var settings = Routes().Where(r => r.Kind == RouteKind.ReadOrSet).ToList();
        Assert.Equal(["teams.allowHiring", "teams.deliverableExpiry", "teams.localhost", "teams.push", "teams.readWeb", "teams.syncToBase"], settings.Select(r => r.Method).Order(StringComparer.Ordinal));
        foreach (var r in settings)
        {
            var bare = new JsonObject { ["teamId"] = 1 };
            var set = new JsonObject { ["teamId"] = 1, [r.SetKey!] = 1 };
            Assert.True(AuditLog.IsReadOnly(r.Method, bare), r.Method);
            Assert.False(AuditLog.IsReadOnly(r.Method, set), r.Method);
            Assert.True(RemoteAccess.Reads(r.Method, bare), r.Method);
            Assert.False(RemoteAccess.Reads(r.Method, set), r.Method);
        }
        Assert.All(Routes().Where(r => r.Kind != RouteKind.ReadOrSet), r => Assert.Null(r.SetKey));
    }

    /// <summary>A route is reached only when the dispatcher hands its method to UiRpc, and UiRpc hands a "scripts." method to ScriptsRpc before it looks in the table.</summary>
    [Fact]
    public void EveryRoute_IsAMethodTheDispatcherHandsToTheScreensRoutes()
    {
        Assert.All(Routes(), r => Assert.True(UiRpc.Handles(r.Method), r.Method));
        Assert.All(Routes(), r => Assert.False(ScriptsRpc.Handles(r.Method), r.Method));
    }

    /// <summary>
    /// The signed-call methods, outside the screens' route table: how the audit log sees each, and what the Cloud Link
    /// makes of it. A browser's device.enroll and device.status reach every viewer; every link. device call stays the window's.
    /// </summary>
    private const string PinnedDeviceMethods = """
        device.enroll: change, remote any viewer
        device.status: read, remote any viewer
        link.answerYuriRequest: change, window only
        link.approveDevice: change, window only
        link.denyDevice: change, window only
        link.allowDeniedDevice: change, window only
        link.devices: read, window only
        link.removeDevice: change, window only
        link.setDeviceAccess: change, window only
        link.setSigning: change, window only
        link.orgActions: read, window only
        link.trustActionKey: change, window only
        link.dismissActionKey: change, window only
        link.setOrgActions: change, window only
        link.answerOrgAction: change, window only
        """;

    [Fact]
    public void TheSignedCallMethods_AndHowTheAuditAndTheCloudLinkSeeEach_AreTheseExactly()
    {
        var expected = PinnedDeviceMethods.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var actual = expected.Select(l => l[..l.IndexOf(':')]).Select(m =>
        {
            var full = RemoteAccess.Refusal(m, null, RemoteAccess.Full);
            var read = RemoteAccess.Refusal(m, null, RemoteAccess.Read);
            var remote = full is null && read is null && RemoteAccess.Kinds.TryGetValue(m, out var k) && k == RemoteAccess.Kind.Reads ? "remote any viewer"
                : full == RemoteAccess.LinkLocalOnly && read is RemoteAccess.LinkLocalOnly or RemoteAccess.ReadOnlyRefusal ? "window only"
                : $"other ({full} / {read})";
            return $"{m}: {AuditKind(m)}, {remote}";
        }).ToList();
        Assert.Equal(expected, actual);
    }

    /// <summary>The guided setup's two calls are the integrations' own, outside the route table: both read, one of them never for a Visitor.</summary>
    [Theory]
    [InlineData("integrations.setupLook", false)]
    [InlineData("integrations.linkTarget", true)]
    public void TheGuidedSetupsLooks_AreReads(string method, bool anyViewer)
    {
        Assert.Equal(("read", "read"), (AuditKind(method), CloudLinkKind(method)));
        Assert.Null(RemoteAccess.Refusal(method, null, RemoteAccess.Full));
        Assert.Equal(anyViewer ? null : RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal(method, null, RemoteAccess.Read));
    }

    /// <summary>The routes every area registers. No route is called here, so the areas are given nothing to work with.</summary>
    private static IReadOnlyCollection<Route> Routes() => new UiRpc(null!, null!, null!, null!, null!, null!, null!).Routes;

    private static string KindText(Route r) => r.Kind switch
    {
        RouteKind.Read => "read",
        RouteKind.Change => "change",
        _ => "read, change with " + r.SetKey,
    };

    /// <summary>"read", "change", or "read, change with X" where X is the field that carries the value to set.</summary>
    private static string AuditKind(string method)
    {
        if (AuditLog.IsReadOnly(method)) return "read";
        if (!AuditLog.IsReadOnly(method, null)) return "change";
        var keys = new[] { "on", "days" }.Where(k => !AuditLog.IsReadOnly(method, new JsonObject { [k] = 1 })).ToList();
        return "read, change with " + string.Join("|", keys);
    }

    /// <summary>The same words from the Cloud Link's table, where a method that is not listed is a change.</summary>
    private static string CloudLinkKind(string method) => RemoteAccess.Kinds.TryGetValue(method, out var kind)
        ? kind switch
        {
            RemoteAccess.Kind.Reads => "read",
            RemoteAccess.Kind.Changes => "change",
            _ => "read, change with " + RemoteAccess.SetKey(method),
        }
        : "change";

    private static bool Same(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static string Text(Dictionary<string, string> d) =>
        d.Count == 0 ? "none" : string.Join(", ", d.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key} ({kv.Value})"));
}
