using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Scripts;
using Yawble.Core.Tasks;

namespace Yawble.Core.Tests.Concierge;

/// <summary>The Concierge's times are local with the zone named, from one helper, around local midnight.</summary>
public class ConciergeTimeTests
{
    private static TimeZoneInfo NewYork()
    {
        foreach (var id in new[] { "America/New_York", "Eastern Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
        }
        throw new InvalidOperationException("no New York zone on this computer");
    }

    // 2026-12-21 04:30 UTC is 23:30 on the 20th in New York; 05:30 UTC is 00:30 on the 21st.
    private static readonly DateTimeOffset BeforeMidnight = new(2026, 12, 21, 4, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AfterMidnight = new(2026, 12, 21, 5, 30, 0, TimeSpan.Zero);

    [Fact]
    public void TheHelper_ShowsLocalTime_WithTheZoneNamed_AcrossLocalMidnight()
    {
        var ny = NewYork();
        Assert.Equal($"2026-12-20 23:30 ({ny.Id})", ConciergeTime.Text(BeforeMidnight, ny));
        Assert.Equal($"2026-12-21 00:30 ({ny.Id})", ConciergeTime.Text(AfterMidnight, ny));
        using var zone = ConciergeTime.Use(ny);
        Assert.Equal($"2026-12-20 23:30 ({ny.Id})", ConciergeTime.Text(BeforeMidnight));
        Assert.Equal($"2026-12-21 00:30 ({ny.Id})", ConciergeTime.Text("2026-12-21T05:30:00.0000000Z"));
        Assert.Equal("", ConciergeTime.Text((string?)null));
        Assert.Equal("not a time", ConciergeTime.Text("not a time"));
    }

    [Fact]
    public void TheZoneOverride_IsGivenBack_WhenDisposed()
    {
        var before = ConciergeTime.Zone;
        using (ConciergeTime.Use(TimeZoneInfo.Utc)) Assert.Equal("UTC", ConciergeTime.Zone.Id);
        Assert.Equal(before.Id, ConciergeTime.Zone.Id);
    }

    [Fact]
    public void ThePromptsNow_IsLocalWithTheZone()
    {
        var ny = NewYork();
        using var zone = ConciergeTime.Use(ny);
        var prompt = ConciergePrompt.Build("(teams)", null, "", [], BeforeMidnight);
        Assert.Contains($"2026-12-20 23:30 ({ny.Id})", prompt);
        Assert.DoesNotContain("UTC)", prompt.Split("## Now")[1].Split("## Teams")[0]);
    }

    [Fact]
    public void AStall_SaysItsLocalSince_WithTheZone()
    {
        var ny = NewYork();
        using var zone = ConciergeTime.Use(ny);
        Assert.Equal($"stalled since 2026-12-20 23:30 ({ny.Id}), raised to the person (Needs you)",
            new DeliverableStall(1, BeforeMidnight, 0, null, true, AfterMidnight).Words());
    }

    [Fact]
    public void AHostRunLine_SaysItsLocalStart_WithTheZone()
    {
        var ny = NewYork();
        using var zone = ConciergeTime.Use(ny);
        var run = new RunningTaskRun(7, "test-ref", 1, null, "2026-12-21T05:30:00.0000000Z", null) { State = "queued" };
        Assert.Equal($"run 7 test-ref queued, since 2026-12-21 00:30 ({ny.Id})", HostTaskRunText.ActivityLine(run, AfterMidnight));
    }

    [Fact]
    public void TheDailyReportStarter_UsesTheLocalDate_NotTheUtcOne()
    {
        var code = ScriptStarters.Find("daily-report")!.Main;
        Assert.DoesNotContain("toISOString", code);
        Assert.Contains("getFullYear()", code);
        Assert.Contains("getDate()", code);
    }
}
