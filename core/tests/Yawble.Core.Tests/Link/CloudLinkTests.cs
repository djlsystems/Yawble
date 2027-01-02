using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// The Cloud Link: attaching by request against a fake cloud (its HTTP calls through a fake handler: the code, the poll's
/// unclaimed / awaiting / approved / ended answers, cancel), the request kept over a restart, how it ended shown once,
/// what a viewer may call, which pushes go up, and (opt-in) the one outbound WebSocket against a real local site.
/// </summary>
public class CloudLinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Site = "https://cloud.example.test/";

    [Theory]
    [InlineData("https://manage.example.com", "https://manage.example.com/")]
    [InlineData("https://manage.example.com/org/", "https://manage.example.com/org/")]
    [InlineData("http://localhost:5280", "http://localhost:5280/")]
    [InlineData("http://127.0.0.1:9000/x", "http://127.0.0.1:9000/x/")]
    public void ASiteAddressIsHttpsOrALocalSite(string typed, string expected) =>
        Assert.Equal(expected, CloudLink.ParseSiteUrl(typed).ToString());

    [Theory]
    [InlineData("")]
    [InlineData("manage.example.com")]
    [InlineData("http://manage.example.com")]
    [InlineData("ftp://manage.example.com")]
    [InlineData("https://user:pw@manage.example.com")]
    public void OtherAddressesAreRefused(string typed) =>
        Assert.Equal("bad_params", Assert.Throws<RpcException>(() => CloudLink.ParseSiteUrl(typed)).Code);

    // ------------------------------------------------------------------------------------------- attach by request

    [Fact]
    public async Task AnAttachRequest_SendsTheInstallId_ShowsTheCode_WaitsForAnOrgAdmin_AndConnectsAtOnceWhenApproved()
    {
        using var dir = new TempDb();
        var cloud = new FakeCloud();
        var opened = new TaskCompletionSource<LinkSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var link = Link(dir, cloud, opened: opened);

        var started = await link.StartPairingAsync(Site, Ct);

        Assert.Equal("starting", started["state"]!.GetValue<string>());
        Assert.Equal("ABCD-2345", started["code"]!.GetValue<string>());
        Assert.Equal("2099-01-01T00:00:00Z", started["codeExpiresAt"]!.GetValue<string>());
        Assert.Equal(Site + "attach?code=ABCD-2345", started["pairUrl"]!.GetValue<string>());
        Assert.Equal(Yawble.Core.CoreInfo.Version, started["appVersion"]!.GetValue<string>());
        Assert.Equal(Environment.MachineName, started["machineName"]!.GetValue<string>());
        Assert.Null(started["awaiting"]);
        Assert.Null(started["ended"]);
        // The request names this computer by its install id, kept in cloud-link.json with the pairing to poll.
        var installId = cloud.PairBody!["installId"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(installId));
        Assert.Equal(Yawble.Core.CoreInfo.Version, cloud.PairBody["version"]!.GetValue<string>());
        var file = ReadFile(dir);
        Assert.Equal(installId, file["installId"]!.GetValue<string>());
        Assert.Equal("p1", file["pairing"]!["pairingId"]!.GetValue<string>());
        Assert.Equal("poll", file["pairing"]!["pollSecret"]!.GetValue<string>());
        // One request at a time.
        Assert.Equal("busy", (await Assert.ThrowsAsync<RpcException>(() => link.StartPairingAsync(Site, Ct))).Code);

        // A person used the code on the site: the request waits for an Org Admin.
        cloud.Poll = Awaiting();
        await WaitFor(() => State(link) == "awaiting");
        var awaiting = link.Status();
        Assert.Equal("Acme", awaiting["awaiting"]!["org"]!.GetValue<string>());
        Assert.Equal("Platform", awaiting["awaiting"]!["workgroup"]!.GetValue<string>());
        Assert.Equal("pat@example.com", awaiting["awaiting"]!["requestedBy"]!.GetValue<string>());
        Assert.Equal("2099-01-02T00:00:00Z", awaiting["awaiting"]!["expiresAt"]!.GetValue<string>());
        Assert.Null(awaiting["code"]);
        Assert.Null(awaiting["pairUrl"]);
        Assert.Equal("Acme", ReadFile(dir)["pairing"]!["awaiting"]!["org"]!.GetValue<string>());
        Assert.False(opened.Task.IsCompleted);

        // Approved: no confirm step, the link connects at once with the id and secret it was given.
        cloud.Poll = Approved();
        var settings = await opened.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal(("i1", "s1", Site), (settings.InstanceId, settings.Secret, settings.Url));
        await WaitFor(() => State(link) == "connecting");
        var attached = link.Status();
        Assert.Equal("i1", attached["instanceId"]!.GetValue<string>());
        Assert.Equal("Dev box", attached["instanceName"]!.GetValue<string>());
        Assert.Equal("Acme", attached["org"]!.GetValue<string>());
        Assert.Equal("Platform", attached["workgroup"]!.GetValue<string>());
        Assert.Equal("pat@example.com", attached["attachedBy"]!.GetValue<string>());
        Assert.True(DateTimeOffset.TryParse(attached["attachedAt"]!.GetValue<string>(), out _));
        Assert.Null(attached["awaiting"]);
        Assert.Null(attached["code"]);
        Assert.Null(attached["ended"]);
        file = ReadFile(dir);
        Assert.Equal("i1", file["instanceId"]!.GetValue<string>());
        Assert.Equal("s1", file["secret"]!.GetValue<string>());
        Assert.Null(file["pairing"]);
        Assert.Equal(installId, file["installId"]!.GetValue<string>());
        Assert.Equal("busy", (await Assert.ThrowsAsync<RpcException>(() => link.StartPairingAsync(Site, Ct))).Code);
    }

    [Theory]
    [InlineData("denied", "Ada Admin denied the request", null)]
    [InlineData("expired", "No Org Admin answered within 72 hours", null)]
    [InlineData("cancelled", "Pat removed the request on Yawble Cloud", null)]
    [InlineData("refused", "Update Yawble to attach", "desktop_version")]
    public async Task ARequestThatEnds_GoesBackToOff_SaysHowOnce_AndKeepsItUntilDismissed(string outcome, string reason, string? rule)
    {
        using var dir = new TempDb();
        var cloud = new FakeCloud { Poll = Awaiting() };
        var events = new AppEvents();
        var notices = new List<JsonObject>();
        using var subscription = events.Subscribe(m =>
        {
            if (m["event"]?.GetValue<string>() == CloudLink.EndedEvent) lock (notices) notices.Add(m["data"]!.AsObject());
            return Task.CompletedTask;
        });
        var opened = new TaskCompletionSource<LinkSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var link = Link(dir, cloud, events, opened))
        {
            await link.StartPairingAsync(Site, Ct);
            await WaitFor(() => State(link) == "awaiting");
            var gone = new JsonObject { ["state"] = outcome, ["reason"] = reason };
            if (rule is not null) gone["rule"] = rule;
            cloud.Poll = (HttpStatusCode.Gone, gone);

            await WaitFor(() => State(link) == "off");
            var ended = link.Status()["ended"]!;
            Assert.Equal(outcome, ended["outcome"]!.GetValue<string>());
            Assert.Equal(reason, ended["reason"]!.GetValue<string>());
            Assert.Equal(rule, ended["rule"]?.GetValue<string>());
            Assert.True(DateTimeOffset.TryParse(ended["at"]!.GetValue<string>(), out _));
            Assert.Null(link.Status()["awaiting"]);
            Assert.Null(link.Status()["instanceId"]);
            Assert.False(opened.Task.IsCompleted);
            // Raised once as the window's notice; the poll stopped.
            await WaitFor(() => { lock (notices) return notices.Count == 1; });
            var polls = cloud.Polls;
            await Task.Delay(200, Ct);
            Assert.Equal(polls, cloud.Polls);
            lock (notices) Assert.Equal(outcome, Assert.Single(notices)["outcome"]!.GetValue<string>());
            Assert.Null(ReadFile(dir)["pairing"]);
            Assert.Equal(outcome, ReadFile(dir)["ended"]!["outcome"]!.GetValue<string>());
        }

        // Still shown after a restart, until the person dismisses it.
        await using var again = Link(dir, new FakeCloud());
        again.Start();
        Assert.Equal("off", State(again));
        Assert.Equal(reason, again.Status()["ended"]!["reason"]!.GetValue<string>());
        again.DismissEnded();
        Assert.Null(again.Status()["ended"]);
        Assert.Null(ReadFile(dir)["ended"]);
        lock (notices) Assert.Single(notices);
    }

    [Fact]
    public async Task ARequestTheSiteNoLongerKnows_EndsAsExpired()
    {
        using var dir = new TempDb();
        var cloud = new FakeCloud();
        await using var link = Link(dir, cloud);
        await link.StartPairingAsync(Site, Ct);

        cloud.Poll = (HttpStatusCode.NotFound, null);

        await WaitFor(() => State(link) == "off");
        Assert.Equal("expired", link.Status()["ended"]!["outcome"]!.GetValue<string>());
        Assert.Equal(CloudLink.UnknownRequestReason, link.Status()["ended"]!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnEndWithAnUnknownStateOrNoReason_IsRefusedWithASentence()
    {
        using var dir = new TempDb();
        var cloud = new FakeCloud();
        await using var link = Link(dir, cloud);
        await link.StartPairingAsync(Site, Ct);

        cloud.Poll = (HttpStatusCode.Gone, new JsonObject { ["state"] = "exploded" });

        await WaitFor(() => State(link) == "off");
        Assert.Equal("refused", link.Status()["ended"]!["outcome"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(link.Status()["ended"]!["reason"]!.GetValue<string>()));
        Assert.Null(link.Status()["ended"]!["rule"]);
    }

    [Fact]
    public async Task CancelWhileAwaiting_PostsTheCancelWithThePollSecret_StopsPolling_AndKeepsNothing()
    {
        using var dir = new TempDb();
        var cloud = new FakeCloud { Poll = Awaiting() };
        var opened = new TaskCompletionSource<LinkSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var link = Link(dir, cloud, opened: opened);
        await link.StartPairingAsync(Site, Ct);
        await WaitFor(() => State(link) == "awaiting");

        await link.CancelPairingAsync(Ct);

        Assert.Equal(["poll"], cloud.CancelSecrets);
        var after = link.Status();
        Assert.Equal("off", after["state"]!.GetValue<string>());
        Assert.Null(after["awaiting"]);
        Assert.Null(after["ended"]); // the person cancelled it themselves: nothing to tell them
        Assert.Null(after["error"]);
        Assert.Null(ReadFile(dir)["pairing"]);
        var polls = cloud.Polls;
        cloud.Poll = Approved();
        await Task.Delay(200, Ct);
        Assert.Equal(polls, cloud.Polls);
        Assert.False(opened.Task.IsCompleted);
    }

    [Fact]
    public async Task CancelWhileStarting_EndsTheUnusedCode()
    {
        using var dir = new TempDb();
        var cloud = new FakeCloud();
        await using var link = Link(dir, cloud);
        await link.StartPairingAsync(Site, Ct);

        await link.CancelPairingAsync(Ct);

        Assert.Equal(["poll"], cloud.CancelSecrets);
        Assert.Equal("off", State(link));
        Assert.Null(link.Status()["code"]);
    }

    [Fact]
    public async Task CancelAfterTheApproval_KeepsPolling_AndAttaches()
    {
        using var dir = new TempDb();
        var cloud = new FakeCloud { Poll = Awaiting(), CancelStatus = HttpStatusCode.Conflict };
        var opened = new TaskCompletionSource<LinkSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var link = Link(dir, cloud, opened: opened);
        await link.StartPairingAsync(Site, Ct);
        await WaitFor(() => State(link) == "awaiting");

        await link.CancelPairingAsync(Ct);

        Assert.Equal("awaiting", State(link));
        Assert.Equal(CloudLink.ApprovedBeforeCancel, link.Status()["error"]!.GetValue<string>());
        Assert.NotNull(ReadFile(dir)["pairing"]);
        cloud.Poll = Approved();
        Assert.Equal("i1", (await opened.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct)).InstanceId);
        await WaitFor(() => State(link) == "connecting");
    }

    [Fact]
    public async Task TheApprovedBeforeCancelError_SurvivesSeveralAwaitingPolls()
    {
        using var dir = new TempDb();
        var cloud = new FakeCloud { Poll = Awaiting(), CancelStatus = HttpStatusCode.Conflict };
        var waits = new List<TimeSpan>();
        await using var link = Link(dir, cloud, waits: waits);
        await link.StartPairingAsync(Site, Ct);
        await WaitFor(() => State(link) == "awaiting");
        await link.CancelPairingAsync(Ct);
        int before;
        lock (waits) before = waits.Count;

        await WaitFor(() => { lock (waits) return waits.Count >= before + 4; });

        Assert.Equal("awaiting", State(link));
        Assert.Equal(CloudLink.ApprovedBeforeCancel, link.Status()["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task CancelThatCannotReachTheSite_IsRefused_AndTheRequestStaysOpen()
    {
        using var dir = new TempDb();
        var cloud = new FakeCloud { Poll = Awaiting() };
        await using var link = Link(dir, cloud);
        await link.StartPairingAsync(Site, Ct);
        await WaitFor(() => State(link) == "awaiting");
        cloud.Unreachable = true;

        var refused = await Assert.ThrowsAsync<RpcException>(() => link.CancelPairingAsync(Ct));

        Assert.Equal("link_failed", refused.Code);
        Assert.Contains("still open", refused.Message);
        Assert.Equal("awaiting", State(link));
        Assert.NotNull(ReadFile(dir)["pairing"]);
    }

    [Fact]
    public async Task ThePoll_WaitsTwoSecondsWhileTheCodeIsUnused()
    {
        using var dir = new TempDb();
        var waits = new List<TimeSpan>();
        await using var link = Link(dir, new FakeCloud(), waits: waits);
        await link.StartPairingAsync(Site, Ct);

        await WaitFor(() => { lock (waits) return waits.Count >= 4; });

        lock (waits) Assert.All(waits.Take(4), w => Assert.Equal(CloudLink.PollEvery, w));
    }

    [Fact]
    public async Task ThePoll_BacksOffToThirtySeconds_WhileTheRequestWaitsForAnOrgAdmin()
    {
        using var dir = new TempDb();
        var waits = new List<TimeSpan>();
        await using var link = Link(dir, new FakeCloud { Poll = Awaiting() }, waits: waits);
        await link.StartPairingAsync(Site, Ct);

        await WaitFor(() => { lock (waits) return waits.Count >= 7; });

        lock (waits)
            Assert.Equal(new[] { 2, 4, 8, 16, 30, 30, 30 }.Select(s => TimeSpan.FromSeconds(s)), waits.Take(7));
        Assert.Equal(TimeSpan.FromSeconds(30), CloudLink.PollAtMost);
    }

    [Fact]
    public async Task ThePoll_BacksOffWhileTheSiteCannotBeReached_AndSaysSo()
    {
        using var dir = new TempDb();
        var waits = new List<TimeSpan>();
        var cloud = new FakeCloud();
        await using var link = Link(dir, cloud, waits: waits);
        await link.StartPairingAsync(Site, Ct);
        cloud.Unreachable = true;

        await WaitFor(() => { lock (waits) return waits.Count >= 8; });

        Assert.Equal("starting", State(link));
        Assert.Contains("cannot reach the cloud site", link.Status()["error"]!.GetValue<string>());
        lock (waits) Assert.Contains(TimeSpan.FromSeconds(30), waits);
    }

    [Fact]
    public async Task ARestartWhileAwaiting_ResumesThePollOfTheSameRequest_AndAttaches()
    {
        using var dir = new TempDb();
        string installId;
        await using (var first = Link(dir, new FakeCloud { Poll = Awaiting() }))
        {
            await first.StartPairingAsync(Site, Ct);
            await WaitFor(() => State(first) == "awaiting");
            installId = ReadFile(dir)["installId"]!.GetValue<string>();
        }

        var cloud = new FakeCloud { Poll = Awaiting() };
        var opened = new TaskCompletionSource<LinkSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var second = Link(dir, cloud, opened: opened);
        // Before it starts, the window already sees the request that waits.
        Assert.Equal("awaiting", State(second));
        Assert.Equal("Acme", second.Status()["awaiting"]!["org"]!.GetValue<string>());
        Assert.Equal(Site, second.Status()["url"]!.GetValue<string>());

        second.Start();
        await WaitFor(() => cloud.Polls > 0);
        cloud.Poll = Approved();

        Assert.Equal("i1", (await opened.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct)).InstanceId);
        await WaitFor(() => State(second) == "connecting");
        Assert.Null(cloud.PairBody); // no new code was asked for
        Assert.All(cloud.PollSecrets, s => Assert.Equal("poll", s));
        Assert.Equal(installId, ReadFile(dir)["installId"]!.GetValue<string>());
    }

    [Fact]
    public async Task ARestartWhileStarting_ResumesThePoll_WithTheCode()
    {
        using var dir = new TempDb();
        await using (var first = Link(dir, new FakeCloud()))
            await first.StartPairingAsync(Site, Ct);

        var cloud = new FakeCloud();
        await using var second = Link(dir, cloud);
        Assert.Equal("starting", State(second));
        Assert.Equal("ABCD-2345", second.Status()["code"]!.GetValue<string>());
        second.Start();
        await WaitFor(() => cloud.Polls > 0);
        cloud.Poll = Awaiting();
        await WaitFor(() => State(second) == "awaiting");
    }

    [Fact]
    public async Task TheInstallId_IsMadeOnce_AndKeptThroughCancelsAndDetaches()
    {
        using var dir = new TempDb();
        var cloud = new FakeCloud();
        await using var link = Link(dir, cloud);

        await link.StartPairingAsync(Site, Ct);
        var first = cloud.PairBody!["installId"]!.GetValue<string>();
        await link.CancelPairingAsync(Ct);
        await link.StartPairingAsync(Site, Ct);
        Assert.Equal(first, cloud.PairBody!["installId"]!.GetValue<string>());
        await link.ForgetAsync(Ct);

        Assert.Equal("off", State(link));
        Assert.Equal(first, ReadFile(dir)["installId"]!.GetValue<string>());
        Assert.Null(ReadFile(dir)["pairing"]);
        Assert.Equal(first, link.InstallId);
        Assert.Equal(2, cloud.CancelSecrets.Count); // the open request was cancelled on the site too
    }

    [Fact]
    public async Task ThePersonsDetachOfAnAttachedComputer_IsTold_AndACancelledRequestIsNot()
    {
        using var dir = new TempDb();
        var cloud = new FakeCloud();
        var opened = new TaskCompletionSource<LinkSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var link = Link(dir, cloud, opened: opened);
        var told = 0;
        link.PersonDetached = () => told++;

        await link.StartPairingAsync(Site, Ct);
        await link.ForgetAsync(Ct);
        Assert.Equal(0, told);

        await link.StartPairingAsync(Site, Ct);
        cloud.Poll = Approved();
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        await link.ForgetAsync(Ct);
        Assert.Equal(1, told);
    }

    [Fact]
    public async Task APairingTheSiteRefuses_IsSaid_AndNothingIsKept()
    {
        using var dir = new TempDb();
        await using var link = Link(dir, new FakeCloud { PairStatus = HttpStatusCode.TooManyRequests });

        var refused = await Assert.ThrowsAsync<RpcException>(() => link.StartPairingAsync(Site, Ct));

        Assert.Equal("link_failed", refused.Code);
        Assert.Contains("429", refused.Message);
        Assert.Equal("off", State(link));
        Assert.Null(ReadFile(dir)["pairing"]);
    }

    [Fact]
    public void TheStatus_IsExactlyTheContractTheWindowBuildsOn()
    {
        using var dir = new TempDb();
        var link = Link(dir, new FakeCloud());

        var keys = link.Status().Select(kv => kv.Key).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(new[]
        {
            "allows", "appVersion", "attachedAt", "attachedBy", "awaiting", "cloudVersion", "code", "codeExpiresAt", "defaultUrl", "ended",
            "error", "instanceId", "instanceName", "machineName", "org", "pairUrl", "signing", "state", "url", "viewers", "workgroup",
        }, keys);
        Assert.Equal(new JsonObject { ["yawbleAgent"] = true, ["teamMoves"] = false, ["teamMovesLinks"] = false }.ToJsonString(), link.Status()["allows"]!.ToJsonString());
        Assert.Equal("https://cloud.yawble.ai/", link.Status()["defaultUrl"]!.GetValue<string>());
        Assert.Equal("off", State(link));
    }

    [Fact]
    public async Task AnOlderSettingsFile_StillAttaches_ItsViewerGroupsAndCodeSettingAreDropped_AndSetAllowsDropsUnknownAllowances()
    {
        using var dir = new TempDb();
        File.WriteAllText(Path.Combine(dir.Dir, "cloud-link.json"),
            "{\"url\":\"https://manage.example.com/\",\"instanceId\":\"i1\",\"secret\":\"s\",\"instanceName\":\"DESK\",\"org\":\"Acme\",\"workgroup\":\"Platform\","
            + "\"allowHostTerminals\":true,\"showCode\":false,\"allowInstalls\":true,\"allowWorkStats\":false,\"allowYawbleAgent\":true}");
        await using var link = Link(dir, new FakeCloud());

        Assert.Equal("i1", link.Status()["instanceId"]!.GetValue<string>());
        link.SetAllows(new JsonObject { ["yawbleAgent"] = false, ["hostPrograms"] = true, ["installs"] = true });

        Assert.Equal(new JsonObject { ["yawbleAgent"] = false, ["teamMoves"] = false, ["teamMovesLinks"] = false }.ToJsonString(), link.Status()["allows"]!.ToJsonString());
        var file = ReadFile(dir);
        Assert.False(file["allowYawbleAgent"]!.GetValue<bool>());
        foreach (var gone in new[] { "allowHostTerminals", "showCode", "allowInstalls", "allowWorkStats", "allowCredentials" })
            Assert.Null(file[gone]);
        Assert.Equal("s", file["secret"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheConfirmedWordsOfTeamMoves_AreNoneInAnOlderFile_AndAreKeptOverARestart()
    {
        using var dir = new TempDb();
        File.WriteAllText(Path.Combine(dir.Dir, "cloud-link.json"),
            "{\"url\":\"https://manage.example.com/\",\"instanceId\":\"i1\",\"secret\":\"s\",\"instanceName\":\"DESK\",\"allowTeamMoves\":true}");
        static bool Confirmed(CloudLink l) => l.Status()["allows"]!["teamMovesLinks"]!.GetValue<bool>();
        await using (var link = Link(dir, new FakeCloud()))
        {
            Assert.True(link.Status()["allows"]!["teamMoves"]!.GetValue<bool>());
            Assert.False(Confirmed(link));
            link.SetAllows(new JsonObject { ["teamMovesLinks"] = true });
            Assert.True(Confirmed(link));
            Assert.Equal(1, ReadFile(dir)["teamMovesWords"]!.GetValue<int>());
            Assert.Null(ReadFile(dir)["teamMovesLinks"]);
        }
        await using (var link = Link(dir, new FakeCloud()))
        {
            Assert.True(Confirmed(link));
            link.SetAllows(new JsonObject { ["teamMoves"] = false });
            Assert.False(Confirmed(link));
            link.SetAllows(new JsonObject { ["teamMoves"] = true });
            Assert.False(Confirmed(link));
            Assert.Equal(0, ReadFile(dir)["teamMovesWords"]!.GetValue<int>());
        }
    }

    [Fact]
    public async Task KeepsTheFilesFromBeforeTheRename()
    {
        using var dir = new TempDb();
        File.WriteAllText(Path.Combine(dir.Dir, "management-link.json"),
            "{\"url\":\"https://manage.example.com/\",\"instanceId\":\"i1\",\"secret\":\"s\",\"instanceName\":\"DESK\"}");
        File.WriteAllText(Path.Combine(dir.Dir, "management-link-audit.log"), "earlier\n");
        await using var link = new CloudLink(dir.Dir, (_, _, _) => Task.FromResult<JsonNode?>(null), new AppEvents());
        Assert.False(File.Exists(Path.Combine(dir.Dir, "management-link.json")));
        Assert.Equal("earlier\n", File.ReadAllText(Path.Combine(dir.Dir, "cloud-link-audit.log")));
        Assert.Equal("i1", link.Status()["instanceId"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------------------------------- the RPCs

    [Theory]
    [InlineData("link.confirm")]
    [InlineData("link.setAllowHostTerminals")]
    [InlineData("link.setShowCode")]
    public async Task TheConfirmAndTheViewerSettings_AreNoLongerCalls(string method)
    {
        using var dir = new TempDb();
        await using var link = Link(dir, new FakeCloud());
        var d = new RpcDispatcher(new Sandboxing.SandboxPlatformInfo(), () => [], link: link);

        var refused = await Assert.ThrowsAsync<RpcException>(() => d.DispatchAsAsync(Actor.Window, method, new JsonObject { ["show"] = true, ["allow"] = true }, Ct));

        Assert.Equal("unknown_method", refused.Code);
    }

    [Fact]
    public async Task DismissEnded_IsTheWindowsAlone()
    {
        using var dir = new TempDb();
        var cloud = new FakeCloud();
        await using var link = Link(dir, cloud);
        await link.StartPairingAsync(Site, Ct);
        cloud.Poll = (HttpStatusCode.Gone, new JsonObject { ["state"] = "denied", ["reason"] = "Ada Admin denied the request" });
        await WaitFor(() => link.Status()["ended"] is not null);
        var d = new RpcDispatcher(new Sandboxing.SandboxPlatformInfo(), () => [], link: link);

        foreach (var other in new[] { Actor.CloudViewer("v@example.test"), new Actor(Actor.Concierge, Actor.LocalUser), Actor.ExternalClient("claude-code") })
            Assert.Equal("person_only", (await Assert.ThrowsAsync<RpcException>(() => d.DispatchAsAsync(other, "link.dismissEnded", null, Ct))).Code);
        Assert.NotNull(link.Status()["ended"]);

        var status = await d.DispatchAsAsync(Actor.Window, "link.dismissEnded", null, Ct);

        Assert.Null(status!["ended"]);
        Assert.Null(link.Status()["ended"]);
    }

    [Fact]
    public async Task SetAllows_IsTheWindowsAlone_AndARefusedCallSavesNothing()
    {
        using var dir = new TempDb();
        File.WriteAllText(Path.Combine(dir.Dir, "cloud-link.json"),
            "{\"url\":\"https://manage.example.com/\",\"instanceId\":\"i1\",\"secret\":\"s\",\"instanceName\":\"DESK\",\"allowTeamMoves\":true}");
        await using var link = Link(dir, new FakeCloud());
        var d = new RpcDispatcher(new Sandboxing.SandboxPlatformInfo(), () => [], link: link);
        var file = ReadFile(dir).ToJsonString();
        var allows = link.Status()["allows"]!.ToJsonString();
        var changes = new JsonObject { ["yawbleAgent"] = false, ["teamMovesLinks"] = true };

        foreach (var other in new[] { new Actor(Actor.Concierge, Actor.LocalUser), Actor.ExternalClient("claude-code"), Actor.CloudViewer("v@example.test") })
            Assert.Equal("person_only", (await Assert.ThrowsAsync<RpcException>(() => d.DispatchAsAsync(other, "link.setAllows", changes.DeepClone().AsObject(), Ct))).Code);
        Assert.Equal(allows, link.Status()["allows"]!.ToJsonString());
        Assert.Equal(file, ReadFile(dir).ToJsonString());

        var status = await d.DispatchAsAsync(Actor.Window, "link.setAllows", changes, Ct);

        Assert.Equal(new JsonObject { ["yawbleAgent"] = false, ["teamMoves"] = true, ["teamMovesLinks"] = true }.ToJsonString(), status!["allows"]!.ToJsonString());
        Assert.False(ReadFile(dir)["allowYawbleAgent"]!.GetValue<bool>());
        Assert.Equal(1, ReadFile(dir)["teamMovesWords"]!.GetValue<int>());
    }

    [Fact]
    public async Task CancelThroughTheDispatcher_AnswersTheStatus()
    {
        using var dir = new TempDb();
        var cloud = new FakeCloud { Poll = Awaiting() };
        await using var link = Link(dir, cloud);
        var d = new RpcDispatcher(new Sandboxing.SandboxPlatformInfo(), () => [], link: link);
        await d.DispatchAsAsync(Actor.Window, "link.pair", new JsonObject { ["url"] = Site }, Ct);
        await WaitFor(() => State(link) == "awaiting");

        var status = await d.DispatchAsAsync(Actor.Window, "link.cancel", null, Ct);

        Assert.Equal("off", status!["state"]!.GetValue<string>());
        Assert.Single(cloud.CancelSecrets);
    }

    // ------------------------------------------------------------------------------------------- what a viewer may call

    [Theory]
    [InlineData("app.overview", null, true)]
    [InlineData("teams.create", null, true)]
    [InlineData("terminal.attach", "member:3", true)]
    [InlineData("agents.detect", null, true)]
    [InlineData("agents.test", null, true)]
    [InlineData("agents.stopTest", null, true)]
    [InlineData("agents.signIn", null, true)]
    [InlineData("credentials.status", null, true)]
    [InlineData("credentials.setAnthropicApiKey", null, true)]
    [InlineData("credentials.remove", null, true)]
    [InlineData("hostTerminal.start", null, true)]
    [InlineData("terminal.input", "host:grok-login", true)]
    [InlineData("terminal.attach", "agent-test:claude", true)]
    [InlineData("integrations.approve", null, true)]
    [InlineData("integrations.openLogin", null, true)]
    [InlineData("integrations.mcpSave", null, true)]
    [InlineData("tasks.save", null, true)]
    [InlineData("stats.workSeries", null, true)]
    [InlineData("code.read", null, true)]
    [InlineData("git.commitDiff", null, true)]
    [InlineData("link.forget", null, false)]
    [InlineData("link.pair", null, false)]
    [InlineData("link.cancel", null, false)]
    [InlineData("link.dismissEnded", null, false)]
    [InlineData("link.setAllows", null, false)]
    [InlineData("companion.revoke", null, false)]
    [InlineData("hostBridge.hello", null, false)]
    [InlineData("something.else", null, false)]
    public void WhatAFullViewerMayCall_EverythingTheLinkOffers_ButTheComputersOwnSettings(string method, string? channel, bool allowed)
    {
        var p = channel is null ? null : new JsonObject { ["channel"] = channel };
        Assert.Equal(allowed, RemoteAccess.Refusal(method, p) is null);
        Assert.Equal(allowed, RemoteAccess.Refusal(method, p, RemoteAccess.Full) is null);
    }

    [Theory]
    [InlineData("hostTerminal.start")]
    [InlineData("credentials.setAnthropicApiKey")]
    [InlineData("integrations.mcpSave")]
    [InlineData("tasks.save")]
    [InlineData("ops.backupNow")]
    [InlineData("logs.prune")]
    [InlineData("updates.download")]
    [InlineData("companion.decideAction")]
    [InlineData("agents.test")]
    [InlineData("agents.testSessions")]
    [InlineData("logs.prunePreview")]
    public void AVisitor_OnlyReads(string method) =>
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal(method, null, RemoteAccess.Read));

    [Theory]
    [InlineData("stats.workSeries")]
    [InlineData("code.read")]
    [InlineData("git.commitDiff")]
    [InlineData("deliverables.list")]
    public void AVisitor_ReadsWorkStatisticsAndCode(string method) =>
        Assert.Null(RemoteAccess.Refusal(method, null, RemoteAccess.Read));

    [Fact]
    public void Permits_IsTheWindow_OrAFullCloudViewer()
    {
        Assert.True(RemoteAccess.Permits(Actor.Window));
        Assert.True(RemoteAccess.Permits(Actor.CloudViewer("o@example.test")));
        Assert.False(RemoteAccess.Permits(Actor.CloudViewer("v@example.test", RemoteAccess.Read)));
        Assert.False(RemoteAccess.Permits(null));
        foreach (var other in new[] { new Actor(Actor.Concierge, Actor.LocalUser), Actor.ExternalClient("claude-code"), new Actor(Actor.Trigger, null), new Actor(Actor.Agent, null) })
            Assert.False(RemoteAccess.Permits(other));
    }

    [Fact]
    public async Task ARelayedCall_RunsAsTheViewer_AndTheOverviewCarriesNoViewerGroups()
    {
        using var dir = new TempDb();
        Actor? seen = null;
        await using var link = new CloudLink(dir.Dir, (method, _, _) =>
        {
            seen = Actor.Current;
            return Task.FromResult<JsonNode?>(new JsonObject { ["echo"] = method });
        }, new AppEvents());
        JsonObject? reply = null;
        Task Send(JsonObject m) { reply = m; return Task.CompletedTask; }

        await link.AnswerAsync(Call("v1", 1, "app.overview", null), Send, Ct);
        Assert.Null(reply!["result"]!["cloudAllows"]);
        Assert.Equal((Actor.Cloud, "person@example.com", RemoteAccess.Full), (seen!.Via, seen.User, seen.Access));

        await link.AnswerAsync(Call("v1", 2, "hostTerminal.start", new JsonObject { ["name"] = "x" }), Send, Ct);
        Assert.Equal("hostTerminal.start", reply!["result"]!["echo"]!.GetValue<string>());

        seen = null;
        var visitor = Call("v2", 3, "hostTerminal.start", null);
        visitor["access"] = "read";
        await link.AnswerAsync(visitor, Send, Ct);
        Assert.Null(seen);
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, reply!["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public void Health_LeavesOutTheCloudLinkCheck_AndConnectionsForAVisitorOnly()
    {
        JsonObject Health() => new() { ["checks"] = new JsonArray(new JsonObject { ["id"] = "cloudLink" }, new JsonObject { ["id"] = "connections" }, new JsonObject { ["id"] = "git" }) };
        string Ids(JsonObject h) => string.Join(",", h["checks"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()));

        var full = Health();
        RemoteAccess.ShapeResult("ops.doctor", full, RemoteAccess.Full);
        var read = Health();
        RemoteAccess.ShapeResult("ops.doctorLast", read, RemoteAccess.Read);

        Assert.Equal("connections,git", Ids(full));
        Assert.Equal("git", Ids(read));
    }

    // ------------------------------------------------------------------------------------------- what goes up

    [Fact]
    public void WhatGoesUp_AgentTerminalsToo_ButNotTheCompanionTheDevicesOrTheWindowsCodeSessions()
    {
        static JsonObject Push(string ev, string channel) => new() { ["event"] = ev, ["data"] = new JsonObject { ["channel"] = channel } };
        Assert.True(CloudLink.Forwards(Push("terminal.output", "agent-test:claude")));
        Assert.True(CloudLink.Forwards(Push("terminal.state", "agent-test:grok")));
        Assert.True(CloudLink.Forwards(Yawble.Core.Agents.AgentTestSessions.ChangedEvent));
        Assert.True(CloudLink.Forwards(Push("terminal.output", "member:3")));
        Assert.True(CloudLink.Forwards(new JsonObject { ["event"] = "app.changed", ["data"] = null }));
        Assert.False(CloudLink.Forwards(new JsonObject { ["event"] = "companion.changed" }));
        Assert.False(CloudLink.Forwards(DeviceKeys.ChangedEvent));
        Assert.False(CloudLink.Forwards(ActionDeliveryClient.ChangedEvent));
        // A code change goes up for a session a cloud viewer opened only.
        Assert.True(CloudLink.Forwards(new JsonObject { ["event"] = "code.changed", ["data"] = new JsonObject { ["cloud"] = true } }));
        Assert.False(CloudLink.Forwards(new JsonObject { ["event"] = "code.changed", ["data"] = new JsonObject { ["cloud"] = false } }));
        Assert.Equal("full", CloudLink.PushMessage(Push("terminal.output", "agent-test:claude"))![PushAccess.Field]!.GetValue<string>());
    }

    // ------------------------------------------------------------------------------------------- a real local site (opt-in)

    /// <summary>
    /// Opt-in (YAWBLE_REAL_LOOPBACK=1): the fake site is a real HttpListener on a loopback port and the link reaches it over
    /// real HTTP and a real WebSocket.
    /// </summary>
    [Fact]
    public async Task AttachesWhenApproved_AnswersRemoteCallsThroughTheDispatcher_PushesWhileViewed_AndForgetsWhenDetached()
    {
        Gateway.GatewayFixture.SkipUnlessRealLoopback("a fake cloud site on a real HttpListener, reached over real HTTP and a WebSocket");
        if (!HttpListener.IsSupported) Assert.Skip("HttpListener is not supported here");
        using var dir = new TempDb();
        await using var site = FakeSite.Start();
        var events = new AppEvents();
        var calls = new List<string>();
        await using var link = new CloudLink(dir.Dir, (method, p, _) =>
        {
            lock (calls) calls.Add(method);
            return Task.FromResult<JsonNode?>(new JsonObject { ["echo"] = method, ["teamId"] = p?["teamId"]?.DeepClone() });
        }, events);
        // The site's own detach is not the person's: the list of compared computers stays.
        link.PersonDetached = () => Assert.Fail("a detach by the site was told as the person's");

        var pairing = await link.StartPairingAsync(site.Url, Ct);
        Assert.Equal("starting", pairing["state"]!.GetValue<string>());
        Assert.Equal(new Uri(new Uri(site.Url), "attach?code=ABCD-2345").ToString(), pairing["pairUrl"]!.GetValue<string>());

        site.Claim(); // a person asked and an Org Admin approved
        var ws = await site.Instance.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var hello = await site.ReceiveAsync(ws);
        Assert.Equal("hello", hello["type"]!.GetValue<string>());
        await WaitFor(() => State(link) == "connected");
        Assert.Equal("Platform", link.Status()["workgroup"]!.GetValue<string>());
        Assert.Equal("pat@example.com", link.Status()["attachedBy"]!.GetValue<string>());

        await site.SendAsync(ws, new JsonObject { ["type"] = "viewers", ["users"] = new JsonArray("person@example.com") });
        await WaitFor(() => link.Status()["viewers"]!.AsArray().Count == 1);

        await site.SendAsync(ws, Call("v1", 1, "teams.create", new JsonObject { ["teamId"] = 7 }));
        var answer = await site.ReceiveUntilAsync(ws, m => m["type"]?.GetValue<string>() == "result");
        Assert.Equal("teams.create", answer["result"]!["echo"]!.GetValue<string>());

        await site.SendAsync(ws, Call("v1", 2, "link.forget", null));
        var refused = await site.ReceiveUntilAsync(ws, m => m["type"]?.GetValue<string>() == "result");
        Assert.Equal("remote_refused", refused["error"]!["code"]!.GetValue<string>());
        lock (calls) Assert.Equal(["teams.create"], calls);

        events.Publish("companion.changed", null);
        events.Publish("terminal.output", new JsonObject { ["channel"] = "member:1", ["data"] = "aGk=" });
        var sawCompanion = false;
        var pushed = await site.ReceiveUntilAsync(ws, m =>
        {
            if (m["event"]?.GetValue<string>()?.StartsWith("companion.", StringComparison.Ordinal) == true) sawCompanion = true;
            return m["type"]?.GetValue<string>() == "event" && m["event"]?.GetValue<string>() == "terminal.output";
        });
        Assert.False(sawCompanion);
        Assert.Equal("full", pushed["access"]!.GetValue<string>());

        var audit = await File.ReadAllLinesAsync(link.AuditFile, Ct);
        Assert.Contains(audit, l => l.Contains("person@example.com\tteams.create\tdone"));
        Assert.Contains(audit, l => l.Contains("link.forget\trefused"));

        // Detached on the site: the core forgets its id and secret (the install id stays).
        await site.SendAsync(ws, new JsonObject { ["type"] = "detached" });
        await WaitFor(() => State(link) == "off");
        Assert.Null(ReadFile(dir)["instanceId"]);
        Assert.NotNull(ReadFile(dir)["installId"]);
    }

    // ------------------------------------------------------------------------------------------- helpers

    private static CloudLink Link(TempDb dir, FakeCloud cloud, AppEvents? events = null, TaskCompletionSource<LinkSettings>? opened = null,
        List<TimeSpan>? waits = null) =>
        new(dir.Dir, (_, _, _) => Task.FromResult<JsonNode?>(null), events ?? new AppEvents())
        {
            Http = new HttpClient(cloud),
            Wait = (d, ct) =>
            {
                if (waits is not null) lock (waits) waits.Add(d);
                return Task.Delay(5, ct);
            },
            // The link connects once approved: the socket is never opened here, the attempt is only seen.
            OpenSocket = async (s, ct) =>
            {
                opened?.TrySetResult(s);
                await Task.Delay(Timeout.Infinite, ct);
                throw new OperationCanceledException(ct);
            },
        };

    private static string State(CloudLink link) => link.Status()["state"]!.GetValue<string>();

    private static JsonObject ReadFile(TempDb dir) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(dir.Dir, "cloud-link.json")))!.AsObject();

    private static (HttpStatusCode, JsonObject?) Awaiting() => (HttpStatusCode.Accepted, new JsonObject
    {
        ["state"] = "awaiting", ["org"] = "Acme", ["workgroup"] = "Platform", ["requestedBy"] = "pat@example.com", ["expiresAt"] = "2099-01-02T00:00:00Z",
    });

    private static (HttpStatusCode, JsonObject?) Approved() => (HttpStatusCode.OK, new JsonObject
    {
        ["instanceId"] = "i1", ["secret"] = "s1", ["instanceName"] = "Dev box", ["org"] = "Acme", ["workgroup"] = "Platform", ["attachedBy"] = "pat@example.com",
    });

    private static JsonObject Call(string session, int id, string method, JsonObject? p) => new()
    {
        ["type"] = "call", ["session"] = session, ["id"] = id, ["method"] = method, ["params"] = p, ["user"] = "person@example.com", ["access"] = "full",
    };

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Delay(20, Ct);
        }
    }

    /// <summary>The cloud's attach routes as the link calls them (docs of the site: pairing, poll, cancel, detach).</summary>
    private sealed class FakeCloud : HttpMessageHandler
    {
        private readonly Lock _lock = new();
        private (HttpStatusCode Status, JsonObject? Body) _poll = (HttpStatusCode.Accepted, new JsonObject { ["state"] = "unclaimed" });
        private int _polls;

        /// <summary>What the next polls answer.</summary>
        public (HttpStatusCode Status, JsonObject? Body) Poll
        {
            get { lock (_lock) return _poll; }
            set { lock (_lock) _poll = value; }
        }

        public HttpStatusCode PairStatus { get; init; } = HttpStatusCode.OK;
        public HttpStatusCode CancelStatus { get; set; } = HttpStatusCode.OK;
        public volatile bool Unreachable;
        public JsonObject? PairBody { get; private set; }
        public int Polls => Volatile.Read(ref _polls);
        public List<string?> PollSecrets { get; } = [];
        public List<string?> CancelSecrets { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Unreachable) throw new HttpRequestException("No connection could be made");
            var path = request.RequestUri!.AbsolutePath;
            var secret = request.Headers.TryGetValues("X-Poll-Secret", out var values) ? values.FirstOrDefault() : null;
            if (path == "/api/link/pair" && request.Method == HttpMethod.Post)
            {
                PairBody = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
                return PairStatus != HttpStatusCode.OK ? Answer(PairStatus, null)
                    : Answer(HttpStatusCode.OK, new JsonObject { ["pairingId"] = "p1", ["pollSecret"] = "poll", ["code"] = "ABCD-2345", ["expiresAt"] = "2099-01-01T00:00:00Z" });
            }
            if (path == "/api/link/pair/p1/cancel" && request.Method == HttpMethod.Post)
            {
                lock (CancelSecrets) CancelSecrets.Add(secret);
                if (secret != "poll") return Answer(HttpStatusCode.NotFound, null);
                return Answer(CancelStatus, CancelStatus == HttpStatusCode.OK ? new JsonObject { ["state"] = "cancelled" } : new JsonObject { ["error"] = "approved" });
            }
            if (path == "/api/link/pair/p1" && request.Method == HttpMethod.Get)
            {
                lock (PollSecrets) PollSecrets.Add(secret);
                Interlocked.Increment(ref _polls);
                if (secret != "poll") return Answer(HttpStatusCode.NotFound, null);
                var (status, body) = Poll;
                return Answer(status, body?.DeepClone().AsObject());
            }
            return Answer(HttpStatusCode.NotFound, null);
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, JsonObject? body) => new(status)
        {
            Content = new StringContent(body?.ToJsonString() ?? "", Encoding.UTF8, "application/json"),
        };
    }

    /// <summary>A cloud site of the shape the link expects, on this computer.</summary>
    private sealed class FakeSite : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private volatile bool _claimed;
        public string Url { get; }
        public TaskCompletionSource<WebSocket> Instance { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private FakeSite(int port)
        {
            Url = $"http://localhost:{port}/";
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        public static FakeSite Start()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return new FakeSite(port);
        }

        public void Claim() => _claimed = true;

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext c;
                try { c = await _listener.GetContextAsync(); } catch (Exception) { return; }
                _ = Task.Run(() => HandleAsync(c));
            }
        }

        private async Task HandleAsync(HttpListenerContext c)
        {
            var path = c.Request.Url!.AbsolutePath;
            if (path == "/api/link/pair" && c.Request.HttpMethod == "POST")
            {
                await Json(c, 200, new JsonObject { ["pairingId"] = "p1", ["pollSecret"] = "poll", ["code"] = "ABCD-2345", ["expiresAt"] = "2099-01-01T00:00:00Z" });
            }
            else if (path == "/api/link/pair/p1")
            {
                if (c.Request.Headers["X-Poll-Secret"] != "poll") await Json(c, 404, []);
                else if (!_claimed) await Json(c, 202, new JsonObject { ["state"] = "unclaimed" });
                else await Json(c, 200, new JsonObject { ["instanceId"] = "i1", ["secret"] = "s1", ["instanceName"] = "Dev box", ["org"] = "Acme", ["workgroup"] = "Platform", ["attachedBy"] = "pat@example.com" });
            }
            else if (path == "/api/link/ws" && c.Request.IsWebSocketRequest)
            {
                if (c.Request.Headers["Authorization"] != "Bearer i1.s1")
                {
                    c.Response.StatusCode = 401;
                    c.Response.Close();
                    return;
                }
                var ws = await c.AcceptWebSocketAsync(null);
                Instance.TrySetResult(ws.WebSocket);
            }
            else
            {
                await Json(c, 404, []);
            }
        }

        private static async Task Json(HttpListenerContext c, int status, JsonObject body)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
            c.Response.StatusCode = status;
            c.Response.ContentType = "application/json";
            await c.Response.OutputStream.WriteAsync(bytes);
            c.Response.Close();
        }

        public Task SendAsync(WebSocket ws, JsonObject m) =>
            ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(m), WebSocketMessageType.Text, true, Ct);

        public async Task<JsonObject> ReceiveAsync(WebSocket ws)
        {
            var buffer = new byte[1 << 16];
            using var ms = new MemoryStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (true)
            {
                var r = await ws.ReceiveAsync(buffer, timeout.Token);
                ms.Write(buffer, 0, r.Count);
                if (r.EndOfMessage) return (JsonObject)JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray()))!;
            }
        }

        public async Task<JsonObject> ReceiveUntilAsync(WebSocket ws, Func<JsonObject, bool> match)
        {
            while (true)
            {
                var m = await ReceiveAsync(ws);
                if (match(m)) return m;
            }
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Close();
            return ValueTask.CompletedTask;
        }
    }
}
