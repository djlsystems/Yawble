using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Link;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// The browser list over the Cloud Link: devices.report (on connect and on change, at most 200 rows) and the removal of a
/// person's own browser (device.remove, answered device.remove.result). Fakes only: no socket, no network.
/// </summary>
public class DeviceListTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Ada = "ada@example.com";
    private const string Bo = "bo@example.com";

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-devlist-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string NewKey(out string publicKey)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spki = key.ExportSubjectPublicKeyInfo();
        publicKey = DeviceKeys.ToBase64Url(spki);
        return DeviceKeys.KidOf(spki);
    }

    private static string Enrol(DeviceKeys d, string user, string name = "Laptop")
    {
        var kid = NewKey(out var pub);
        d.Enroll(user, "full", new JsonObject { ["deviceName"] = name, ["publicKey"] = pub });
        d.Approve(new JsonObject { ["kid"] = kid, ["access"] = "full" });
        return kid;
    }

    private static List<string> Kids(DeviceKeys d) =>
        d.BuildReport()["devices"]!.AsArray().Select(r => r!["kid"]!.GetValue<string>()).ToList();

    [Fact]
    public void RemovingYourOwnBrowser_RemovesOnlyThatKey()
    {
        var d = new DeviceKeys(_dir);
        var lines = new List<string>();
        d.Audit = (user, method, text) => lines.Add($"{user}|{method}|{text}");
        var a1 = Enrol(d, Ada, "One");
        var a2 = Enrol(d, Ada, "Two");
        var b1 = Enrol(d, Bo);
        var r = d.RemoveOwn(Ada, a1);
        Assert.Equal("removed", r["status"]!.GetValue<string>());
        Assert.Null(r["code"]);
        Assert.Equal(a1, r["kid"]!.GetValue<string>());
        Assert.DoesNotContain(a1, Kids(d));
        Assert.Contains(a2, Kids(d));
        Assert.Contains(b1, Kids(d));
        Assert.Contains(lines, l => l.StartsWith($"{Ada}|device.remove|removed from Yawble Cloud by {Ada}", StringComparison.Ordinal));
    }

    [Fact]
    public void RemovingTheLastBrowser_KeepsNobodyElsesAccess()
    {
        var d = new DeviceKeys(_dir);
        var a = Enrol(d, Ada);
        var b = Enrol(d, Bo);
        d.RemoveOwn(Ada, a);
        var people = d.ToJson()["people"]!.AsArray();
        var bo = Assert.Single(people)!;
        Assert.Equal(Bo, bo["user"]!.GetValue<string>());
        Assert.Equal(b, bo["devices"]![0]!["kid"]!.GetValue<string>());
    }

    [Fact]
    public void AnotherPersonsBrowser_IsRefused_AndNothingChanges()
    {
        var d = new DeviceKeys(_dir);
        var lines = new List<string>();
        d.Audit = (user, method, text) => lines.Add(text);
        var a = Enrol(d, Ada);
        var before = d.ToJson().ToJsonString();
        var r = d.RemoveOwn(Bo, a);
        Assert.Equal("refused", r["status"]!.GetValue<string>());
        Assert.Equal("not_yours", r["code"]!.GetValue<string>());
        Assert.Equal(before, d.ToJson().ToJsonString());
        Assert.DoesNotContain(lines, l => l.StartsWith("removed", StringComparison.Ordinal));
    }

    [Fact]
    public void AReplay_AndAnUnknownKid_AnswerUnknown_AndABadKidIsRefused()
    {
        var d = new DeviceKeys(_dir);
        var a = Enrol(d, Ada);
        Assert.Equal("removed", d.RemoveOwn(Ada, a)["status"]!.GetValue<string>());
        Assert.Equal("unknown", d.RemoveOwn(Ada, a)["status"]!.GetValue<string>());
        Assert.Equal("unknown", d.RemoveOwn(Ada, new string('a', 64))["status"]!.GetValue<string>());
        Assert.Equal("bad_kid", d.RemoveOwn(Ada, "nope")["code"]!.GetValue<string>());
        Assert.Equal("bad_kid", d.RemoveOwn(Ada, null)["code"]!.GetValue<string>());
    }

    [Fact]
    public void ARemoval_And_TheViaOfAKey_SurviveARestart()
    {
        var d = new DeviceKeys(_dir);
        var a1 = Enrol(d, Ada);
        var a2 = Enrol(d, Ada);
        d.RemoveOwn(Ada, a1);
        var again = new DeviceKeys(_dir);
        Assert.Equal([a2], Kids(again));
        Assert.Equal("window", again.BuildReport()["devices"]![0]!["via"]!.GetValue<string>());
        Assert.Equal("unknown", again.RemoveOwn(Ada, a1)["status"]!.GetValue<string>());
    }

    [Fact]
    public void TheReport_HasEveryField_AndRoundsLastUseToTheMinute()
    {
        var d = new DeviceKeys(_dir);
        var a = Enrol(d, Ada, "Ada's laptop");
        var row = d.BuildReport()["devices"]![0]!;
        Assert.Equal(a, row["kid"]!.GetValue<string>());
        Assert.Equal(DeviceKeys.Fingerprint(a), row["fingerprint"]!.GetValue<string>());
        Assert.Equal(Ada, row["user"]!.GetValue<string>());
        Assert.Equal("Ada's laptop", row["deviceName"]!.GetValue<string>());
        Assert.Equal("full", row["access"]!.GetValue<string>());
        Assert.NotNull(row["enrolledAt"]);
        Assert.Null(row["lastUsedAt"]);
        Assert.Equal("window", row["via"]!.GetValue<string>());
        Assert.DoesNotContain("publicKey", d.BuildReport().ToJsonString());
    }

    [Fact]
    public void TheReport_IsCappedAt200Rows()
    {
        var d = new DeviceKeys(_dir);
        for (var i = 0; i < DeviceKeys.MaxReportRows + 5; i++) Enrol(d, i % 2 == 0 ? Ada : Bo);
        var report = d.BuildReport();
        Assert.Equal(200, report["devices"]!.AsArray().Count);
        Assert.Equal("devices.report", report["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheLink_SendsTheReportOnConnect_AndOnChange_NeverTwiceTheSame()
    {
        var d = new DeviceKeys(_dir);
        var link = new DeviceListLink(d);
        var sent = new List<JsonObject>();
        Task Send(JsonObject m) { lock (sent) sent.Add(m); return Task.CompletedTask; }
        Enrol(d, Ada);
        await link.ConnectedAsync(Send);
        Assert.Single(sent);
        await link.ChangedAsync();
        Assert.Single(sent);
        var b = Enrol(d, Bo);
        await link.ChangedAsync();
        Assert.Equal(2, sent.Count);
        Assert.Equal(2, sent[1]["devices"]!.AsArray().Count);
        d.RemoveOwn(Bo, b);
        await link.ChangedAsync();
        Assert.Equal(3, sent.Count);
        Assert.Single(sent[2]["devices"]!.AsArray());
        link.Disconnected();
        Enrol(d, Ada);
        await link.ChangedAsync();
        Assert.Equal(3, sent.Count);
        await link.ConnectedAsync(Send);
        Assert.Equal(4, sent.Count);
    }

    [Fact]
    public async Task ASiteRemoval_IsAnsweredWithItsResult_AndOnlyForTheNamedPerson()
    {
        var d = new DeviceKeys(_dir);
        var link = new DeviceListLink(d);
        var sent = new List<JsonObject>();
        Task Send(JsonObject m) { lock (sent) sent.Add(m); return Task.CompletedTask; }
        var a = Enrol(d, Ada);
        await link.ConnectedAsync(Send);
        sent.Clear();

        await link.HandleAsync(new JsonObject { ["type"] = "device.remove", ["id"] = "r1", ["user"] = Bo, ["kid"] = a });
        var refused = sent.Single(m => m["type"]!.GetValue<string>() == "device.remove.result");
        Assert.Equal("refused", refused["status"]!.GetValue<string>());
        Assert.Equal("not_yours", refused["code"]!.GetValue<string>());
        Assert.Equal("r1", refused["id"]!.GetValue<string>());
        Assert.Equal([a], Kids(d));

        sent.Clear();
        await link.HandleAsync(new JsonObject { ["type"] = "device.remove", ["user"] = Ada, ["kid"] = a });
        var done = sent.Single(m => m["type"]!.GetValue<string>() == "device.remove.result");
        Assert.Equal("removed", done["status"]!.GetValue<string>());
        Assert.Equal(a, done["kid"]!.GetValue<string>());
        Assert.Empty(Kids(d));

        sent.Clear();
        await link.HandleAsync(new JsonObject { ["type"] = "device.remove", ["kid"] = a });
        Assert.Equal("no_user", sent.Single(m => m["type"]!.GetValue<string>() == "device.remove.result")["code"]!.GetValue<string>());
    }

    [Fact]
    public void TheHello_ListsTheCapability_OnlyWhenAsked()
    {
        Assert.Contains("deviceList", CloudLink.Hello(deviceList: true)["caps"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.DoesNotContain("deviceList", CloudLink.Hello()["caps"]!.AsArray().Select(c => c!.GetValue<string>()));
    }

    [Theory]
    [InlineData("required")]
    [InlineData("warn")]
    public async Task ARelayedUnsignedRemoval_RunsInEveryMode_ForTheCallsUser_AndNeverReachesTheDispatcher(string mode)
    {
        var dispatched = new List<string>();
        await using var link = new CloudLink(_dir, (method, p, _) => { lock (dispatched) dispatched.Add(method); return Task.FromResult<JsonNode?>(new JsonObject()); }, new AppEvents());
        link.Devices.SetSigning(new JsonObject { ["mode"] = mode });
        var a = Enrol(link.Devices, Ada);
        var b = Enrol(link.Devices, Bo);

        JsonObject Call(string user, string kid, string access = "full", string session = "viewer-1") => new()
        {
            ["type"] = "call", ["session"] = session, ["id"] = 1, ["method"] = "device.remove", ["user"] = user, ["access"] = access,
            ["params"] = new JsonObject { ["kid"] = kid },
        };
        async Task<JsonObject> Answer(JsonObject call)
        {
            JsonObject? sent = null;
            await link.AnswerAsync(call, m => { sent = m; return Task.CompletedTask; }, Ct);
            return sent!;
        }

        var others = await Answer(Call(Bo, a));
        Assert.Equal("not_yours", others["result"]!["code"]!.GetValue<string>());
        var hub = await Answer(Call(Ada, a, session: CloudLink.HubSession));
        Assert.NotNull(hub["error"]);
        var mine = await Answer(Call(Ada, a, access: "read"));
        Assert.Null(mine["error"]);
        Assert.Equal("removed", mine["result"]!["status"]!.GetValue<string>());
        Assert.Equal([b], Kids(link.Devices));
        Assert.Empty(dispatched);
    }
}
