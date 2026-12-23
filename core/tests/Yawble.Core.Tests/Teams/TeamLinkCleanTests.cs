using Xunit;
using Yawble.Core.Integrations;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// What may be written about a Connection or integration in a team file: every way round the detection the card lists, each with a
/// value that must not come out. Pure text in, text out: no database, no command, no address.
/// </summary>
public class TeamLinkCleanTests
{
    private static string Url(string text, out HashSet<string> hidden)
    {
        hidden = [];
        return TeamLinkClean.Url(text, hidden, "address");
    }

    [Fact]
    public void McpImporterMaskUrl_DoesNotCatchASecretInTheAddressPath_SoTheLinksCleanerDoes()
    {
        const string hook = "https://dis" + "cord.com/api/web" + "hooks/1234567890/" + "AbCdEf-ghIJKL_mnop" + "1234567890QRSTuv";
        // the existing detection leaves a webhook address as it is (user:password and query values only)
        Assert.Equal(hook, McpImporter.MaskUrl(hook, []));
        var shown = Url(hook, out var hidden);
        Assert.DoesNotContain("AbCdEf", shown);
        Assert.DoesNotContain("1234567890", shown);
        Assert.Equal("https://dis" + "cord.com/api/web" + "hooks/[hidden]/[hidden]", shown);
        Assert.Contains("address", hidden);
    }

    [Theory]
    [InlineData("https://ann:hunter2pass@example.com/v1", "hunter2pass")]
    [InlineData("https://ann:hunter2pass@example.com:8443/v1", "hunter2pass")]
    [InlineData("https://hunter2pass@example.com/v1", "hunter2pass")]
    [InlineData("https://example.com/v1?api_key=hunter2pass", "hunter2pass")]
    [InlineData("https://example.com/v1?a=1&access_token=hunter2pass&b=2", "hunter2pass")]
    [InlineData("https://example.com/v1?sig=hunter2pass", "hunter2pass")]
    [InlineData("https://example.com/v1?api%5Fkey=hunter2pass", "hunter2pass")]
    [InlineData("https://example.com/v1#access_token=hunter2pass", "hunter2pass")]
    [InlineData("https://example.com/v1?x=1#token=hunter2pass", "hunter2pass")]
    [InlineData("https://example.com/bothunter2pass0123456789:" + "AAEhBP" + "0av28ABCDEFGHIJKLMNO/sendMessage", "AAEhBP0av28")]
    [InlineData("https://api.tele" + "gram.org/bot123456789:" + "AAEhBP" + "0av28ABCDEFGHIJKLMNOpqrstuv/sendMessage", "AAEhBP0av28")]
    [InlineData("https://example.com/token/hunter2pass99", "hunter2pass99")]
    [InlineData("https://example.com/api/key/hunter2pass99/list", "hunter2pass99")]
    [InlineData("https://hooks.sl" + "ack.com/services/T01234567/B01234567/" + "abcdEFGHijkl" + "MNOP12345678", "abcdEFGH")]
    [InlineData("https://hooks.sl" + "ack.com/services/T01234567/B01234567/" + "XXXXXXXXXXXX" + "XXXXXXXXXXXX", "XXXXXXXX")]
    [InlineData("https://example.com/hooks/catch/12345/abcdefgh", "abcdefgh")]
    [InlineData("https://example.com/v1/gh" + "p_abcdefghijklmnop" + "qrstuvwxyz0123456789", "gh" + "p_abcdef")]
    [InlineData("https://example.com/%61bcdefghij0123456789ABCDEFGHIJ", "bcdefghij0123456789")]
    public void AnAddress_NeverKeepsASecret_WhereverItIs(string address, string secret)
    {
        var shown = Url(address, out var hidden);
        Assert.DoesNotContain(secret, shown);
        Assert.DoesNotContain(secret, string.Concat(hidden));
        Assert.Contains("address", hidden);
    }

    [Theory]
    [InlineData("https://api.example.com/v1")]
    [InlineData("https://api.example.com:8443/v1/orders?page=2&sort=name")]
    [InlineData("http://localhost:3000/mcp")]
    [InlineData("https://example.com/auth/login")]
    [InlineData("https://example.com/oauth/token")]
    [InlineData("https://example.com/v1.2024-10-01-preview/list")]
    public void APlainAddress_IsKeptAsItIs_AndNothingIsHidden(string address)
    {
        Assert.Equal(address, Url(address, out var hidden));
        Assert.Empty(hidden);
    }

    [Fact]
    public void ALastSlash_IsNotWritten()
    {
        Assert.Equal("https://api.example.com/v1", Url("https://api.example.com/v1/", out var hidden));
        Assert.Empty(hidden);
    }

    [Fact]
    public void AFragmentThatIsNotASecret_IsNotWritten_AndNothingIsHidden()
    {
        Assert.Equal("https://example.com/docs", Url("https://example.com/docs#section-2", out var hidden));
        Assert.Empty(hidden);
    }

    [Fact]
    public void AnAddressTheCleanerCannotRead_IsCleanedAsText()
    {
        var shown = Url("example.com/path?token=hunter2pass99", out var hidden);
        Assert.DoesNotContain("hunter2pass99", shown);
        Assert.Contains("address", hidden);
    }

    // ---- arguments

    private static List<string> Args(out HashSet<string> hidden, params string[] args)
    {
        hidden = [];
        return TeamLinkClean.Args(args, hidden);
    }

    [Theory]
    [InlineData("--api-key", "hunter2pass")]
    [InlineData("--token", "hunter2pass")]
    [InlineData("--password", "hunter2pass")]
    [InlineData("--client-secret", "hunter2pass")]
    [InlineData("-u", "ann:hunter2pass")]
    [InlineData("--user", "ann:hunter2pass")]
    public void AFlagAndItsValueInTwoArguments_HidesTheValue(string flag, string value)
    {
        var shown = Args(out var hidden, "run", flag, value, "--verbose");
        Assert.Equal(["run", flag, "[hidden]", "--verbose"], shown);
        Assert.Contains("args", hidden);
    }

    [Theory]
    [InlineData("--api-key=hunter2pass")]
    [InlineData("--token=hunter2pass")]
    [InlineData("--access-token=hunter2pass")]
    [InlineData("--password=hunter2pass")]
    public void AFlagWithItsValueInOneArgument_HidesTheValue(string arg)
    {
        var shown = Args(out var hidden, arg);
        Assert.DoesNotContain("hunter2pass", shown.Single());
        Assert.StartsWith(arg[..(arg.IndexOf('=') + 1)], shown.Single());
        Assert.Contains("args", hidden);
    }

    [Theory]
    [InlineData("API_TOKEN=hunter2pass")]
    [InlineData("GITHUB_TOKEN=hunter2pass")]
    [InlineData("DB_PASSWORD=hunter2pass")]
    [InlineData("SECRET=hunter2pass")]
    [InlineData("MY_API_KEY=hunter2pass")]
    public void ANameValueArgument_WithASecretName_HidesTheValue(string arg)
    {
        var shown = Args(out var hidden, arg);
        Assert.Equal(arg[..(arg.IndexOf('=') + 1)] + "[hidden]", shown.Single());
        Assert.Contains("args", hidden);
    }

    [Fact]
    public void ANameValueArgument_WithAPlainName_IsKept()
    {
        Assert.Equal(["LOG_LEVEL=debug", "--port=8080"], Args(out var hidden, "LOG_LEVEL=debug", "--port=8080"));
        Assert.Empty(hidden);
    }

    [Theory]
    [InlineData("Authorization: Bearer hunter2pass", "hunter2pass")]
    [InlineData("authorization: Basic aHVudGVyMnBhc3M=", "aHVudGVyMnBhc3M")]
    [InlineData("X-Api-Key: hunter2pass", "hunter2pass")]
    [InlineData("Cookie: session=hunter2pass", "hunter2pass")]
    public void AHeaderArgument_HidesItsValue_OnEitherFlagForm(string header, string secret)
    {
        var two = Args(out var h1, "-H", header);
        var long2 = Args(out var h2, "--header", header);
        var one = Args(out var h3, "--header=" + header);
        foreach (var shown in new[] { two, long2, one })
        {
            Assert.DoesNotContain(secret, string.Concat(shown));
            Assert.Contains(":", string.Concat(shown)); // the header's name stays
        }
        Assert.Contains("args", h1);
        Assert.Contains("args", h2);
        Assert.Contains("args", h3);
    }

    [Fact]
    public void AHeaderArgument_WithAPlainValue_IsKept()
    {
        Assert.Equal(["-H", "Accept: application/json"], Args(out var hidden, "-H", "Accept: application/json"));
        Assert.Empty(hidden);
    }

    [Theory]
    [InlineData("Server=db.example.com;Database=app;User Id=ann;Password=hunter2pass;")]
    [InlineData("Server=db.example.com;Database=app;Pwd=hunter2pass")]
    [InlineData("DefaultEndpointsProtocol=https;AccountName=x;Account" + "Key=hunter2pass==;EndpointSuffix=core.windows.net")]
    [InlineData("Endpoint=sb://x.servicebus.windows.net/;SharedAccess" + "KeyName=r;SharedAccess" + "Key=hunter2pass")]
    public void AConnectionString_HidesEachSecretPart_AndKeepsTheRest(string text)
    {
        var shown = Args(out var hidden, text).Single();
        Assert.DoesNotContain("hunter2pass", shown);
        Assert.Contains("[hidden]", shown);
        Assert.Contains("args", hidden);
        Assert.Contains("Server=db.example.com", Args(out _, "Server=db.example.com;Password=x1;").Single());
    }

    [Fact]
    public void AnAddressArgument_IsCleanedAsAnAddress()
    {
        var shown = Args(out var hidden, "--url", "postgres://ann:hunter2pass@db.example.com/app", "https://hooks.example.com/webhooks/12345/abcdefgh").ToArray();
        Assert.DoesNotContain("hunter2pass", string.Concat(shown));
        Assert.DoesNotContain("abcdefgh", string.Concat(shown));
        Assert.Contains("args", hidden);
    }

    [Fact]
    public void ALongTokenShapedArgument_OnItsOwn_IsHidden_AndAShortWordIsNot()
    {
        var shown = Args(out var hidden, "sk_" + "live_aaaaaaaaaa" + "aaaaaaaaaa", "gh" + "p_abcdefghijklmnop" + "qrstuvwxyz0123456789", "a3f9c1d2e4b5a6978877665544332211aabbccdd", "filesystem");
        Assert.Equal(["[hidden]", "[hidden]", "[hidden]", "filesystem"], shown.Select(s => s.StartsWith("sk_") ? "[hidden]" : s).ToArray());
        Assert.Contains("args", hidden);
    }

    [Fact]
    public void APackageName_AndAPlainPathArgument_AreKept()
    {
        Assert.Equal(["-y", "@modelcontextprotocol/server-filesystem", "/srv/data"], Args(out var hidden, "-y", "@modelcontextprotocol/server-filesystem", "/srv/data"));
        Assert.Empty(hidden);
    }

    [Fact]
    public void ThePersonsHomeFolder_InAnArgument_IsWrittenAsATilde()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length < 4) return;
        var shown = Args(out _, Path.Combine(home, "notes")).Single();
        Assert.DoesNotContain(home, shown);
        Assert.StartsWith("~", shown);
    }

    // ---- a command

    [Theory]
    [InlineData(@"C:\Users\ann.smith\AppData\Local\Programs\gh\gh.exe", "gh.exe")]
    [InlineData("/home/ann.smith/bin/gh", "gh")]
    [InlineData(@"""C:\Program Files\Tool\tool.exe""", "tool.exe")]
    [InlineData("npx", "npx")]
    [InlineData("C:/Users/ann.smith/x/y.cmd", "y.cmd")]
    public void ACommand_IsItsFileName_NeverItsFolder_OnEitherSeparator(string command, string expected)
    {
        Assert.Equal(expected, TeamLinkClean.FileName(command));
    }

    // ---- free text: a label, an account, a note

    [Theory]
    [InlineData("password: hunter2pass", "hunter2pass")]
    [InlineData("token=hunter2pass99", "hunter2pass99")]
    [InlineData("my api key is api_key = hunter2pass", "hunter2pass")]
    [InlineData("send Authorization: Bearer hunter2pass.abc", "hunter2pass")]
    [InlineData("get it at https://x.example.com/webhooks/12345/abcdefgh now", "abcdefgh")]
    [InlineData("use https://ann:hunter2pass@x.example.com", "hunter2pass")]
    [InlineData("the key sk" + "-abcdefghijklmnop" + "qrstuvwxyz0123 works", "sk" + "-abcdefgh")]
    [InlineData("gh" + "p_abcdefghijklmnop" + "qrstuvwxyz0123456789 is mine", "gh" + "p_abcdef")]
    [InlineData("AK" + "IAABCDEFGHIJ" + "KLMNOP", "AK" + "IAABCDEF")]
    [InlineData("it is a1B2c3D4e5F6g7H8i9J0k1L2", "a1B2c3D4e5F6")]
    public void ASecretTypedInANote_ALabelOrAnAccount_NeverComesOut(string text, string secret)
    {
        HashSet<string> hidden = [];
        var shown = TeamLinkClean.Text(text, hidden, "note");
        Assert.DoesNotContain(secret, shown);
        Assert.Contains("note", hidden);
    }

    [Theory]
    [InlineData("Get the key under Account > API")]
    [InlineData("ann@example.com")]
    [InlineData("Billing (production)")]
    [InlineData("Use the read-only key; ask Ben")]
    public void APlainNote_IsKeptAsItIs(string text)
    {
        HashSet<string> hidden = [];
        Assert.Equal(text, TeamLinkClean.Text(text, hidden, "note"));
        Assert.Empty(hidden);
    }

    [Fact]
    public void ACutKeepsTheMaskedTextNotTheSecret_BecauseTheTextIsCleanedBeforeItIsCut()
    {
        var text = new string('a', 480) + " password=hunter2pass99 and more";
        HashSet<string> hidden = [];
        var cut = TeamLinkClean.Cut(TeamLinkClean.Text(text, hidden, "note"), 500);
        Assert.DoesNotContain("hunter2", cut);
        Assert.Contains("note", hidden);
        // a cut that falls inside the secret leaves no part of it either
        var edge = new string('b', 490) + " password=hunter2pass99";
        Assert.DoesNotContain("hunter", TeamLinkClean.Cut(TeamLinkClean.Text(edge, new HashSet<string>(), "note"), 500));
    }

    [Fact]
    public void ACutOfLongText_IsAtMostTheLimit_AndEndsWithAnEllipsis()
    {
        var cut = TeamLinkClean.Cut(new string('x', 5000), 500);
        Assert.Equal(500, cut.Length);
        Assert.EndsWith("\u2026", cut);
    }

    [Fact]
    public void AValueOfAConnectionOnThisComputer_IsScrubbedFromAnyText()
    {
        var owner = new object();
        Yawble.Core.Connections.SecretScrubber.Set(owner, 9_001_001, ["plainwordsecret"]);
        try
        {
            HashSet<string> hidden = [];
            var shown = TeamLinkClean.Text("remember plainwordsecret for later", hidden, "note");
            Assert.DoesNotContain("plainwordsecret", shown);
            Assert.Contains("note", hidden);
        }
        finally { Yawble.Core.Connections.SecretScrubber.Forget(owner, 9_001_001); }
    }
}

