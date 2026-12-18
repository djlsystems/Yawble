using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Link;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The org's reservation of team keys and branch parts (KeyReservations): linked, a key edit and a rename ask the org first;
/// unlinked or offline they save unconfirmed and a connect confirms every unconfirmed team in one batch; a clash is recorded and
/// changes nothing; detaching keeps the keys. Fakes only: a fake org and a fake link socket.
/// </summary>
public class KeyReservationsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeOrg : ITeamKeyReservations
    {
        public bool Online { get; set; } = true;
        public List<(string Why, TeamKeyClaim Claim)> Reserved { get; } = [];
        public List<IReadOnlyList<TeamKeyClaim>> Batches { get; } = [];
        public Dictionary<string, TeamKeyClash> ClashOn { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<(Guid Uid, string Key)> Released { get; } = [];
        public List<Guid> Deleted { get; } = [];
        public string? ReleaseRefusal { get; set; }

        public Task<TeamKeyReleaseResult> ReleaseKeyAsync(Guid teamUid, string key, CancellationToken ct)
        {
            if (!Online) return Task.FromResult(TeamKeyReleaseResult.NotAsked);
            if (ReleaseRefusal is not null) return Task.FromResult(new TeamKeyReleaseResult(true, false, ReleaseRefusal));
            Released.Add((teamUid, key));
            return Task.FromResult(new TeamKeyReleaseResult(true, true, null));
        }

        public Task<bool> DeleteTeamAsync(Guid teamUid, CancellationToken ct)
        {
            if (!Online) return Task.FromResult(false);
            Deleted.Add(teamUid);
            return Task.FromResult(true);
        }

        public Task<bool> ReserveAsync(Guid teamUid, string key, CancellationToken ct) => Task.FromResult(false);

        /// <summary>Values another team of the org holds, as a key or an old key.</summary>
        public HashSet<string> HeldByOtherTeam { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<bool> ReserveAsync(TeamKeyClaim claim, string why, CancellationToken ct)
        {
            if (!Online) return Task.FromResult(false);
            if (HeldByOtherTeam.Contains(claim.Key)) throw new TeamKeyRefusedException(claim.Key, $"{claim.Key} is held by another team", "key_taken");
            foreach (var a in claim.Aliases.Where(HeldByOtherTeam.Contains)) throw new TeamKeyRefusedException(a, $"{a} is held by another team", "alias_taken");
            Reserved.Add((why, claim));
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<TeamKeyConfirmResult>?> ConfirmAsync(IReadOnlyList<TeamKeyClaim> teams, CancellationToken ct)
        {
            if (!Online) return Task.FromResult<IReadOnlyList<TeamKeyConfirmResult>?>(null);
            Batches.Add(teams);
            IReadOnlyList<TeamKeyConfirmResult> results = [.. teams.Select(t =>
            {
                var clashes = new List<TeamKeyClash>();
                if (ClashOn.TryGetValue(t.Key, out var c)) clashes.Add(c);
                clashes.AddRange(t.Aliases.Where(HeldByOtherTeam.Contains).Select(a => new TeamKeyClash("alias_taken", "alias", a.ToUpperInvariant(), Guid.NewGuid().ToString("D"), "key", null)));
                return new TeamKeyConfirmResult(t.Uid, clashes.Count == 0, clashes);
            })];
            return Task.FromResult<IReadOnlyList<TeamKeyConfirmResult>?>(results);
        }
    }

    private static async Task<(BusEngine Engine, TempDb Db)> StartAsync(FakeOrg org)
    {
        var db = new TempDb();
        var engine = new BusEngine(new BusStore(db.ConnectionString), new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false }) { KeyReservations = org };
        await engine.StartAsync(Ct);
        return (engine, db);
    }

    [Fact]
    public async Task Offline_SavesUnconfirmed_AndTheConnectConfirmsEveryUnconfirmedTeamInOneBatch()
    {
        var org = new FakeOrg { Online = false };
        var (engine, db) = await StartAsync(org);
        await using var _ = engine; using var __ = db;
        var eng = await engine.CreateTeamAsync("Engineering", "Manager", "claude", null, Ct);
        var web = await engine.CreateTeamAsync("Web Platform", "Manager", "claude", null, Ct);
        await engine.SetTeamKeyAsync(web, "WEB", Ct);
        await engine.RenameTeamAsync(eng, "Core Engineering", Ct);

        Assert.All(await engine.TeamKeysAsync(Ct), t => Assert.False(t.KeyConfirmed));
        Assert.Equal(0, await engine.ConfirmTeamKeysAsync(Ct)); // still offline: nothing changes
        Assert.All(await engine.TeamKeysAsync(Ct), t => Assert.False(t.KeyConfirmed));

        org.Online = true;
        Assert.Equal(2, await engine.ConfirmTeamKeysAsync(Ct));
        var batch = Assert.Single(org.Batches);
        Assert.Equal(2, batch.Count);
        Assert.Contains(batch, c => c.Key == "WEB" && c.BranchPart == "web-platform" && c.Aliases.Count == 1);
        Assert.Contains(batch, c => c.BranchPart == "engineering"); // a rename keeps the team's branches
        Assert.All(await engine.TeamKeysAsync(Ct), t => Assert.True(t.KeyConfirmed));
        Assert.Empty(await engine.TeamKeyClashesAsync(Ct));
        Assert.Equal(0, await engine.ConfirmTeamKeysAsync(Ct)); // nothing left to confirm
        Assert.Single(org.Batches);
    }

    [Fact]
    public async Task Linked_AKeyEditAndARename_AskTheOrgFirst_AndStayConfirmed()
    {
        var org = new FakeOrg();
        var (engine, db) = await StartAsync(org);
        await using var _ = engine; using var __ = db;
        var id = await engine.CreateTeamAsync("Engineering", "Manager", "claude", null, Ct);
        await engine.ConfirmTeamKeysAsync(Ct);

        var row = await engine.SetTeamKeyAsync(id, "core", Ct);
        Assert.True(row.KeyConfirmed);
        var (why, claim) = Assert.Single(org.Reserved, r => r.Why == "key");
        Assert.Equal("CORE", claim.Key);
        Assert.Contains("ENG", claim.Aliases); // the key until now travels as an old key

        await engine.RenameTeamAsync(id, "Platform", Ct);
        Assert.Contains(org.Reserved, r => r.Why == "rename" && r.Claim.BranchPart == "engineering");
        Assert.True((await engine.TeamKeysAsync(Ct)).Single().KeyConfirmed);
    }

    [Fact]
    public async Task AClashOnReconnect_IsRecorded_AndNothingChangesSilently()
    {
        var org = new FakeOrg { Online = false };
        var (engine, db) = await StartAsync(org);
        await using var _ = engine; using var __ = db;
        var id = await engine.CreateTeamAsync("Engineering", "Manager", "claude", null, Ct);
        var before = (await engine.TeamKeysAsync(Ct)).Single();
        var told = 0;
        engine.KeyClashesChanged += () => told++;
        org.Online = true;
        org.ClashOn[before.Key] = new TeamKeyClash("key_taken", "key", before.Key, Guid.NewGuid().ToString("D"), "key", "Other PC");

        Assert.Equal(0, await engine.ConfirmTeamKeysAsync(Ct));

        var after = (await engine.TeamKeysAsync(Ct)).Single();
        Assert.Equal(before.Key, after.Key); // no silent change
        Assert.Equal(before.Aliases, after.Aliases);
        Assert.False(after.KeyConfirmed);
        var clash = Assert.Single(await engine.TeamKeyClashesAsync(Ct));
        Assert.Equal(before.Uid, clash.TeamUid);
        Assert.Equal(("key_taken", before.Key, "Other PC"), (clash.Clash.Reason, clash.Clash.Value, clash.Clash.HeldByComputer));
        Assert.Equal(1, told);

        // The clash is freed on the site: the next confirm confirms the team and the clash disappears.
        org.ClashOn.Clear();
        Assert.Equal(1, await engine.ConfirmTeamKeysAsync(Ct));
        Assert.Empty(await engine.TeamKeyClashesAsync(Ct));
        Assert.True((await engine.TeamKeysAsync(Ct)).Single().KeyConfirmed);
        Assert.Equal(2, told);
    }

    [Fact]
    public async Task ANewKeyOrANewName_AsksTheOrgAgain_SettlesTheClash_AndTellsTheWindow()
    {
        var org = new FakeOrg { Online = false };
        var (engine, db) = await StartAsync(org);
        await using var _ = engine; using var __ = db;
        var web = await engine.CreateTeamAsync("Web Platform", "Manager", "claude", null, Ct);
        var billing = await engine.CreateTeamAsync("Billing", "Manager", "claude", null, Ct);
        var keys = await engine.TeamKeysAsync(Ct);
        var webKey = keys.Single(k => k.TeamId == web).Key;
        var billingKey = keys.Single(k => k.TeamId == billing).Key;
        org.Online = true;
        org.ClashOn[webKey] = new TeamKeyClash("key_taken", "key", webKey, Guid.NewGuid().ToString("D"), "key", "Other PC");
        org.ClashOn[billingKey] = new TeamKeyClash("key_taken", "key", billingKey, Guid.NewGuid().ToString("D"), "key", null);
        await engine.ConfirmTeamKeysAsync(Ct);
        Assert.Equal(2, (await engine.TeamKeyClashesAsync(Ct)).Count);
        var told = 0;
        engine.KeyClashesChanged += () => told++;

        // A new key (the org holds it as asked): that team's clash is gone, the other stays.
        var row = await engine.SetTeamKeyAsync(web, "WEBP", Ct);
        Assert.True(row.KeyConfirmed);
        var left = Assert.Single(await engine.TeamKeyClashesAsync(Ct));
        Assert.Equal(billingKey, left.Clash.Value);
        Assert.Equal(1, told);

        // A new name asks again too; the claim the org clashes on is still there, so the clash stays and the team stays unconfirmed.
        await engine.RenameTeamAsync(billing, "Invoicing", Ct);
        Assert.Single(await engine.TeamKeyClashesAsync(Ct));
        Assert.False((await engine.TeamKeysAsync(Ct)).Single(k => k.TeamId == billing).KeyConfirmed);
        org.ClashOn.Clear();
        await engine.RenameTeamAsync(billing, "Invoices", Ct);
        Assert.Empty(await engine.TeamKeyClashesAsync(Ct));
        Assert.True((await engine.TeamKeysAsync(Ct)).Single(k => k.TeamId == billing).KeyConfirmed);
    }

    [Fact]
    public async Task ANewKeyOffline_KeepsTheClash_UntilTheNextConfirm()
    {
        var org = new FakeOrg { Online = false };
        var (engine, db) = await StartAsync(org);
        await using var _ = engine; using var __ = db;
        var id = await engine.CreateTeamAsync("Engineering", "Manager", "claude", null, Ct);
        var key = (await engine.TeamKeysAsync(Ct)).Single().Key;
        org.Online = true;
        org.ClashOn[key] = new TeamKeyClash("key_taken", "key", key, Guid.NewGuid().ToString("D"), "key", null);
        await engine.ConfirmTeamKeysAsync(Ct);
        org.Online = false;
        org.ClashOn.Clear();

        var row = await engine.SetTeamKeyAsync(id, "CORE", Ct);

        Assert.False(row.KeyConfirmed);
        Assert.Empty(await engine.TeamKeyClashesAsync(Ct)); // the key it clashed on is no longer the team's: the clash goes at once
        org.Online = true;
        Assert.Equal(1, await engine.ConfirmTeamKeysAsync(Ct));
        Assert.Empty(await engine.TeamKeyClashesAsync(Ct));
    }

    [Fact]
    public async Task ReleaseAnOldKey_FreesItInTheOrgFirst_AndOfflineKeepsIt()
    {
        var org = new FakeOrg();
        var (engine, db) = await StartAsync(org);
        await using var _ = engine; using var __ = db;
        var id = await engine.CreateTeamAsync("Engineering", "Manager", "claude", null, Ct);
        await engine.SetTeamKeyAsync(id, "CORE", Ct);
        await engine.SetTeamKeyAsync(id, "PLAT", Ct);
        var uid = Guid.Parse((await engine.TeamKeysAsync(Ct)).Single().Uid);
        Assert.Equal(["ENG", "CORE"], (await engine.TeamKeysAsync(Ct)).Single().Aliases);

        // Offline: refused and nothing is lost.
        org.Online = false;
        Assert.Equal("offline", (await Assert.ThrowsAsync<BusRefusal>(() => engine.ReleaseTeamKeyAsync(id, "core", Ct))).Code);
        Assert.Equal(["ENG", "CORE"], (await engine.TeamKeysAsync(Ct)).Single().Aliases);

        // The current key is not an old key; an unknown one is not held.
        org.Online = true;
        Assert.Equal("current_key", (await Assert.ThrowsAsync<BusRefusal>(() => engine.ReleaseTeamKeyAsync(id, "PLAT", Ct))).Code);
        Assert.Equal("not_held", (await Assert.ThrowsAsync<BusRefusal>(() => engine.ReleaseTeamKeyAsync(id, "NOPE", Ct))).Code);
        Assert.Empty(org.Released);

        // The org refuses: the old key stays.
        org.ReleaseRefusal = "bad_key";
        await Assert.ThrowsAsync<BusRefusal>(() => engine.ReleaseTeamKeyAsync(id, "CORE", Ct));
        Assert.Equal(["ENG", "CORE"], (await engine.TeamKeysAsync(Ct)).Single().Aliases);

        // Linked: the org frees it, then it leaves the team; its clash leaves with it.
        org.ReleaseRefusal = null;
        await engine.RecordToldKeyClashAsync(uid.ToString("D"), new TeamKeyClash("alias_taken", "alias", "CORE", Guid.NewGuid().ToString("D"), "key", null), Ct);
        var row = await engine.ReleaseTeamKeyAsync(id, "core", Ct);
        Assert.Equal(["ENG"], row.Aliases);
        Assert.Equal((uid, "CORE"), Assert.Single(org.Released));
        Assert.Empty(await engine.TeamKeyClashesAsync(Ct));
    }

    [Fact]
    public async Task DeleteTeam_FreesTheKeysInTheOrg_AndOfflineAsksAgainOnTheNextLink()
    {
        var org = new FakeOrg();
        var (engine, db) = await StartAsync(org);
        await using var _ = engine; using var __ = db;
        var linked = await engine.CreateTeamAsync("Billing", "Manager", "claude", null, Ct);
        var linkedUid = Guid.Parse((await engine.TeamKeysAsync(Ct)).Single().Uid);
        await engine.DeleteTeamAsync("Billing", Ct);
        Assert.Equal(linkedUid, Assert.Single(org.Deleted));
        Assert.Empty(await Task.Run(() => engine.TeamKeysAsync(Ct)));
        Assert.Equal(0, await engine.FlushTeamKeyDeletesAsync(Ct)); // nothing left to tell

        org.Online = false;
        await engine.CreateTeamAsync("Ops", "Manager", "claude", null, Ct);
        var offlineUid = Guid.Parse((await engine.TeamKeysAsync(Ct)).Single().Uid);
        await engine.DeleteTeamAsync("Ops", Ct); // the delete goes through; the org is told later
        Assert.Single(org.Deleted);
        org.Online = true;
        await engine.ConfirmTeamKeysAsync(Ct); // the next link
        Assert.Equal([linkedUid, offlineUid], org.Deleted);
        Assert.Equal(0, await engine.FlushTeamKeyDeletesAsync(Ct));
        Assert.Equal(2, org.Deleted.Count);
    }

    [Fact]
    public async Task TheLinkReservations_SendReleaseAndDelete_AndReadTheirAnswers()
    {
        var link = new LinkTeamKeyReservations { Timeout = TimeSpan.FromSeconds(5) };
        var sent = new List<JsonObject>();
        link.Connected(m =>
        {
            sent.Add(m);
            var type = m["type"]!.GetValue<string>();
            link.Handle(type == LinkTeamKeyReservations.ReleaseType
                ? new JsonObject { ["type"] = LinkTeamKeyReservations.ReleasedType, ["id"] = m["id"]!.GetValue<string>(), ["ok"] = false, ["reason"] = "current_key" }
                : new JsonObject { ["type"] = LinkTeamKeyReservations.DeletedType, ["id"] = m["id"]!.GetValue<string>(), ["ok"] = true });
            return Task.CompletedTask;
        });
        var uid = Guid.NewGuid();
        var released = await link.ReleaseKeyAsync(uid, "OLDK", Ct);
        Assert.Equal((true, false, "current_key"), (released.Answered, released.Ok, released.Reason));
        Assert.Equal(("team.keys.release", uid.ToString("D"), "OLDK"), (sent[0]["type"]!.GetValue<string>(), sent[0]["uid"]!.GetValue<string>(), sent[0]["key"]!.GetValue<string>()));
        Assert.True(await link.DeleteTeamAsync(uid, Ct));
        Assert.Equal("team.keys.delete", sent[1]["type"]!.GetValue<string>());

        link.Disconnected();
        Assert.False((await link.ReleaseKeyAsync(uid, "OLDK", Ct)).Answered);
        Assert.False(await link.DeleteTeamAsync(uid, Ct));
    }

    [Fact]
    public async Task Detach_KeepsEveryKey_AndLaterEditsSaveUnconfirmed()
    {
        var org = new FakeOrg();
        var (engine, db) = await StartAsync(org);
        await using var _ = engine; using var __ = db;
        var id = await engine.CreateTeamAsync("Engineering", "Manager", "claude", null, Ct);
        await engine.SetTeamKeyAsync(id, "CORE", Ct);
        var before = (await engine.TeamKeysAsync(Ct)).Single();

        engine.KeyReservations = LocalTeamKeyReservations.Instance; // what a detached computer has

        var kept = (await engine.TeamKeysAsync(Ct)).Single();
        Assert.Equal((before.Key, before.Uid, before.KeyConfirmed), (kept.Key, kept.Uid, kept.KeyConfirmed));
        Assert.Equal(before.Aliases, kept.Aliases);
        var edited = await engine.SetTeamKeyAsync(id, "NEXT", Ct);
        Assert.False(edited.KeyConfirmed);
        Assert.Contains("CORE", edited.Aliases);
        Assert.Equal(0, await engine.ConfirmTeamKeysAsync(Ct)); // nobody to ask
    }

    // ---------------------------------------------------------------- over the link's messages

    [Fact]
    public async Task TheLinkReservations_SendTheContractMessages_AndReadItsAnswers()
    {
        var link = new LinkTeamKeyReservations { Timeout = TimeSpan.FromSeconds(5) };
        var sent = new List<JsonObject>();
        link.Connected(m =>
        {
            sent.Add(m);
            var id = m["id"]!.GetValue<string>();
            var team = m["type"]!.GetValue<string>() == LinkTeamKeyReservations.ReserveType ? m["team"]!["key"]!.GetValue<string>() : null;
            link.Handle(team == "TAKEN"
                ? new JsonObject
                {
                    ["type"] = LinkTeamKeyReservations.ReservedType, ["id"] = id, ["ok"] = false, ["reason"] = "key_taken",
                    ["refusals"] = new JsonArray(new JsonObject { ["reason"] = "key_taken", ["kind"] = "key", ["value"] = "TAKEN",
                        ["heldBy"] = new JsonObject { ["teamUid"] = "u2", ["as"] = "key", ["computer"] = "Other PC" } }),
                }
                : m["type"]!.GetValue<string>() == LinkTeamKeyReservations.ConfirmType
                    ? new JsonObject
                    {
                        ["type"] = LinkTeamKeyReservations.ConfirmedType, ["id"] = id, ["ok"] = true,
                        ["teams"] = new JsonArray(new JsonObject { ["uid"] = m["teams"]![0]!["uid"]!.GetValue<string>(), ["confirmed"] = false,
                            ["clashes"] = new JsonArray(new JsonObject { ["reason"] = "part_taken", ["kind"] = "part", ["value"] = "eng",
                                ["heldBy"] = new JsonObject { ["teamUid"] = "u3", ["as"] = "part", ["computer"] = null } }) }),
                    }
                    : new JsonObject { ["type"] = LinkTeamKeyReservations.ReservedType, ["id"] = id, ["ok"] = true, ["refusals"] = new JsonArray() });
            return Task.CompletedTask;
        });
        var uid = Guid.NewGuid();

        Assert.True(await link.ReserveAsync(new TeamKeyClaim(uid, "ENG", ["OLD"], "yawble-eng"), "rename", Ct));
        var reserve = sent[0];
        Assert.Equal("team.keys.reserve", reserve["type"]!.GetValue<string>());
        Assert.Equal("rename", reserve["why"]!.GetValue<string>());
        Assert.Equal("yawble-eng", reserve["team"]!["branchPart"]!.GetValue<string>());
        Assert.Equal("OLD", reserve["team"]!["aliases"]![0]!.GetValue<string>());

        var refused = await Assert.ThrowsAsync<TeamKeyRefusedException>(() => link.ReserveAsync(new TeamKeyClaim(uid, "TAKEN", [], "x"), "key", Ct));
        Assert.Equal("key_taken", refused.Reason);

        var results = await link.ConfirmAsync([new TeamKeyClaim(uid, "ENG", [], "eng")], Ct);
        var result = Assert.Single(results!);
        Assert.False(result.Confirmed);
        Assert.Equal(("part_taken", "part", "eng"), (result.Clashes[0].Reason, result.Clashes[0].Kind, result.Clashes[0].Value));

        // Not connected (detached, or the site did not list the capability): nothing is asked.
        link.Disconnected();
        sent.Clear();
        Assert.False(await link.ReserveAsync(new TeamKeyClaim(uid, "ENG", [], "eng"), "key", Ct));
        Assert.Null(await link.ConfirmAsync([new TeamKeyClaim(uid, "ENG", [], "eng")], Ct));
        Assert.Empty(sent);
    }

    private static async Task<(BusEngine Engine, TempDb Db, List<string> Lines)> StartLoggedAsync(FakeOrg org)
    {
        var lines = new List<string>();
        var db = new TempDb();
        var engine = new BusEngine(new BusStore(db.ConnectionString), new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, Log = l => { lock (lines) lines.Add(l); } }) { KeyReservations = org };
        await engine.StartAsync(Ct);
        return (engine, db, lines);
    }

    private static TeamKeyClash OtherTeamHolds(string value, string kind) =>
        new(kind == "key" ? "key_taken" : "alias_taken", kind, value, Guid.NewGuid().ToString("D"), "key", null);

    [Fact]
    public async Task AKeyChange_DropsAnOldKeyAnotherTeamHolds_AndItsClash()
    {
        var org = new FakeOrg();
        var (engine, db, lines) = await StartLoggedAsync(org);
        await using var _ = engine; using var __ = db;
        var id = await engine.CreateTeamAsync("Engineering", "Manager", "claude", null, Ct);
        await engine.SetTeamKeyAsync(id, "CORE", Ct); // ENG is now an old key
        var uid = (await engine.TeamKeysAsync(Ct)).Single().Uid;
        await engine.RecordToldKeyClashAsync(uid, OtherTeamHolds("ENG", "alias"), Ct);
        org.HeldByOtherTeam.Add("ENG");
        var told = 0;
        engine.KeyClashesChanged += () => told++;

        var row = await engine.SetTeamKeyAsync(id, "PLAT", Ct);

        Assert.Equal("PLAT", row.Key);
        Assert.DoesNotContain("ENG", row.Aliases, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("CORE", row.Aliases);
        Assert.Empty(await engine.TeamKeyClashesAsync(Ct));
        Assert.True(told > 0);
        Assert.Contains(lines, l => l.Contains("ENG is not kept as an old key: another team in the organization has it"));
        Assert.DoesNotContain("ENG", org.Reserved.Last().Claim.Aliases);
    }

    [Fact]
    public async Task AKeyChange_DropsAnOldKeyTheOrgRefusesWithoutARecordedClash_AndReservesAgain()
    {
        var org = new FakeOrg();
        var (engine, db, lines) = await StartLoggedAsync(org);
        await using var _ = engine; using var __ = db;
        var id = await engine.CreateTeamAsync("Engineering", "Manager", "claude", null, Ct);
        await engine.SetTeamKeyAsync(id, "CORE", Ct);
        org.HeldByOtherTeam.Add("ENG");

        var row = await engine.SetTeamKeyAsync(id, "PLAT", Ct);

        Assert.Equal("PLAT", row.Key);
        Assert.True(row.KeyConfirmed);
        Assert.Equal(["CORE"], row.Aliases);
        Assert.Contains(lines, l => l.Contains("ENG is not kept as an old key"));
    }

    [Fact]
    public async Task AKeyChange_DropsTheCurrentKeyWhenTheOrgHoldsItForAnotherTeam_AndTheKeyClashGoesAtOnce()
    {
        var org = new FakeOrg();
        var (engine, db, lines) = await StartLoggedAsync(org);
        await using var _ = engine; using var __ = db;
        var id = await engine.CreateTeamAsync("Engineering", "Manager", "claude", null, Ct);
        var uid = (await engine.TeamKeysAsync(Ct)).Single().Uid;
        await engine.RecordToldKeyClashAsync(uid, OtherTeamHolds("ENG", "key"), Ct);
        org.HeldByOtherTeam.Add("ENG");

        var row = await engine.SetTeamKeyAsync(id, "PLAT", Ct);

        Assert.Equal("PLAT", row.Key);
        Assert.Empty(row.Aliases);
        Assert.Empty(await engine.TeamKeyClashesAsync(Ct));
        Assert.Contains(lines, l => l.Contains("ENG is not kept as an old key"));
    }

    [Fact]
    public async Task AKeyChange_ToAKeyTheOrgHoldsForAnotherTeam_StillRefusesKeyTaken()
    {
        var org = new FakeOrg();
        var (engine, db, _) = await StartLoggedAsync(org);
        await using var _1 = engine; using var __ = db;
        var id = await engine.CreateTeamAsync("Engineering", "Manager", "claude", null, Ct);
        org.HeldByOtherTeam.Add("PLAT");

        var e = await Assert.ThrowsAsync<BusRefusal>(() => engine.SetTeamKeyAsync(id, "PLAT", Ct));
        Assert.Equal("key_taken", e.Code);
        Assert.Equal("ENG", (await engine.TeamKeysAsync(Ct)).Single().Key);
    }

    [Fact]
    public async Task AfterAKeyChange_TheKeyClashIsGone_AndTheWindowIsTold()
    {
        var org = new FakeOrg();
        var (engine, db, _) = await StartLoggedAsync(org);
        await using var _1 = engine; using var __ = db;
        var id = await engine.CreateTeamAsync("Engineering", "Manager", "claude", null, Ct);
        await engine.ConfirmTeamKeysAsync(Ct);
        var uid = (await engine.TeamKeysAsync(Ct)).Single().Uid;
        await engine.RecordToldKeyClashAsync(uid, OtherTeamHolds("ENG", "key"), Ct);
        var told = 0;
        engine.KeyClashesChanged += () => told++;

        await engine.SetTeamKeyAsync(id, "PLAT", Ct);

        Assert.Empty(await engine.TeamKeyClashesAsync(Ct));
        Assert.True(told > 0);
    }

    [Fact]
    public async Task Recheck_AfterTheHolderReleases_ClearsTheAliasClash_AndOfflineLeavesItUnchanged()
    {
        var org = new FakeOrg();
        var (engine, db, _) = await StartLoggedAsync(org);
        await using var _1 = engine; using var __ = db;
        var id = await engine.CreateTeamAsync("Engineering", "Manager", "claude", null, Ct);
        await engine.SetTeamKeyAsync(id, "CORE", Ct);
        var uid = (await engine.TeamKeysAsync(Ct)).Single().Uid;
        org.HeldByOtherTeam.Add("ENG");
        await engine.RecordToldKeyClashAsync(uid, OtherTeamHolds("ENG", "alias"), Ct);

        org.Online = false;
        var offline = await engine.RecheckAllKeyClashesAsync(Ct);
        Assert.Equal("ENG", Assert.Single(offline).Clash.Value);

        org.Online = true;
        var still = await engine.RecheckAllKeyClashesAsync(Ct);
        Assert.Equal("ENG", Assert.Single(still).Clash.Value); // the org still holds it

        org.HeldByOtherTeam.Remove("ENG"); // the holder released it
        Assert.Empty(await engine.RecheckAllKeyClashesAsync(Ct));
        Assert.Contains("ENG", (await engine.TeamKeysAsync(Ct)).Single().Aliases);
    }

    [Fact]
    public async Task NoAnswerInTime_IsOffline()
    {
        var link = new LinkTeamKeyReservations { Timeout = TimeSpan.FromMilliseconds(50) };
        link.Connected(_ => Task.CompletedTask);
        Assert.False(await link.ReserveAsync(new TeamKeyClaim(Guid.NewGuid(), "ENG", [], "eng"), "new", Ct));
    }

    [Fact]
    public void TheLinkMessages_AreTheComputersOwn_NotCallsAndNotForwardedPushes()
    {
        // Site messages are handled by the link itself (no person, so no viewer access level): they are not RPC methods.
        foreach (var type in new[] { "team.keys.reserved", "team.keys.confirmed", "team.keys.clash", "team.keys.released", "team.keys.deleted" })
        {
            Assert.True(LinkTeamKeyReservations.IsSiteMessage(type));
            Assert.False(RemoteAccess.OnAllowList(type));
        }
        Assert.False(LinkTeamKeyReservations.IsSiteMessage("call"));
        // The hello announces the capability only when the reservations are wired; the clash push is the window's alone.
        Assert.DoesNotContain("teamKeys", CloudLink.Hello().ToJsonString());
        Assert.Contains("teamKeys", CloudLink.Hello(teamKeys: true).ToJsonString());
        Assert.Equal(RemoteAccess.Full, PushAccess.Of(BusEngine.KeyClashesEvent));
        Assert.False(CloudLink.Forwards(BusEngine.KeyClashesEvent));
    }
}
