using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>The results-file reader on a small sample of each format, and on files that are bad, missing or foreign.</summary>
public class HostRunResultsTests
{
    private static string Sample(string name) => Path.Combine(AppContext.BaseDirectory, "Tasks", "Fixtures", name);

    [Fact]
    public void JUnit_counts_and_failures()
    {
        var r = HostRunResults.ReadFile(Sample("sample-junit.xml"));
        Assert.NotNull(r);
        Assert.Equal("junit", r.Format);
        Assert.Equal((2, 2, 1), (r.Passed, r.Failed, r.Skipped));
        Assert.Equal(2, r.Failures.Count);
        Assert.Equal("Calc.Div.divides", r.Failures[0].Name);
        Assert.Equal("expected 2 but was 3\nline two\nline three\nline four\nline five", r.Failures[0].Message);
        Assert.Equal("Calc.Div.by_zero", r.Failures[1].Name);
        Assert.Equal("boom", r.Failures[1].Message);
    }

    [Fact]
    public void Trx_counts_and_failures()
    {
        var r = HostRunResults.ReadFile(Sample("sample.trx"));
        Assert.NotNull(r);
        Assert.Equal("trx", r.Format);
        Assert.Equal((2, 1, 1), (r.Passed, r.Failed, r.Skipped));
        var f = Assert.Single(r.Failures);
        Assert.Equal("Divides", f.Name);
        Assert.Equal("Assert.Equal() Failure\nExpected: 2\nActual:   3", f.Message);
    }

    [Fact]
    public void Playwright_counts_failures_and_strips_colour_codes()
    {
        var r = HostRunResults.ReadFile(Sample("sample-playwright.json"));
        Assert.NotNull(r);
        Assert.Equal("playwright", r.Format);
        Assert.Equal((2, 2, 1), (r.Passed, r.Failed, r.Skipped));
        Assert.Equal("login.spec.ts > rejects bad password", r.Failures[0].Name);
        Assert.Equal("Expected: visible\nReceived: hidden", r.Failures[0].Message);
        Assert.Equal("login.spec.ts > admin > deletes user", r.Failures[1].Name);
        Assert.Equal("Timeout 30000ms exceeded", r.Failures[1].Message);
    }

    [Fact]
    public void A_bare_testsuite_root_is_junit()
    {
        var r = HostRunResults.Parse("<testsuite><testcase name='a'/><testcase name='b'><failure/></testcase></testsuite>");
        Assert.NotNull(r);
        Assert.Equal((1, 1, 0), (r.Passed, r.Failed, r.Skipped));
        Assert.Equal("b", r.Failures[0].Name);
    }

    [Fact]
    public void Failures_are_capped_at_200_but_counts_are_not()
    {
        var cases = string.Concat(Enumerable.Range(0, 250).Select(i => $"<testcase name='t{i}'><failure message='m'/></testcase>"));
        var r = HostRunResults.Parse($"<testsuite>{cases}</testsuite>");
        Assert.NotNull(r);
        Assert.Equal(250, r.Failed);
        Assert.Equal(200, r.Failures.Count);
    }

    [Fact]
    public void A_byte_order_mark_and_leading_blank_lines_are_fine()
        => Assert.NotNull(HostRunResults.Parse("\uFEFF\r\n<testsuite><testcase name='a'/></testsuite>"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("plain text")]
    [InlineData("<testsuite><testcase")]
    [InlineData("<html><body/></html>")]
    [InlineData("{ not json")]
    [InlineData("{\"other\": 1}")]
    [InlineData("[1,2]")]
    [InlineData("<!DOCTYPE x [<!ENTITY a \"b\">]><testsuite><testcase name='&a;'/></testsuite>")]
    public void Bad_or_unknown_content_gives_null(string? content)
        => Assert.Null(HostRunResults.Parse(content));

    [Fact]
    public void A_missing_file_or_an_empty_path_gives_null()
    {
        Assert.Null(HostRunResults.ReadFile(Path.Combine(AppContext.BaseDirectory, "no-such-results.xml")));
        Assert.Null(HostRunResults.ReadFile(""));
        Assert.Null(HostRunResults.ReadFile(null));
        Assert.Null(HostRunResults.ReadFile(AppContext.BaseDirectory));
    }
}
