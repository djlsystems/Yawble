using Yawble.Core.Concierge;
using Xunit;

namespace Yawble.Core.Tests.Concierge;

/// <summary>Every deleted desktop chat is recorded: to the cloud when attached (kept across an offline spell and a restart), else one local line.</summary>
public class ChatDeletionRecorderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "chatdel-" + Guid.NewGuid().ToString("N"));
    private string Queue => Path.Combine(_dir, "queue.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class Cloud
    {
        public int Status = 200;
        public bool Reachable = true;
        public readonly List<ChatDeletion> Got = [];
        public Task<int> Post(ChatDeletion d, CancellationToken ct)
        {
            if (!Reachable) throw new HttpRequestException("offline");
            Got.Add(d);
            return Task.FromResult(Status);
        }
    }

    private ChatDeletionRecorder Make(Cloud cloud, bool attached, List<ChatDeletion>? audit = null) =>
        new(Queue, () => attached, cloud.Post, d => audit?.Add(d), computer: "PC-1");

    [Fact]
    public async Task Attached_SendsTheFourFields_AndKeepsNothing()
    {
        var cloud = new Cloud();
        await Make(cloud, true).RecordAsync("c-1", "Tidy", "Jane", "app", TestContext.Current.CancellationToken);
        var d = Assert.Single(cloud.Got);
        var body = ChatDeletionRecorder.Body(d);
        Assert.Equal(["chatId", "title", "deletedBy", "deletedAt"], body.Select(p => p.Key).ToArray());
        Assert.Equal("Jane", (string?)body["deletedBy"]);
        Assert.Equal("PC-1", d.Computer);
        Assert.Empty(Make(cloud, true).Pending());
    }

    [Fact]
    public async Task Unattached_WritesOneAuditLine_AndSendsNothing()
    {
        var cloud = new Cloud();
        var audit = new List<ChatDeletion>();
        await Make(cloud, false, audit).RecordAsync("c-1", "Tidy", "Jane", "app", TestContext.Current.CancellationToken);
        Assert.Single(audit);
        Assert.Empty(cloud.Got);
        Assert.False(File.Exists(Queue));
    }

    [Fact]
    public async Task NoTitle_IsSentEmpty_AndShownUntitled()
    {
        var cloud = new Cloud();
        await Make(cloud, true).RecordAsync("c-1", null, "Jane", "app", TestContext.Current.CancellationToken);
        Assert.Equal("", cloud.Got[0].Title);
        Assert.Equal("(untitled)", cloud.Got[0].TitleShown);
        var audit = new List<ChatDeletion>();
        await Make(cloud, false, audit).RecordAsync("c-2", "  ", "Jane", "app", TestContext.Current.CancellationToken);
        Assert.Equal("(untitled)", audit[0].TitleShown);
    }

    [Fact]
    public async Task Offline_QueuesThenSendsOnReconnect_OnceEach_InOrder()
    {
        var cloud = new Cloud { Reachable = false };
        var rec = Make(cloud, true);
        await rec.RecordAsync("c-1", "One", "Jane", "app", TestContext.Current.CancellationToken);
        await rec.RecordAsync("c-2", "Two", "Jane", "app", TestContext.Current.CancellationToken);
        Assert.Equal(2, rec.Pending().Count);
        cloud.Reachable = true;
        await rec.FlushAsync(TestContext.Current.CancellationToken);
        await rec.FlushAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["c-1", "c-2"], cloud.Got.Select(g => g.ChatId).ToArray());
        Assert.Empty(rec.Pending());
    }

    [Fact]
    public async Task RestartWithAQueue_SendsWhatWasKept()
    {
        var cloud = new Cloud { Reachable = false };
        await Make(cloud, true).RecordAsync("c-1", "One", "Jane", "app", TestContext.Current.CancellationToken);
        var after = new Cloud();
        await Make(after, true).FlushAsync(TestContext.Current.CancellationToken); // a new process reads the same file
        Assert.Equal("c-1", Assert.Single(after.Got).ChatId);
        Assert.Empty(Make(after, true).Pending());
    }

    [Fact]
    public async Task ServerErrorAndUnauthorized_KeepTheRecord_ButBadRequestDropsIt()
    {
        var cloud = new Cloud { Status = 401 };
        var rec = Make(cloud, true);
        await rec.RecordAsync("c-1", "One", "Jane", "app", TestContext.Current.CancellationToken);
        Assert.Single(rec.Pending());
        cloud.Status = 500;
        await rec.FlushAsync(TestContext.Current.CancellationToken);
        Assert.Single(rec.Pending());
        cloud.Status = 400;
        await rec.FlushAsync(TestContext.Current.CancellationToken);
        Assert.Empty(rec.Pending());
    }

    [Fact]
    public async Task ConcurrentFlushes_SendEachRecordOnce()
    {
        var cloud = new Cloud { Reachable = false };
        var rec = Make(cloud, true);
        await rec.RecordAsync("c-1", "One", "Jane", "app", TestContext.Current.CancellationToken);
        cloud.Reachable = true;
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => rec.FlushAsync(TestContext.Current.CancellationToken)));
        Assert.Single(cloud.Got);
    }
}
