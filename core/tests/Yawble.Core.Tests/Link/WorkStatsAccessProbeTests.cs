using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Link;

public class WorkStatsAccessProbeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    [Theory]
    [InlineData("read")]
    [InlineData("full")]
    public async Task WorkStatsCallPassesWhenAllowedAndIsRefusedWithoutDispatchWhenOff(string access)
    {
        using var dir = new TempDb();
        var calls = new List<string>();
        Attach(dir.Dir, new CloudAllows(WorkStats: true));
        await using (var allowed = new CloudLink(dir.Dir, (m, _, _) => {
            calls.Add(m);
            return Task.FromResult<JsonNode?>(new JsonObject { ["probe"] = true });
        }, new AppEvents()))
        {
            var answer = await AnswerAsync(allowed, "stats.workSeries", null, access);
            Assert.Null(answer["error"]);
            Assert.True(answer["result"]!["probe"]!.GetValue<bool>());
            Assert.Equal(new[] { "stats.workSeries" }, calls);
        }
        calls.Clear();
        Attach(dir.Dir, CloudAllows.None);
        await using var denied = new CloudLink(dir.Dir, (m, _, _) => {
            calls.Add(m);
            return Task.FromResult<JsonNode?>(new JsonObject());
        }, new AppEvents());
        var refusal = await AnswerAsync(denied, "stats.workSeries", null, access);
        Assert.Equal("remote_refused", refusal["error"]!["code"]!.GetValue<string>());
        Assert.Equal(CloudAllows.Refusal(CloudGroup.WorkStats), refusal["error"]!["message"]!.GetValue<string>());
        Assert.Empty(calls);
    }
    private static void Attach(string dir, CloudAllows allows) =>
        File.WriteAllText(Path.Combine(dir, "cloud-link.json"), JsonSerializer.Serialize(
            new LinkSettings("https://site.test", "i1", "s1", "pc", "org", "wg").WithAllows(allows), new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    private static async Task<JsonObject> AnswerAsync(CloudLink link, string method, JsonObject? p, string access)
    {
        JsonObject? sent = null;
        var call = new JsonObject { ["type"] = "call", ["session"] = "s1", ["id"] = 1, ["method"] = method, ["params"] = p, ["user"] = "owner@example.test", ["access"] = access };
        await link.AnswerAsync(call, m => { sent = m; return Task.CompletedTask; }, Ct);
        return sent!;
    }
}
