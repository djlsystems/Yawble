using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Provenance;

/// <summary>
/// The audit keeps changes only. Every call the core dispatches is either a read (AuditLog.IsReadOnly) or one of the
/// changes listed here; a new call that is neither fails this test, so whoever adds it decides. Without that, a screen's
/// poll whose name did not end in a read verb filled the audit (monitor.codeEvents wrote about one row a second).
/// </summary>
public class AuditClassificationTests
{
    /// <summary>The calls that change something, and so are audited.</summary>
    private static readonly HashSet<string> Changes = new(StringComparer.Ordinal)
    {
        "agentProfiles.changeBase",
        "agentProfiles.delete",
        "agentProfiles.duplicate",
        "agentProfiles.setDefaultModel",
        "agentProfiles.update",
        // The person lets Yawble read GitHub Copilot's own sign-in (macOS asks them).
        "agents.allowSignInRead",
        "agents.install",
        "agents.setDefaultModel",
        "agents.signIn",
        "agents.stopTest",
        "agents.test",
        "agents.update",
        "alerts.dismiss",
        // The Kill Switch: every team paused and every run stopped.
        "computer.killSwitch",
        "computer.killSwitchOn",
        "backlog.add",
        "backlog.archive",
        "backlog.attach",
        "app.setTeamTiles",
        "app.setTeamsView",
        "app.setTeamsSort",
        "app.setMembersView",
        "app.setMembersSort",
        "backlog.detach",
        "backlog.delete",
        "backlog.dispatch",
        "backlog.dispatchNew",
        "backlog.edit",
        "backlog.move",
        "backlog.position",
        "backlog.restore",
        "board.clearDone",
        "board.comment",
        "board.edit",
        "board.move",
        "board.restore",
        "bus.answer",
        "bus.closeDeliverable",
        "bus.closeObsolete",
        "bus.deliverableExtend",
        "goals.save", "goals.delete", "goals.assign",
        "bus.nudgeDeliverable",
        "bus.openPath",
        "bus.replyBlocked",
        "bus.stopDeliverable",
        "bus.tellManager",
        "bus.usageHoldResume",
        "companion.decideAction",
        "companion.decidePairing",
        "companion.revoke",
        "concierge.delete",
        "concierge.rename",
        "concierge.send",
        "concierge.setDefaults", "concierge.notesRestore",
        "concierge.setTeam",
        "concierge.setWatch",
        "concierge.stop",
        "concierge.unwatch",
        "concierge.planStop",
        "credentials.remove",
        "credentials.setAnthropicApiKey",
        "credentials.setClaudeSetupToken",
        "credentials.setMode",
        "credentials.setXaiApiKey",
        "credentials.setYawbleAgentKey",
        "docs.delete",
        "docs.folder",
        "docs.mkdir",
        "docs.moveToBacklog",
        "docs.rename",
        "docs.upload",
        "docs.write",
        "folder.answer",
        "git.askTeam",
        "git.branchRealign",
        "git.branchRestart",
        "git.branchRestore",
        "git.branchBackupDelete",
        "git.bringCurrent",
        "git.deleteBranches",
        "git.fetch",
        "git.install",
        "git.merge",
        "git.sync",
        "guardrail.start",
        "guardrail.stop",
        "hostTerminal.start",
        // A moved team's scripts stop reading a renamed integration under its old name.
        "integrations.aliasRemove",
        // The person chooses the file of a CLI that Yawble then runs.
        "integrations.choosePath",
        "integrations.apiDeleteRule",
        "integrations.apiEnable",
        "integrations.apiRemove",
        "integrations.apiSave",
        "integrations.approve",
        "integrations.emailEnable",
        "integrations.emailPolicySet",
        "integrations.emailRemove",
        "integrations.emailSave",
        "integrations.connectionRemove",
        "integrations.connectionSave",
        "integrations.connectionTest",
        "integrations.decline",
        "integrations.deleteRule",
        "integrations.deleteWatch",
        "integrations.discover",
        "integrations.discoverCancel",
        "integrations.enable",
        "integrations.mcpDeleteRule",
        "integrations.mcpEnable",
        "integrations.mcpImport",
        "integrations.mcpRemove",
        "integrations.mcpSave",
        "integrations.mcpSaveRule",
        "integrations.mcpSignIn",
        "integrations.oauthDiscover",
        "integrations.oauthSignIn",
        "integrations.openLogin",
        "integrations.remove",
        "integrations.runWatch",
        "integrations.saveChecklist",
        "integrations.saveRule",
        "integrations.saveWatch",
        "integrations.setupNote",
        "integrations.websiteSignIn",
        "integrations.websiteSignInDone",
        "link.cancel",
        // Clearing how the last attach request ended, once the person read it.
        "link.dismissEnded",
        "link.forget",
        "link.pair",
        "link.setAllows",
        // Signed calls: a device approved, denied or removed, a person's access, the signing mode; and a browser's request to enrol.
        "link.approveDevice", "link.denyDevice", "link.allowDeniedDevice", "link.removeDevice", "link.setDeviceAccess", "link.setSigning",
        // The window's answer to a Yuri call from a browser not approved yet.
        "link.answerYuriRequest",
        // Org actions: trusting a re-pinned key, the notice's OK or Not now, the setting, an Ask me first's answer.
        "link.trustActionKey", "link.dismissActionKey", "link.setOrgActions", "link.answerOrgAction",
        "device.enroll",
        "device.remove",
        "logs.prune",
        "logs.setRetention",
        "members.add",
        "members.remove",
        "members.update",
        "members.handOver",
        "network.answer",
        "ops.backupNow",
        // Run anyway through a kernel memory hold.
        "ops.kernelMemoryOverride",
        "ops.restore",
        "ops.setKeepDaily",
        "policy.addTeamFolder",
        "policy.removeTeamFolder",
        "policy.removeTeamHost", "policy.addTeamHost",
        "policy.saveGlobal",
        "policy.saveLoosen",
        "policy.saveOverride",
        "roles.remove",
        "roles.save",
        "runs.stop",
        "skills.delete",
        "skills.restore",
        "skills.save",
        // Scripts: a new one, a saved version, a restore, a run from the editor, a stop, its settings, a delete, a copy
        // for another team, one made from a file, and the answer to a Manager's proposal.
        "scripts.create", "scripts.save", "scripts.restore", "scripts.run", "scripts.stop", "scripts.settings", "scripts.delete",
        "scripts.duplicate", "scripts.import", "scripts.proposalAnswer", "scripts.enable", "scripts.disable",
        // Settings > Scripts: whether a script's tell may go to another team, and how many script runs go at once.
        "scripts.setAppSettings",
        // The code concierge: a message to it (a turn that edits the working files), a stop, an undo, and its agent.
        "scripts.codeSend", "scripts.codeStop", "scripts.codeUndo", "scripts.codeAgent",
        // A script's Explain words written again by an agent, at the person's click.
        "scripts.explainRefresh",
        // A Debug run from the editor (its stop is scripts.stop; its steps and the breakpoints are not recorded).
        "scripts.debugStart",
        // An entry's Always allow switch turned on or off ("on"); without "on" it only shows what it would cover.
        "tasks.alwaysAllow",
        "tasks.approve",
        "tasks.cancel",
        "tasks.decline",
        "tasks.delete",
        "tasks.revoke",
        "tasks.runNow",
        "tasks.save",
        // Stopping a running host run (its process tree killed) or taking a queued one out of the queue.
        "tasks.stop",
        "teams.addApproval",
        "teams.addRepo",
        "teams.archive",
        // The New team dialog's checks and suggestions use the person's own git and gh.
        "teams.checkRepos",
        "teams.create",
        "teams.githubRepos",
        "teams.exportTeam",
        "teams.importPreview",
        "teams.importCheckPassphrase",
        "teams.importApply",
        // The background export and import: starting one, cancelling it and dismissing its result.
        "teams.exportStart",
        "teams.importStart",
        "teams.backgroundOp.cancel",
        "teams.backgroundOp.dismiss",
        // Team Settings > Data's clean-up of an idle member's temp folders, profiles and worktrees.
        "teams.dataCleanup",
        "teams.dataRemoveMemberFolder",
        "teams.dataRemoveHomeEntry",
        "teams.delete",
        "teams.generateNames",
        "teams.localhost",
        "teams.allowHiring",
        // Read the web: turning it on or off, and the passthrough hosts the person adds and removes.
        "teams.readWeb",
        "teams.addReadWebPassthrough",
        "teams.removeReadWebPassthrough",
        "teams.makeMain",
        // A team's key changed (its old key kept as an alias), and the one-time notice of the keys the update gave dismissed.
        "teams.setKey",
        "teams.releaseKey",
        "teams.keyClashes.recheck",
        "teams.dismissKeyNotice",
        "teams.readyLink",
        "teams.readyKeepValue",
        // The things to know about a move that brought the team here, dismissed for good.
        "teams.moveNotesDismiss",
        // The Connections and integrations a move made here, removed again.
        "teams.moveRemoveCreated",
        // The person compared the key code of a move with secrets: Same or Not the same (the row holds no code).
        "teams.moveKeyAnswer",
        // The send question of a move with secrets answered, and a compared computer forgotten.
        "teams.moveSecretsAnswer",
        "teams.movePeerForget",
        // A move without a package check allowed or stopped, and the row of a failed check dismissed.
        "teams.moveUncheckedAnswer",
        "teams.moveFailureDismiss",
        // A team renamed (its key, folder and branches stay).
        "teams.rename",
        // The release setup checklist: Check again runs the check task (asked as any program), and its line action updates the checkout.
        "teams.releaseCheckAgain",
        "teams.releaseUpdateCheckout",
        "teams.pause",
        "teams.drain",
        "teams.cancelDrain",
        "teams.stopDrainWork",
        "teams.push",
        "teams.removeApproval",
        "teams.removeRepo",
        "teams.reset",
        "teams.resume",
        "teams.setDefaults",
        "teams.setEnv",
        "teams.setHireList",
        "teams.setRepo",
        "teams.setRepoOrigin",
        "teams.setRepoPullRequests",
        "teams.syncToBase",
        "teams.unarchive",
        "teams.deliverableExpiry",
        "terminal.openInteractive",
        "terminal.stop",
        "tools.checkAgain",
        "tools.install",
        "tools.notNow",
        "triggers.delete",
        "triggers.runNow",
        "triggers.save",
        "updates.download",
        "updates.installer",
        "updates.setAuto",
        "updates.setAutoRestart",
        "updates.autoNotNow",
        "updates.autoRestartNow",
        "updates.autoBegin",
        "updates.autoDismiss",
    };

    /// <summary>Quoted dotted strings in a dispatch switch that are not calls (hosts in a lookup).</summary>
    private static readonly HashSet<string> NotCalls = new(StringComparer.Ordinal)
    {
        "api.nuget.org", "registry.npmjs.org",
        // What a script run asks of its own gateway (Scripts/ScriptBus.cs, ScriptCalls.cs): not calls a person or a client makes.
        "run.start", "run.end", "saved.set", "call.poll", "integration.call", "hostTask.run", "heavyWork.begin", "heavyWork.end",
        // ...and what a Debug run's helper asks of it.
        "debug.start", "debug.paused", "debug.resumed", "debug.next", "debug.result", "debug.breakpoints",
        // The cloud site's org action messages on the link socket (Link/CloudLink.cs, ActionDeliveryClient.cs): message
        // types, not calls; nothing a person or a client calls by these names.
        "action.key", "action.cancel", "action.result.ack",
    };

    /// <summary>
    /// Every name the core's sources dispatch on: <c>"a.b" =&gt;</c> switch arms, <c>case "a.b":</c> labels, and the
    /// routes added to a route table (<c>routes.Read("a.b",</c>, <c>routes.Change(</c>, <c>routes.ReadOrSet(</c>).
    /// </summary>
    private static IReadOnlyList<string> DispatchedCalls()
    {
        var src = Path.Combine(Binaries.RepoRoot, "core", "src", "Yawble.Core");
        var arm = new Regex("""(?:(?:^\s*|case\s+)"([a-z][A-Za-z]*(?:\.[a-z][A-Za-z]*)+)"\s*(?:=>|:)|\broutes\.(?:Read|Change|ReadOrSet)\(\s*"(?<route>[a-z][A-Za-z]*(?:\.[a-z][A-Za-z]*)+)")""", RegexOptions.Multiline);
        return Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => arm.Matches(File.ReadAllText(f)).Select(m => m.Groups["route"].Success ? m.Groups["route"].Value : m.Groups[1].Value))
            .Where(n => !NotCalls.Contains(n))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    [Fact]
    public void EveryDispatchedCall_IsEitherARead_OrAListedChange()
    {
        var calls = DispatchedCalls();
        Assert.True(calls.Count > 200, $"the scan found only {calls.Count} calls; has the dispatch syntax changed?");
        var unclassified = calls.Where(c => !AuditLog.IsReadOnly(c) && !Changes.Contains(c)).ToList();
        Assert.True(unclassified.Count == 0,
            "Calls that are neither a read nor a listed change: " + string.Join(", ", unclassified)
            + ". If the call only reads, add it to AuditLog.ReadMethods (and delete its rows in a migration); if it changes something, add it to Changes here.");
        var bothWays = Changes.Where(AuditLog.IsReadOnly).ToList();
        Assert.True(bothWays.Count == 0, "Listed as changes but read-only by name: " + string.Join(", ", bothWays));
    }

    [Theory]
    [InlineData("monitor.snapshot")]
    [InlineData("monitor.codeEvents")]
    [InlineData("monitor.readWeb")]
    [InlineData("teams.readWebSites")]
    [InlineData("teams.exportEstimate")]
    [InlineData("teams.dataDiagnostics")]
    [InlineData("teams.dataCleanupStatus")]
    [InlineData("teams.secretsManifest")]
    [InlineData("teams.moveRemovePreview")]
    [InlineData("logs.tail")]
    [InlineData("logs.untail")]
    [InlineData("org.summary.watch")]
    [InlineData("org.summary.unwatch")]
    [InlineData("integrations.calls")]
    [InlineData("integrations.taskRuns")]
    [InlineData("integrations.mcpParse")]
    [InlineData("integrations.mcpImportScan")]
    [InlineData("integrations.mcpCheck")]
    [InlineData("integrations.aliases")]
    [InlineData("integrations.setupLook")]
    [InlineData("integrations.linkTarget")]
    [InlineData("agents.resolveModel")]
    [InlineData("deliverables.list")]
    [InlineData("deliverables.get")]
    [InlineData("uploads.begin")]
    [InlineData("uploads.chunk")]
    [InlineData("uploads.cancel")]
    [InlineData("runs.processes")]
    [InlineData("runs.cloudPace")]
    public void TheScreensPollsAndLookups_AreNotAudited(string method)
    {
        var dir = Directory.CreateTempSubdirectory("yawble-audit-").FullName;
        try
        {
            var cs = $"Data Source={Path.Combine(dir, "yawble.db")};Pooling=False";
            Yawble.Core.Tests.Bus.TemplateDb.CopyTo(Path.Combine(dir, "yawble.db"));
            var audit = new AuditLog(cs);
            audit.Record(new Actor("app", "person"), method, new System.Text.Json.Nodes.JsonObject { ["team"] = "web" }, "done");
            audit.Record(new Actor("app", "person"), "teams.pause", new System.Text.Json.Nodes.JsonObject { ["team"] = "web" }, "done");
            using var c = new SqliteConnection(cs);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT group_concat(method) FROM audit_log;";
            Assert.Equal("teams.pause", cmd.ExecuteScalar() as string);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
