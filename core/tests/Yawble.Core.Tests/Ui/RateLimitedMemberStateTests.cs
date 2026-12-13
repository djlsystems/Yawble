using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Ui;

/// <summary>
/// board.list's memberState carries the last run's failure class and reason. A class "rate" run whose reason
/// says it is rate limited still has attention "failed"; the window reads the class and the reason.
/// </summary>
public class RateLimitedMemberStateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BoardList_SendsTheRateClassAndReason_AndAttentionStaysFailed()
    {
        const string reason = "rate limited; next run no sooner than 2026-12-14 01:02:03 UTC";
        using var db = new TempDb();
        var runner = new ScriptedRunner()
            .On("Alpha/Ada", (_, _) => Task.FromResult(new RunResult(false, reason, FailureClasses.Rate)));
        var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { MaxConcurrentAgents = () => 3, SafetyPoll = TimeSpan.FromSeconds(30) });
        try
        {
            await engine.CreateTeamAsync("Alpha", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await engine.PersonTellAsync("Alpha", "Ada", "job", ct: Ct);
            await engine.StartAsync(Ct);
            await Wait.UntilAsync(
                async () => await engine.IsQuiescentAsync(Ct) && runner.AdmittedNames().Contains("Alpha/Ada"),
                "Ada's rate-limited run ended", TimeSpan.FromSeconds(20));

            var board = new BoardService(new BoardStore(db.ConnectionString), engine);
            var list = (await board.DispatchAsync("board.list", new JsonObject { ["team"] = "Alpha" }, Ct))!["cards"]!.AsArray()
                .Select(n => n!.AsObject()).ToDictionary(n => n["member"]!.GetValue<string>());
            var state = list["Ada"]["memberState"]!.AsObject();
            Assert.Equal("idle", state["state"]!.GetValue<string>());
            Assert.Equal("failed", state["attention"]!.GetValue<string>());
            Assert.Equal(FailureClasses.Rate, state["lastRunFailureClass"]!.GetValue<string>());
            Assert.Equal(reason, state["lastRunReason"]!.GetValue<string>());
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }
}
