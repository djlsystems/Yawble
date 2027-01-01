using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// A script's tell and integration calls: who may be told, the reply and its shape, attachments, the cap, a Test run,
/// and being handed the open deliverable after a restart. A temporary database, a fake bus and a fake integrations
/// service: nothing is sent anywhere.
/// </summary>
public sealed class ScriptCallsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly ScriptStore _store;
    private readonly ScriptUse _script;
    private readonly FakeTellBus _bus = new();
    private readonly FakeApi _api = new();
    private readonly FakeWaits _waits = new();
    private readonly string _docs, _photos;
    private bool _otherTeams = true;

    public ScriptCallsTests()
    {
        _store = new ScriptStore(_db.ConnectionString);
        Yawble.Core.Tests.Scripts.ScriptTestKit.OffsetUseIds(_db);
        var team = ScriptTestKit.Team(_db, "photos");
        _script = ScriptTestKit.Enabled(_store, team, "logger", "Smoke session logger", "", ScriptTestKit.Member(_db, team, "Logger"));
        _docs = Directory.CreateDirectory(Path.Combine(_db.Dir, "docs")).FullName;
        _photos = Directory.CreateDirectory(Path.Combine(_db.Dir, "granted")).FullName;
    }

    public void Dispose() => _db.Dispose();

    private ScriptCalls Calls() => new(_bus, _store, _api, _ => _docs, () => _otherTeams, _ => [_photos]) { PollEvery = TimeSpan.FromMilliseconds(10) };

    private ScriptRunContext Run(bool test = false, long? restartOf = null, JsonObject? replies = null)
    {
        var id = _store.StartRun(_script.Id, test ? "test" : "trigger:4", null, "c", test, false);
        return new ScriptRunContext(id, _store.Use(_script.Id)!, null, [], test, replies, restartOf);
    }

    private Task<JsonNode?> Tell(ScriptCalls calls, ScriptRunContext run, JsonObject args) => calls.CallAsync(run, "tell", args, _waits, Ct);

    [Fact]
    public async Task ATellToAMemberOfTheTeam_OpensADeliverable_AndWithWaitReturnsItsClosingSummary()
    {
        var calls = Calls();
        var run = Run();
        var sent = await Tell(calls, run, new JsonObject { ["member"] = "imagedetector", ["text"] = "Describe a.jpg" });
        Assert.Equal(100, sent!["deliverable"]!.GetValue<long>());
        var told = _bus.Told.Single();
        Assert.Equal(("photos", "ImageDetector"), (told.Team, told.Member));
        Assert.StartsWith($"From the script Smoke session logger of photos (script run {run.RunId}). The script goes on without waiting.\n\nDescribe a.jpg", told.Text);
        Assert.Equal("logger", told.Extra["script"]!["script"]!.GetValue<string>());
        Assert.Empty(_store.TellsOf(run.RunId)); // only a waiting tell is kept for a restart

        _bus.Outcomes[101] = [null, null, new ScriptTellOutcome(ScriptTellOutcome.Done, "A black billiard on a desk.")];
        var reply = await Tell(calls, run, new JsonObject { ["member"] = "ImageDetector", ["text"] = "Describe b.jpg", ["wait"] = true });
        Assert.Equal("A black billiard on a desk.", reply!.GetValue<string>());
        Assert.Contains("The script waits for this deliverable to end", _bus.Told[1].Text);
        Assert.Equal((1, 0), (_waits.Total, _waits.Open));
        Assert.Equal(101, _store.TellsOf(run.RunId).Single().Deliverable);
    }

    [Fact]
    public async Task ADeliverableThatFailsOrIsBlocked_OrTakesTooLong_RefusesTheTell()
    {
        var calls = Calls();
        _bus.Outcomes[100] = [new ScriptTellOutcome(ScriptTellOutcome.Blocked, "no image tool")];
        var blocked = await Assert.ThrowsAsync<ScriptRefusal>(() => Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "x", ["wait"] = true }));
        Assert.Equal("ImageDetector of photos did not finish deliverable 100 (blocked): no image tool", blocked.Message);

        _bus.Outcomes[101] = [];
        var late = await Assert.ThrowsAsync<ScriptRefusal>(() => Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "x", ["wait"] = true, ["timeoutSec"] = 0.05 }));
        Assert.Contains("did not finish deliverable 101 within", late.Message);
        Assert.Equal(0, _waits.Open);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task ClockSet_AWaitingTellIsGivenItsWholeTimeoutAndNoMore(int hours)
    {
        var clock = new SteppedTimeProvider();
        var calls = new ScriptCalls(_bus, _store, _api, _ => _docs, () => _otherTeams, _ => [_photos], clock) { PollEvery = TimeSpan.FromMilliseconds(10) };
        _bus.Outcomes[100] = [];
        var tell = Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "x", ["wait"] = true, ["timeoutSec"] = 60.0 });
        await Wait.UntilAsync(() => _waits.Open == 1, "the tell to wait");
        await clock.PolledAfterAsync(2);

        clock.Advance(TimeSpan.FromSeconds(30));
        clock.JumpWall(TimeSpan.FromHours(hours));
        await Task.WhenAny(tell, clock.PolledAfterAsync(3));
        Assert.False(tell.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(30));
        var late = await Assert.ThrowsAsync<ScriptRefusal>(() => tell.WaitAsync(TimeSpan.FromSeconds(8), Ct));
        Assert.Contains("did not finish deliverable 100 within 60 s", late.Message);
    }

    [Fact]
    public async Task WhoMayBeTold_AnAgentOfTheTeam_OrAnotherTeamsManagerWhereTheSettingAllows()
    {
        var calls = Calls();
        async Task<string> Refused(JsonObject args) => (await Assert.ThrowsAsync<ScriptRefusal>(() => Tell(calls, Run(), args))).Message;
        Assert.Equal("photos has no agent member named 'Nobody' (its agents: Manager, ImageDetector)", await Refused(new JsonObject { ["member"] = "Nobody", ["text"] = "x" }));
        Assert.Contains("names a member of the team", await Refused(new JsonObject { ["text"] = "x" }));
        Assert.Equal("a tell needs its text", await Refused(new JsonObject { ["member"] = "Manager", ["text"] = " " }));
        Assert.StartsWith("there is no team 'nowhere'. Teams: ", await Refused(new JsonObject { ["team"] = "nowhere", ["text"] = "x" }));
        Assert.Equal("a script tells another team through its Manager (Lead), not Dev", await Refused(new JsonObject { ["team"] = "engineering", ["member"] = "Dev", ["text"] = "x" }));
        Assert.Empty(_bus.Told);

        await Tell(calls, Run(), new JsonObject { ["team"] = "Engineering", ["text"] = "The build failed." });
        Assert.Equal(("engineering", "Lead"), (_bus.Told.Single().Team, _bus.Told.Single().Member));

        _otherTeams = false;
        Assert.Equal("telling another team (engineering) is turned off in Settings; nothing was sent", await Refused(new JsonObject { ["team"] = "engineering", ["text"] = "x" }));
        await Tell(calls, Run(), new JsonObject { ["member"] = "Manager", ["text"] = "still fine in its own team" });

        _bus.Refuse = new BusRefusal("archived", "the team is archived");
        Assert.Equal("the team is archived", await Refused(new JsonObject { ["member"] = "Manager", ["text"] = "x" }));
    }

    [Fact]
    public async Task AReplyShape_GoesIntoTheInstruction_TheReplyIsReadAsJson_AndAMismatchNamesTheField()
    {
        var calls = Calls();
        var shape = new JsonObject { ["tobacco"] = "string", ["confidence"] = "number", ["pipes"] = new JsonArray(new JsonObject { ["name"] = "string" }) };
        _bus.Outcomes[100] = [new ScriptTellOutcome(ScriptTellOutcome.Done, """Here it is: { "tobacco": "Net Wt 14", "confidence": 0.8, "pipes": [ { "name": "billiard" } ], "extra": 1 } """)];
        var reply = await Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "Describe", ["wait"] = true, ["reply"] = shape.DeepClone() });
        Assert.Equal(("Net Wt 14", 0.8, "billiard"), (reply!["tobacco"]!.GetValue<string>(), reply["confidence"]!.GetValue<double>(), reply["pipes"]![0]!["name"]!.GetValue<string>()));
        Assert.Contains("exactly one JSON object of this shape", _bus.Told.Single().Text);
        Assert.Contains("\"confidence\": \"number\"", _bus.Told.Single().Text);

        _bus.Outcomes[101] = [new ScriptTellOutcome(ScriptTellOutcome.Done, """{ "tobacco": "x", "confidence": "high", "pipes": [] }""")];
        var wrong = await Assert.ThrowsAsync<ScriptRefusal>(() => Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "x", ["wait"] = true, ["reply"] = shape.DeepClone() }));
        Assert.Equal("the reply does not have the shape the script asked for: reply.confidence is not a number", wrong.Message);

        _bus.Outcomes[102] = [new ScriptTellOutcome(ScriptTellOutcome.Done, "I could not see the photo.")];
        var prose = await Assert.ThrowsAsync<ScriptRefusal>(() => Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "x", ["wait"] = true, ["reply"] = shape.DeepClone() }));
        Assert.StartsWith("the reply is not the JSON the script asked for", prose.Message);

        var badShape = await Assert.ThrowsAsync<ScriptRefusal>(() => Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "x", ["reply"] = new JsonObject { ["when"] = "date" } }));
        Assert.Contains("is not string, number, boolean or any", badShape.Message);

        Assert.Equal("reply.pipes[1].name is missing", ScriptCalls.Mismatch(JsonNode.Parse("""{ "pipes": [ { "name": "a" }, {} ] }"""), new JsonObject { ["pipes"] = new JsonArray(new JsonObject { ["name"] = "string" }) }, "reply"));
        Assert.Equal("reply is not an object", ScriptCalls.Mismatch(JsonValue.Create(1), new JsonObject(), "reply"));
        Assert.Null(ScriptCalls.Mismatch(JsonNode.Parse("""{ "ok": false, "n": null }"""), new JsonObject { ["ok"] = "boolean", ["n"] = "any" }, "reply"));
    }

    [Fact]
    public async Task AnAttachment_MustBeAFileTheScriptCanRead_AndIsCopiedIntoTheToldTeamsDocuments()
    {
        var calls = Calls();
        var photo = Path.Combine(_photos, "a.jpg");
        File.WriteAllText(photo, "jpeg");
        await Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "Describe the attached photo", ["attach"] = new JsonArray(photo) });
        var copy = Directory.GetFiles(_docs, "*", SearchOption.AllDirectories).Single();
        Assert.Equal("jpeg", File.ReadAllText(copy));
        Assert.Contains(Path.GetFileName(copy), _bus.Told.Single().Text);

        async Task<string> Refused(string file) =>
            (await Assert.ThrowsAsync<ScriptRefusal>(() => Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "x", ["attach"] = new JsonArray(file) }))).Message;
        var outside = Path.Combine(_db.Dir, "secret.txt");
        File.WriteAllText(outside, "s");
        Assert.Contains("is not in a folder this script can read", await Refused(outside));
        Assert.Contains("is not in a folder this script can read", await Refused(Path.Combine(_photos, "..", "secret.txt")));
        Assert.Contains("needs the file's full path", await Refused("a.jpg"));
        Assert.Contains("there is no file", await Refused(Path.Combine(_photos, "missing.jpg")));
        Assert.Single(_bus.Told);
    }

    [Theory]
    [InlineData(0xA000000CU)] // symbolic link
    [InlineData(0xA0000003U)] // junction
    [InlineData(null)] // the tag cannot be read
    public async Task AnAttachmentThroughAFolderOrAtAFileWithALinkTag_IsRefused_AndACloudOneIsAttached(uint? tag)
    {
        var calls = Calls();
        var linked = Directory.CreateDirectory(Path.Combine(_photos, "linked")).FullName;
        var cloud = Directory.CreateDirectory(Path.Combine(_photos, "cloud")).FullName;
        File.WriteAllText(Path.Combine(linked, "behind.jpg"), "behind");
        File.WriteAllText(Path.Combine(_photos, "link.jpg"), "link");
        File.WriteAllText(Path.Combine(cloud, "photo.jpg"), "jpeg");
        bool Is(string p, string full) => string.Equals(Path.GetFullPath(p), full, StringComparison.OrdinalIgnoreCase);
        Yawble.Core.Ops.PathLinks.SeenWithReparseTag.Value = p =>
            Is(p, linked) || Is(p, Path.Combine(_photos, "link.jpg")) ? tag ?? throw new IOException("the tag cannot be read")
            : Is(p, cloud) || Is(p, Path.Combine(cloud, "photo.jpg")) ? 0x9000001A
            : null;
        try
        {
            foreach (var file in new[] { Path.Combine(linked, "behind.jpg"), Path.Combine(_photos, "link.jpg") })
            {
                var refused = await Assert.ThrowsAsync<ScriptRefusal>(() =>
                    Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "x", ["attach"] = new JsonArray(file) }));
                Assert.Contains("goes through a link, which is not followed", refused.Message);
            }
            Assert.Empty(_bus.Told);

            await Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "Describe", ["attach"] = new JsonArray(Path.Combine(cloud, "photo.jpg")) });
        }
        finally { Yawble.Core.Ops.PathLinks.SeenWithReparseTag.Value = null; }
        Assert.Equal("jpeg", File.ReadAllText(Directory.GetFiles(_docs, "*", SearchOption.AllDirectories).Single()));
        Assert.Single(_bus.Told);
    }

    [Fact]
    public async Task ATellTheBusRefuses_DeletesTheCopies_AndSendsNothing()
    {
        var calls = Calls();
        var a = Path.Combine(_photos, "a.jpg");
        var b = Path.Combine(_photos, "b.jpg");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "b");
        _bus.Refuse = new BusRefusal("archived", "the team is archived");
        var refused = await Assert.ThrowsAsync<ScriptRefusal>(() =>
            Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "x", ["attach"] = new JsonArray(a, b) }));
        Assert.Equal("the team is archived", refused.Message);
        Assert.True(Directory.Exists(Path.Combine(_docs, Yawble.Core.Ui.Attachments.Folder))); // the copies were made, then deleted
        Assert.Empty(Directory.GetFiles(_docs, "*", SearchOption.AllDirectories));
        Assert.Empty(_bus.Told);
        Assert.Equal(["a", "b"], [File.ReadAllText(a), File.ReadAllText(b)]); // the originals stay
    }

    [Fact]
    public async Task ATellToAnotherTeam_CopiesTheAttachmentIntoThatTeamsDocuments()
    {
        var engineering = Directory.CreateDirectory(Path.Combine(_db.Dir, "engineering-docs")).FullName;
        var calls = new ScriptCalls(_bus, _store, _api, t => t == "engineering" ? engineering : _docs, () => _otherTeams, _ => [_photos]);
        var log = Path.Combine(_photos, "build.log");
        File.WriteAllText(log, "error CS1002");
        await Tell(calls, Run(), new JsonObject { ["team"] = "engineering", ["text"] = "The build failed.", ["attach"] = new JsonArray(log) });

        Assert.Empty(Directory.GetFiles(_docs, "*", SearchOption.AllDirectories));
        var copy = Directory.GetFiles(engineering, "*", SearchOption.AllDirectories).Single();
        Assert.Equal(Path.Combine(engineering, Yawble.Core.Ui.Attachments.Folder), Path.GetDirectoryName(copy));
        Assert.Equal("error CS1002", File.ReadAllText(copy));
        var told = _bus.Told.Single();
        Assert.Equal(("engineering", "Lead"), (told.Team, told.Member));
        Assert.Contains("\n- " + copy, told.Text);
    }

    [Fact]
    public async Task AnAttachmentOver100MB_IsRefused_AndNothingIsCopiedOrSent()
    {
        var calls = Calls();
        var big = Path.Combine(_photos, "big.mov");
        var small = Path.Combine(_photos, "small.jpg");
        File.WriteAllText(small, "s");
        using (var f = new FileStream(big, FileMode.Create)) f.SetLength(ScriptCalls.MaxAttachmentBytes + 1); // sparse: nothing written
        var refused = await Assert.ThrowsAsync<ScriptRefusal>(() =>
            Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "x", ["attach"] = new JsonArray(small, big) }));
        Assert.Equal($"'{big}' is larger than 100 MB, the most tell attaches; nothing was sent", refused.Message);
        Assert.False(Directory.Exists(Path.Combine(_docs, Yawble.Core.Ui.Attachments.Folder)));
        Assert.Empty(_bus.Told);
        // Exactly 100 MB passes the check, but copying it would write 100 MB for real (a copy is not sparse): not tested here.
    }

    [Fact]
    public async Task MoreThan20Attachments_AreRefused_AndNothingIsCopiedOrSent()
    {
        var calls = Calls();
        var files = Enumerable.Range(1, 21).Select(i => Path.Combine(_photos, $"{i}.jpg")).ToList();
        foreach (var file in files) File.WriteAllText(file, "j");
        var refused = await Assert.ThrowsAsync<ScriptRefusal>(() =>
            Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "x", ["attach"] = new JsonArray([.. files.Select(f => (JsonNode)f)]) }));
        Assert.Equal("tell attaches 21 files; the most is 20; nothing was sent", refused.Message);
        Assert.False(Directory.Exists(Path.Combine(_docs, Yawble.Core.Ui.Attachments.Folder)));
        Assert.Empty(_bus.Told);

        await Tell(calls, Run(), new JsonObject { ["member"] = "ImageDetector", ["text"] = "x", ["attach"] = new JsonArray([.. files.Take(20).Select(f => (JsonNode)f)]) });
        Assert.Equal(20, Directory.GetFiles(_docs, "*", SearchOption.AllDirectories).Length);
        Assert.Contains("The script attached 20 files", _bus.Told.Single().Text);
    }

    [Fact]
    public void TheInstruction_PutsTheHeifNoteOnHeicHeifAndHif_InAnyCase()
    {
        var text = ScriptCalls.AttachmentsText([@"C:\d\attachments\1-a.HEIC", @"C:\d\attachments\2-b.hif", @"C:\d\attachments\3-c.heif", @"C:\d\attachments\4-d.jpg"]);
        Assert.Contains(@"- C:\d\attachments\1-a.HEIC (" + ScriptCalls.HeifNote + ")", text);
        Assert.Contains(@"- C:\d\attachments\2-b.hif (" + ScriptCalls.HeifNote + ")", text);
        Assert.Contains(@"- C:\d\attachments\3-c.heif (" + ScriptCalls.HeifNote + ")", text);
        Assert.EndsWith(@"- C:\d\attachments\4-d.jpg", text);
        Assert.Contains("copied as it is (not converted to JPEG)", ScriptCalls.HeifNote);
    }

    [Fact]
    public async Task TheCapRefusesTheNextTell()
    {
        _store.Limits(_script.Id, null, 2);
        var calls = Calls();
        var run = Run();
        await Tell(calls, run, new JsonObject { ["member"] = "Manager", ["text"] = "1" });
        await Tell(calls, run, new JsonObject { ["member"] = "Manager", ["text"] = "2" });
        var third = await Assert.ThrowsAsync<ScriptRefusal>(() => Tell(calls, run, new JsonObject { ["member"] = "Manager", ["text"] = "3" }));
        Assert.Equal("this run already sent 2 tells, the most a run of this script may send", third.Message);
        await Tell(calls, Run(), new JsonObject { ["member"] = "Manager", ["text"] = "another run counts from none" });
        Assert.Equal(3, _bus.Told.Count);
    }

    [Fact]
    public async Task ARunStartedAgainAfterARestart_IsHandedTheOpenDeliverable_OnceEach_AndADifferentTellIsSent()
    {
        var calls = Calls();
        // The interrupted run sent the same waiting tell twice on purpose (two deliverables), then the app closed.
        var interrupted = Run();
        JsonObject Describe() => new() { ["member"] = "ImageDetector", ["text"] = "Describe a.jpg", ["wait"] = true, ["timeoutSec"] = 0.05 };
        await Assert.ThrowsAsync<ScriptRefusal>(() => Tell(calls, interrupted, Describe()));
        await Assert.ThrowsAsync<ScriptRefusal>(() => Tell(calls, interrupted, Describe()));
        Assert.Equal([100L, 101L], _store.TellsOf(interrupted.RunId).Select(t => t.Deliverable));
        Assert.Equal(2, _bus.Told.Count);

        var again = Run(restartOf: interrupted.RunId);
        _bus.Outcomes[100] = [new ScriptTellOutcome(ScriptTellOutcome.Done, "first")];
        _bus.Outcomes[101] = [new ScriptTellOutcome(ScriptTellOutcome.Done, "second")];
        Assert.Equal("first", (await Tell(calls, again, Describe()))!.GetValue<string>());
        Assert.Equal("second", (await Tell(calls, again, Describe()))!.GetValue<string>());
        Assert.Equal(2, _bus.Told.Count); // nothing new was sent for either

        // A third identical tell, and one that differs, are new.
        _bus.Outcomes[102] = [new ScriptTellOutcome(ScriptTellOutcome.Done, "third")];
        Assert.Equal("third", (await Tell(calls, again, Describe()))!.GetValue<string>());
        _bus.Outcomes[103] = [new ScriptTellOutcome(ScriptTellOutcome.Done, "other")];
        var other = Describe();
        other["text"] = "Describe b.jpg";
        Assert.Equal("other", (await Tell(calls, again, other))!.GetValue<string>());
        Assert.Equal(4, _bus.Told.Count);
        // The run that started again keeps its own record, so a second restart finds them.
        Assert.Equal([100L, 101L, 102L, 103L], _store.TellsOf(again.RunId).Select(t => t.Deliverable));
    }

    [Fact]
    public async Task ATestRun_SendsNothing_AndReturnsTheMadeUpReplyForTheToldMember()
    {
        var calls = Calls();
        var run = Run(test: true, replies: new JsonObject { ["ImageDetector"] = new JsonObject { ["tobacco"] = "made up" }, ["Manager"] = "ok" });
        var shaped = await Tell(calls, run, new JsonObject { ["member"] = "ImageDetector", ["text"] = "x", ["wait"] = true, ["reply"] = new JsonObject { ["tobacco"] = "string" } });
        Assert.Equal("made up", shaped!["tobacco"]!.GetValue<string>());
        Assert.Equal("ok", (await Tell(calls, run, new JsonObject { ["member"] = "Manager", ["text"] = "x", ["wait"] = true }))!.GetValue<string>());
        Assert.Null(await Tell(calls, Run(test: true), new JsonObject { ["member"] = "Manager", ["text"] = "x", ["wait"] = true }));
        Assert.Empty(_bus.Told);
        Assert.Empty(_store.TellsOf(run.RunId));
    }

    [Fact]
    public async Task AnIntegrationCall_IsMadeAsTheScriptsMember_ARefusalIsItsMessage_AndATestRunDoesNotSendAChange()
    {
        var calls = Calls();
        var run = Run();
        _api.Reply = new ScriptApiResult(200, "application/json", """{ "items": [1, 2] }""");
        var result = await calls.CallAsync(run, "integration.call", new JsonObject { ["name"] = "Support Inbox", ["operation"] = "list", ["args"] = new JsonObject { ["folder"] = "INBOX" } }, _waits, Ct);
        Assert.Equal((200, 2), (result!["status"]!.GetValue<int>(), result["body"]!["items"]!.AsArray().Count));
        var call = _api.Calls.Single();
        Assert.Equal(("photos", "Logger", "Support Inbox", "list", "INBOX", false), (call.Caller.Team, call.Caller.Member, call.Integration, call.Action, call.Args["folder"]!.GetValue<string>(), call.Caller.DryRun));

        _api.Reply = new ScriptApiResult(200, "text/plain", "sent");
        Assert.Equal("sent", (await calls.CallAsync(run, "integration.call", new JsonObject { ["name"] = "Texting", ["operation"] = "send" }, _waits, Ct))!["body"]!.GetValue<string>());

        _api.Refuse = "declined: the person declined Texting's send (request 4): not today; nothing was sent";
        var refused = await Assert.ThrowsAsync<ScriptRefusal>(() => calls.CallAsync(run, "integration.call", new JsonObject { ["name"] = "Texting", ["operation"] = "send" }, _waits, Ct));
        Assert.Equal("declined: the person declined Texting's send (request 4): not today; nothing was sent", refused.Message);
        _api.Refuse = null;

        // An operation that asks first: the call tells the integrations who asks, marks its wait, and the run's log says what it waits for.
        _api.Reply = new ScriptApiResult(200, "text/plain", "sent");
        _api.WaitsForThePerson = "Texting's send waits for the person's approval in Needs you (request 5)";
        var before = _waits.Total;
        await calls.CallAsync(run, "integration.call", new JsonObject { ["name"] = "Texting", ["operation"] = "send" }, _waits, Ct);
        Assert.Equal("Smoke session logger", _api.Calls[^1].Caller.Script);
        Assert.Equal((before + 1, 0), (_waits.Total, _waits.Open));
        Assert.Equal("[yawble] Texting's send waits for the person's approval in Needs you (request 5)\n", _store.Run(run.RunId)!.Log);
        _api.WaitsForThePerson = null;

        var test = Run(test: true);
        _api.Reply = new ScriptApiResult(0, "", "") { Sent = false };
        Assert.Null(await calls.CallAsync(test, "integration.call", new JsonObject { ["name"] = "Texting", ["operation"] = "send", ["args"] = new JsonObject { ["to"] = "+1" } }, _waits, Ct));
        Assert.True(_api.Calls[^1].Caller.DryRun);
        Assert.Equal("[test run] would call Texting send {\"to\":\"+1\"}\n", _store.Run(test.RunId)!.Log);
        // A changing call the team's rule asks first for: a Test run says that a live run would wait for the person.
        var asks = Run(test: true);
        _api.Reply = new ScriptApiResult(0, "", "") { Sent = false, Asks = true };
        Assert.Null(await calls.CallAsync(asks, "integration.call", new JsonObject { ["name"] = "Texting", ["operation"] = "send" }, _waits, Ct));
        Assert.Equal("[test run] would call Texting send {} (a live run waits for the person's approval first)\n", _store.Run(asks.RunId)!.Log);

        // With no host tasks on this core the call says so.
        Assert.Equal("host tasks are not available on this computer",
            (await Assert.ThrowsAsync<ScriptRefusal>(() => calls.CallAsync(run, "hostTask.run", new JsonObject { ["name"] = "build" }, _waits, Ct))).Message);
        // With no lease on this core there is nothing to take: heavy work goes at once.
        Assert.Null(await calls.CallAsync(run, "heavyWork.begin", [], _waits, Ct));
        Assert.Null(await calls.CallAsync(run, "heavyWork.end", [], _waits, Ct));
    }

    // ------------------------------------------------------------------ heavy work

    private ScriptCalls CallsWith(FakeLease lease) => new(_bus, _store, _api, _ => _docs, () => _otherTeams, _ => [_photos]) { HeavyWork = lease };

    [Fact]
    public async Task HeavyWork_TakesTheLeaseForTheRun_NamedByTheStep_AndTheEndGivesItBack()
    {
        var lease = new FakeLease();
        var calls = CallsWith(lease);
        var run = Run();

        Assert.Null(await calls.CallAsync(run, "heavyWork.begin", new JsonObject { ["what"] = " full build " }, _waits, Ct));
        Assert.Equal((run.RunId, "Logger", "full build"), lease.Asked.Single());
        Assert.Equal([run.RunId], lease.Holding);
        Assert.Equal(0, _waits.Total); // a free lease is no wait
        Assert.Equal("", _store.Run(run.RunId)!.Log);

        Assert.Null(await calls.CallAsync(run, "heavyWork.end", [], _waits, Ct));
        Assert.Empty(lease.Holding);
        Assert.Equal([run.RunId], lease.Released);
        // An end with nothing begun gives nothing back.
        await calls.CallAsync(run, "heavyWork.end", [], _waits, Ct);
        Assert.Single(lease.Released);

        // Without a name the step is the script's.
        await calls.CallAsync(run, "heavyWork.begin", [], _waits, Ct);
        Assert.Equal("the script Smoke session logger", lease.Asked[^1].What);
    }

    [Fact]
    public async Task HeavyWork_WaitsItsTurnInTheQueue_TheWaitIsNotTheRunsOwnTime_AndTheLogSaysSo()
    {
        var lease = new FakeLease { Free = false };
        var calls = CallsWith(lease);
        var run = Run();

        var begin = calls.CallAsync(run, "heavyWork.begin", new JsonObject { ["what"] = "build" }, _waits, Ct);
        await Wait.UntilAsync(() => _waits.Open == 1, "the call to wait");
        Assert.False(begin.IsCompleted);
        Assert.Equal("[yawble] waiting for the heavy-work lease (position 3)\n", _store.Run(run.RunId)!.Log);

        lease.Grant(run.RunId);
        Assert.Null(await begin);
        Assert.Equal((1, 0), (_waits.Total, _waits.Open));
        Assert.Equal([run.RunId], lease.Holding);

        // A lease taken back for being held too long is said in the run's log.
        lease.Lapse(run.RunId, "the heavy-work lease for \"build\" passed its 30-minute limit and went to the next in line");
        Assert.EndsWith("[yawble] the heavy-work lease for \"build\" passed its 30-minute limit and went to the next in line\n", _store.Run(run.RunId)!.Log);
    }

    [Fact]
    public async Task HeavyWorkInsideHeavyWork_HoldsTheOneLease_UntilTheLastEnd()
    {
        var lease = new FakeLease();
        var calls = CallsWith(lease);
        var run = Run();
        await calls.CallAsync(run, "heavyWork.begin", new JsonObject { ["what"] = "outer" }, _waits, Ct);
        await calls.CallAsync(run, "heavyWork.begin", new JsonObject { ["what"] = "inner" }, _waits, Ct);
        await calls.CallAsync(run, "heavyWork.end", [], _waits, Ct);
        Assert.Equal([run.RunId], lease.Holding);
        Assert.Empty(lease.Released);
        await calls.CallAsync(run, "heavyWork.end", [], _waits, Ct);
        Assert.Empty(lease.Holding);
        Assert.Equal([run.RunId], lease.Released);
    }

    [Fact]
    public async Task WhenTheRunEnds_TheLeaseItHoldsIsGivenBack_AndACallStillWaitingForItEnds()
    {
        var lease = new FakeLease();
        var calls = CallsWith(lease);
        var holder = Run();
        using var holderEnds = new CancellationTokenSource();
        await calls.CallAsync(holder, "heavyWork.begin", [], _waits, holderEnds.Token);
        Assert.Equal([holder.RunId], lease.Holding);
        holderEnds.Cancel(); // the run ended with the lease still held: no heavyWork.end comes
        await Wait.UntilAsync(() => lease.Holding.Count == 0, "the lease to be given back");
        Assert.Equal([holder.RunId], lease.Released);

        lease.Free = false;
        var waiter = Run();
        using var waiterEnds = new CancellationTokenSource();
        var begin = calls.CallAsync(waiter, "heavyWork.begin", [], _waits, waiterEnds.Token);
        await Wait.UntilAsync(() => _waits.Open == 1, "the call to wait");
        waiterEnds.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => begin);
        await Wait.UntilAsync(() => lease.Released.Contains(waiter.RunId), "the place in the queue to be given up");
        Assert.Equal(0, _waits.Open);
        Assert.Empty(lease.Queued);
    }

    [Fact]
    public async Task ATestRun_TakesNoLease()
    {
        var lease = new FakeLease { Free = false };
        var calls = CallsWith(lease);
        var test = Run(test: true);
        Assert.Null(await calls.CallAsync(test, "heavyWork.begin", new JsonObject { ["what"] = "build" }, _waits, Ct));
        Assert.Null(await calls.CallAsync(test, "heavyWork.end", [], _waits, Ct));
        Assert.Empty(lease.Asked);
        Assert.Empty(lease.Released);
        Assert.Equal(0, _waits.Total);
    }

    /// <summary>The lease as the calls see it: free or taken, with a queue the test moves by hand.</summary>
    private sealed class FakeLease : IScriptHeavyWork
    {
        private readonly Dictionary<long, (TaskCompletionSource Turn, Action<string> Lapsed)> _parties = [];
        public bool Free { get; set; } = true;
        public List<(long Run, string Member, string What)> Asked { get; } = [];
        public List<long> Holding { get; } = [];
        public List<long> Queued { get; } = [];
        public List<long> Released { get; } = [];

        public Task<ScriptLeaseTicket> AcquireAsync(ScriptUse script, long runId, string what, Action<string> lapsed, CancellationToken ct)
        {
            lock (_parties)
            {
                Asked.Add((runId, script.Member, what));
                if (_parties.TryGetValue(runId, out var mine)) return Task.FromResult(new ScriptLeaseTicket(Holding.Contains(runId), null, mine.Turn.Task));
                var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _parties[runId] = (turn, lapsed);
                if (Free)
                {
                    Holding.Add(runId);
                    turn.SetResult();
                    return Task.FromResult(new ScriptLeaseTicket(true, null, turn.Task));
                }
                Queued.Add(runId);
                return Task.FromResult(new ScriptLeaseTicket(false, 3, turn.Task));
            }
        }

        public void Grant(long runId)
        {
            lock (_parties)
            {
                Queued.Remove(runId);
                Holding.Add(runId);
                _parties[runId].Turn.SetResult();
            }
        }

        public void Lapse(long runId, string why)
        {
            Action<string> told;
            lock (_parties)
            {
                Holding.Remove(runId);
                told = _parties[runId].Lapsed;
                _parties.Remove(runId);
            }
            told(why);
        }

        public Task ReleaseAsync(long runId)
        {
            lock (_parties)
            {
                if (!_parties.Remove(runId, out var party)) return Task.CompletedTask;
                Released.Add(runId);
                Holding.Remove(runId);
                Queued.Remove(runId);
                party.Turn.TrySetCanceled();
            }
            return Task.CompletedTask;
        }
    }

    // ------------------------------------------------------------------ fakes

    private sealed class FakeTellBus : IScriptTellBus
    {
        private long _next = 100;
        public List<(string Team, string Member, string Text, JsonObject Extra, long Deliverable)> Told { get; } = [];

        /// <summary>By deliverable: what each look at it sees, in order (the last repeats; none: it never ends).</summary>
        public Dictionary<long, List<ScriptTellOutcome?>> Outcomes { get; } = [];
        public BusRefusal? Refuse { get; set; }

        public Task<IReadOnlyList<ScriptTellTeam>> TargetsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ScriptTellTeam>>(
            [new ScriptTellTeam(1, "photos", ["Manager", "ImageDetector"]), new ScriptTellTeam(2, "engineering", ["Lead", "Dev"])]);

        public Task<ScriptTellDelivery> TellAsync(string team, string member, string text, JsonObject extra, CancellationToken ct)
        {
            if (Refuse is { } refusal) throw refusal;
            var id = _next++;
            Told.Add((team, member, text, extra, id));
            return Task.FromResult(new ScriptTellDelivery(id, id, team, member, member is "Manager" or "Lead"));
        }

        public Task<ScriptTellOutcome?> OutcomeAsync(long deliverable, string member, CancellationToken ct)
        {
            if (!Outcomes.TryGetValue(deliverable, out var seen) || seen.Count == 0) return Task.FromResult<ScriptTellOutcome?>(null);
            var next = seen[0];
            if (seen.Count > 1) seen.RemoveAt(0);
            return Task.FromResult(next);
        }
    }

    private sealed class FakeApi : IScriptApi
    {
        public ScriptApiResult Reply { get; set; } = new(200, "application/json", "{}");
        public string? Refuse { get; set; }

        /// <summary>Set: the call waits for the person as the integrations do it (says what it waits for, marks the wait), then goes on.</summary>
        public string? WaitsForThePerson { get; set; }
        public List<(ScriptCaller Caller, string Integration, string Action, JsonObject Args)> Calls { get; } = [];

        public Task<ScriptApiResult> CallAsync(ScriptCaller caller, string integration, string action, JsonObject args, CancellationToken ct)
        {
            Calls.Add((caller, integration, action, args));
            if (WaitsForThePerson is { } what)
            {
                caller.Said?.Invoke(what);
                using (caller.Waiting?.Invoke()) { }
            }
            return Refuse is { } r ? throw new ScriptApiRefusedException(r) : Task.FromResult(Reply);
        }
    }
}
