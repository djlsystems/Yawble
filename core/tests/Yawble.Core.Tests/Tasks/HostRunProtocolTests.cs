using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>The ::yawble line protocol: each event, malformed lines that are ignored, events among normal output.</summary>
public class HostRunProtocolTests
{
    [Fact]
    public void Step_takes_the_rest_of_the_line_as_its_name()
        => Assert.Equal(new HostRunEvent.Step("Build the app"), HostRunProtocol.ParseLine("::yawble step Build the app"));

    [Fact]
    public void Summary_and_failure_take_their_text()
    {
        Assert.Equal(new HostRunEvent.Summary("12 files changed"), HostRunProtocol.ParseLine("::yawble summary 12 files changed"));
        Assert.Equal(new HostRunEvent.Failure("Calc.Div.by_zero"), HostRunProtocol.ParseLine("::yawble failure Calc.Div.by_zero"));
    }

    [Fact]
    public void Progress_with_and_without_a_unit()
    {
        Assert.Equal(new HostRunEvent.Progress(3, 10, "files"), HostRunProtocol.ParseLine("::yawble progress 3/10 files"));
        Assert.Equal(new HostRunEvent.Progress(10, 10, null), HostRunProtocol.ParseLine("::yawble progress 10/10"));
        Assert.Equal(new HostRunEvent.Progress(0, 5, "test files"), HostRunProtocol.ParseLine("::yawble progress 0/5 test files"));
    }

    [Fact]
    public void Result_with_and_without_counts()
    {
        Assert.Equal(new HostRunEvent.Result(true, null, null, null), HostRunProtocol.ParseLine("::yawble result passed"));
        Assert.Equal(new HostRunEvent.Result(false, 8, 2, 1), HostRunProtocol.ParseLine("::yawble result failed 8 passed, 2 failed, 1 skipped"));
        Assert.Equal(new HostRunEvent.Result(true, 5, null, 0), HostRunProtocol.ParseLine("::yawble result passed 5 passed, 0 skipped"));
    }

    [Fact]
    public void A_trailing_carriage_return_is_ignored()
        => Assert.Equal(new HostRunEvent.Step("x"), HostRunProtocol.ParseLine("::yawble step x\r"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("plain output")]
    [InlineData("::yawble")]
    [InlineData("::yawble ")]
    [InlineData("::yawblex step a")]
    [InlineData("  ::yawble step a")]
    [InlineData("log: ::yawble step a")]
    [InlineData("::YAWBLE step a")]
    [InlineData("::yawble step")]
    [InlineData("::yawble step   ")]
    [InlineData("::yawble summary")]
    [InlineData("::yawble failure")]
    [InlineData("::yawble unknown thing")]
    [InlineData("::yawble progress")]
    [InlineData("::yawble progress 3")]
    [InlineData("::yawble progress 3/")]
    [InlineData("::yawble progress /3")]
    [InlineData("::yawble progress a/b")]
    [InlineData("::yawble progress -1/5")]
    [InlineData("::yawble progress 1.5/5")]
    [InlineData("::yawble progress 6/5")]
    [InlineData("::yawble progress 0/0")]
    [InlineData("::yawble progress 99999999999999999999/99999999999999999999")]
    [InlineData("::yawble result")]
    [InlineData("::yawble result maybe")]
    [InlineData("::yawble result passed lots")]
    [InlineData("::yawble result passed 1 passed, x failed")]
    [InlineData("::yawble result passed 1 passed, 2 passed")]
    [InlineData("::yawble result passed -1 passed")]
    [InlineData("::yawble result passed 1 broken")]
    public void Malformed_or_foreign_lines_are_not_events(string? line)
        => Assert.Null(HostRunProtocol.ParseLine(line));

    [Fact]
    public void Events_mixed_into_normal_output_come_out_in_order()
    {
        var output = string.Join("\n",
            "restoring packages",
            "::yawble step Build",
            "warning CS0000: something",
            "::yawble progress 1/2 projects",
            "::yawble bogus",
            "::yawble progress 2/2 projects",
            "::yawble step Test",
            "::yawble failure A.b",
            "::yawble result failed 3 passed, 1 failed, 0 skipped",
            "done");
        var events = output.Split('\n').Select(HostRunProtocol.ParseLine).OfType<HostRunEvent>().ToList();
        Assert.Equal(
            [
                new HostRunEvent.Step("Build"),
                new HostRunEvent.Progress(1, 2, "projects"),
                new HostRunEvent.Progress(2, 2, "projects"),
                new HostRunEvent.Step("Test"),
                new HostRunEvent.Failure("A.b"),
                new HostRunEvent.Result(false, 3, 1, 0),
            ],
            events);
    }
}
