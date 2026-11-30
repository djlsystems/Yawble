using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yawble.Core.Provenance;
using Xunit;

namespace Yawble.Core.Tests.Ui;

/// <summary>
/// The methods of the screens (UiRpc), each with how the audit log sees it: a read (not recorded), a change (recorded),
/// or a setting that is read without its value and changed with it. The list is written out here, so a method added,
/// removed or renamed, or one the audit starts or stops recording, fails this test until the list says so too.
/// </summary>
public class UiRouteTests
{
    private const string Pinned = """
        app.overview: read
        bus.answer: change
        bus.closeDeliverable: change
        bus.decisions: read
        bus.deliverableExtend: change
        bus.deliverables: read
        bus.nudgeDeliverable: change
        bus.stopDeliverable: change
        bus.tellManager: change
        credentials.remove: change
        credentials.setAnthropicApiKey: change
        credentials.setClaudeSetupToken: change
        credentials.setMode: change
        credentials.setXaiApiKey: change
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
        git.branchRealign: change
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
        members.remove: change
        members.update: change
        monitor.codeEvents: read
        monitor.messages: read
        monitor.snapshot: read
        monitor.steps: read
        policy.addTeamFolder: change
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
        roles.list: read
        roles.remove: change
        roles.save: change
        skills.conciergeLessons: read
        skills.delete: change
        skills.list: read
        skills.restore: change
        skills.save: change
        skills.versions: read
        teams.addApproval: change
        teams.addRepo: change
        teams.agents: read
        teams.approvals: read
        teams.archive: change
        teams.create: change
        teams.defaults: read
        teams.delete: change
        teams.deliverableExpiry: read, change with days
        teams.env: read
        teams.generateNames: change
        teams.hireList: read
        teams.lessons: read
        teams.list: read
        teams.localhost: read, change with on
        teams.pause: change
        teams.push: read, change with on
        teams.quiet: read
        teams.removeApproval: change
        teams.removeRepo: change
        teams.repos: read
        teams.reset: change
        teams.resume: change
        teams.setDefaults: change
        teams.setEnv: change
        teams.setHireList: change
        teams.setRepo: change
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

    [Fact]
    public void TheScreensMethods_AndHowTheAuditSeesEach_AreTheseExactly()
    {
        var expected = Pinned.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var actual = Methods().Order(StringComparer.Ordinal).Select(m => $"{m}: {AuditKind(m)}").ToList();
        Assert.True(actual.Count > 100, $"only {actual.Count} methods found");
        Assert.True(expected.SequenceEqual(actual),
            "the screens' methods are not the pinned ones.\nMissing: " + string.Join(", ", expected.Except(actual))
            + "\nNot pinned: " + string.Join(", ", actual.Except(expected)));
    }

    /// <summary>"read", "change", or "read, change with X" where X is the field that carries the value to set.</summary>
    private static string AuditKind(string method)
    {
        if (AuditLog.IsReadOnly(method)) return "read";
        if (!AuditLog.IsReadOnly(method, null)) return "change";
        var keys = new[] { "on", "days" }.Where(k => !AuditLog.IsReadOnly(method, new JsonObject { [k] = 1 })).ToList();
        return "read, change with " + string.Join("|", keys);
    }

    /// <summary>The names UiRpc's dispatch answers: each arm of its switch (one or two names joined by "or").</summary>
    private static List<string> Methods()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "core", "src", "Yawble.Core", "Ui", "UiRpc.cs"));
        var from = text.IndexOf("return method switch", StringComparison.Ordinal);
        text = text[from..text.IndexOf("\"unknown_method\"", from, StringComparison.Ordinal)];
        var arm = new Regex("""^\s*"([A-Za-z.]+)"(?:\s+or\s+"([A-Za-z.]+)")?\s*=>""", RegexOptions.Multiline);
        var names = new List<string>();
        foreach (Match m in arm.Matches(text))
        {
            names.Add(m.Groups[1].Value);
            if (m.Groups[2].Success) names.Add(m.Groups[2].Value);
        }
        return names;
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "core", "src", "Yawble.Core", "Ipc", "RpcDispatcher.cs"))) return dir.FullName;
        throw new InvalidOperationException("the repository's sources were not found above " + AppContext.BaseDirectory);
    }
}
