using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The routine test-health review the app queues to the Manager: every N completed deliverables, or weekly when the team
/// completed one that week, never without a test run record, one open at a time. The engine is never started: the review
/// item is only written, and no run begins.
/// </summary>
public class TestHealthReviewTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Kit : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public BusEngine Engine = null!;
        public long Alpha;
        public bool HasRuns = true;

        public async Task StartAsync(int every = BusEngine.DefaultTestHealthReviewEvery)
        {
            Engine = new BusEngine(Db.OpenStore(), new ScriptedRunner(), new BusOptions { TestHealthReviewEvery = every, HasTestRuns = _ => HasRuns });
            await Engine.CreateTeamAsync("Alpha", ct: Ct);
            using var store = Db.OpenStore();
            Alpha = store.Teams().Single(t => t.Name == "Alpha").Id;
        }

        /// <summary>Completed deliverables of the team; the seq of the last completion.</summary>
        public long Complete(int count, string payload = "{\"text\":\"work\"}")
        {
            using var store = Db.OpenStore();
            long last = 0;
            for (var i = 0; i < count; i++)
            {
                var root = store.Append(new NewMessage(MessageTypes.InstructionPrefix + "alpha/manager", payload, MessageTypes.PersonSource));
                last = store.Append(new NewMessage(MessageTypes.DeliverableCompleted, "{}", "alpha/manager", root.Seq)).Seq;
            }
            return last;
        }

        public void Age(TimeSpan by, long fromSeq = 0, long toSeq = long.MaxValue)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE messages SET occurred_at = $at WHERE seq >= $from AND seq <= $to AND type = 'deliverable.completed';";
            cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.Subtract(by).ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$from", fromSeq);
            cmd.Parameters.AddWithValue("$to", toSeq);
            cmd.ExecuteNonQuery();
        }

        public int Items()
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM messages WHERE json_valid(payload) AND json_extract(payload, '$.testHealthReview') = $t;";
            cmd.Parameters.AddWithValue("$t", Alpha);
            return (int)(long)cmd.ExecuteScalar()!;
        }

        public long LastItemSeq()
        {
            using var store = Db.OpenStore();
            return store.LastTestHealthReviewItem(Alpha)!.Value.Seq;
        }

        public Task Check() => Engine.QueueTestHealthReviewAsync(Alpha, Ct);

        public async ValueTask DisposeAsync()
        {
            if (Engine is not null) await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task TheTenthCompletedDeliverableQueuesAReview_TheNinthDoesNot()
    {
        await using var kit = new Kit();
        await kit.StartAsync();
        kit.Complete(9);
        await kit.Check();
        Assert.Equal(0, kit.Items());
        kit.Complete(1);
        await kit.Check();
        Assert.Equal(1, kit.Items());
        using var store = kit.Db.OpenStore();
        Assert.NotNull(store.LastTestHealthReview(kit.Alpha));
        var item = store.Find(kit.LastItemSeq())!;
        Assert.Equal(BusEngine.TestHealthReviewText, JsonNode.Parse(item.Payload)!["text"]!.GetValue<string>());
        Assert.Equal(kit.Alpha, BusStore.TestHealthReviewOf(item));
        Assert.Equal("Review your team's test runs (skills_get test-health-review). Change no code: write the report; file a backlog item only for a real fault.", BusEngine.TestHealthReviewText);
    }

    [Fact]
    public async Task AWeekWithActivityQueuesAReview_AnIdleWeekDoesNot()
    {
        await using var kit = new Kit();
        await kit.StartAsync();
        var first = kit.Complete(2);
        var last = kit.Complete(1);
        kit.Age(TimeSpan.FromDays(9), toSeq: first);
        kit.Age(TimeSpan.FromDays(2), fromSeq: last);
        await kit.Check();
        Assert.Equal(1, kit.Items());

        await using var idle = new Kit();
        await idle.StartAsync();
        idle.Complete(3);
        idle.Age(TimeSpan.FromDays(9));
        await idle.Check();
        Assert.Equal(0, idle.Items());

        await using var young = new Kit();
        await young.StartAsync();
        young.Complete(3);
        young.Age(TimeSpan.FromDays(3));
        await young.Check();
        Assert.Equal(0, young.Items());
    }

    [Fact]
    public async Task ATeamWithNoTestRunsIsNeverAsked_AndNothingCompletedNeverQueues()
    {
        await using var kit = new Kit();
        await kit.StartAsync();
        kit.HasRuns = false;
        kit.Complete(12);
        await kit.Check();
        Assert.Equal(0, kit.Items());
        kit.HasRuns = true;
        await kit.Check();
        Assert.Equal(1, kit.Items());

        await using var none = new Kit();
        await none.StartAsync();
        await none.Check();
        Assert.Equal(0, none.Items());
    }

    [Fact]
    public async Task OnlyOneReviewIsOpen_AndTheNextComesAfterItEnds_CountingNothingBeforeIt()
    {
        await using var kit = new Kit();
        await kit.StartAsync();
        kit.Complete(10);
        await kit.Check();
        kit.Complete(10);
        await kit.Check();
        Assert.Equal(1, kit.Items()); // still open

        // The review ends (its own completion counts for nothing); the ten completed since it was queued bring the next.
        using (var store = kit.Db.OpenStore())
            store.Append(new NewMessage(MessageTypes.DeliverableCompleted, "{}", "alpha/manager", kit.LastItemSeq()));
        await kit.Check();
        Assert.Equal(2, kit.Items());
        await kit.Check();
        Assert.Equal(2, kit.Items()); // open again: no third

        // Ended, with only nine deliverables since: none.
        using (var store = kit.Db.OpenStore())
            store.Append(new NewMessage(MessageTypes.DeliverableCompleted, "{}", "alpha/manager", kit.LastItemSeq()));
        kit.Complete(9);
        await kit.Check();
        Assert.Equal(2, kit.Items());
    }

    [Fact]
    public async Task RetroAndLessonsReviewDeliverablesDoNotCount()
    {
        await using var kit = new Kit();
        await kit.StartAsync();
        kit.Complete(5);
        kit.Complete(3, "{\"text\":\"retro\",\"retroOf\":4}");
        kit.Complete(2, "{\"text\":\"review\",\"lessonsReview\":1}");
        await kit.Check();
        Assert.Equal(0, kit.Items());
        kit.Complete(5);
        await kit.Check();
        Assert.Equal(1, kit.Items());
    }

    [Fact]
    public async Task TeamSettingsLine_HasNoDateBeforeTheFirstReview_AndThenWhenItWasQueued()
    {
        await using var kit = new Kit();
        await kit.StartAsync();
        var skills = new Yawble.Core.Skills.SkillCatalog(kit.Db.ConnectionString);
        Assert.Null(skills.Lessons(kit.Alpha).TestHealthReviewAt);
        kit.Complete(10);
        await kit.Check();
        var at = skills.Lessons(kit.Alpha).TestHealthReviewAt;
        Assert.NotNull(at);
        using var store = kit.Db.OpenStore();
        Assert.Equal(store.LastTestHealthReview(kit.Alpha), DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task TheSettingChangesHowManyDeliverablesBringAReview()
    {
        await using var kit = new Kit();
        await kit.StartAsync(every: 3);
        kit.Complete(2);
        await kit.Check();
        Assert.Equal(0, kit.Items());
        kit.Complete(1);
        await kit.Check();
        Assert.Equal(1, kit.Items());
    }

    [Fact]
    public void TheMarkerRoundTrips_AndIsNotALessonsReviewOrARetro()
    {
        var payload = BatchText.InstructionPayload(BusEngine.TestHealthReviewText, new JsonObject { [BusEngine.TestHealthReviewMarker] = 7 });
        Assert.Equal("testHealthReview", BusEngine.TestHealthReviewMarker);
        Assert.Equal(7, BusStore.TestHealthReviewOf(MessageTypes.InstructionPrefix + "alpha/manager", payload));
        Assert.Null(BusStore.TestHealthReviewOf(MessageTypes.Progress, payload));
        Assert.Null(BusStore.TestHealthReviewOf(MessageTypes.InstructionPrefix + "alpha/manager", "{\"text\":\"x\"}"));
        Assert.Null(BusStore.LessonsReviewOf(MessageTypes.InstructionPrefix + "alpha/manager", payload));
        Assert.Null(BusStore.RetroOf(MessageTypes.InstructionPrefix + "alpha/manager", payload));
    }
}
