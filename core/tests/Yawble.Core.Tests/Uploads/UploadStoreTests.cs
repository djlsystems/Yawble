using Yawble.Core.Ipc;
using Yawble.Core.Uploads;
using Xunit;

namespace Yawble.Core.Tests.Uploads;

/// <summary>
/// A file sent in pieces: the store's sizes, order, owners, limits, expiry, and that every way an upload ends removes
/// its file. In a temp folder, with a clock the test moves.
/// </summary>
public sealed class UploadStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-uploads-").FullName;
    private readonly Clock _clock = new();

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now { get; set; }
        public override long GetTimestamp() => Now.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Folder => Path.Combine(_dir, "uploads");

    private UploadStore Store(UploadLimits? limits = null) => new(Folder, _clock, limits);

    private string[] Files() => Directory.GetFiles(Folder);

    private static string B64(params byte[] bytes) => Convert.ToBase64String(bytes);

    private static byte[] Bytes(int n, int seed = 1) => [.. Enumerable.Range(0, n).Select(i => (byte)(i * 31 + seed))];

    private static string Refused(Action act)
    {
        var e = Assert.Throws<RpcException>(act);
        return e.Code;
    }

    [Fact]
    public void PiecesInOrder_ComeBackAsTheWholeFile_AndTheFileIsGone()
    {
        var store = Store();
        var content = Bytes(2500);
        var id = store.Begin("a", content.Length);
        Assert.Equal(1000, store.Chunk("a", id, 0, B64(content[..1000])));
        Assert.Equal(2000, store.Chunk("a", id, 1, B64(content[1000..2000])));
        Assert.Equal(2500, store.Chunk("a", id, 2, B64(content[2000..])));
        Assert.Single(Files());

        Assert.Equal(content, store.Take("a", id));
        Assert.Empty(Files());
        Assert.Equal(0, store.Open);
        // An upload is used once.
        Assert.Equal("bad_params", Refused(() => store.Take("a", id)));
    }

    [Fact]
    public void TheIdIsRandomHex_AndTheFilesNameIsOnlyTheId()
    {
        var store = Store();
        var a = store.Begin("a", 1);
        var b = store.Begin("a", 1);
        Assert.NotEqual(a, b);
        Assert.Matches("^[0-9a-f]{32}$", a);
        Assert.Equal(new[] { a + ".part", b + ".part" }.Order(StringComparer.Ordinal), Files().Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("../../escape")]
    [InlineData("..\\..\\escape")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("")]
    public void AnIdThatIsAPath_IsNoUpload_AndTouchesNoFile(string id)
    {
        var store = Store();
        var real = store.Begin("a", 3);
        File.WriteAllText(Path.Combine(_dir, "escape.part"), "keep");
        Assert.Equal("bad_params", Refused(() => store.Chunk("a", id, 0, B64(1, 2, 3))));
        Assert.Equal("bad_params", Refused(() => store.Take("a", id)));
        Assert.False(store.Cancel("a", id));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(_dir, "escape.part")));
        Assert.Equal([real + ".part"], Files().Select(Path.GetFileName));
    }

    [Fact]
    public void ASizeOverTheLimit_OrBelowZero_IsRefusedBeforeAnythingIsMade()
    {
        var store = Store(new UploadLimits { MaxBytes = 100 });
        Assert.Equal("too_large", Refused(() => store.Begin("a", 101)));
        Assert.Equal("bad_params", Refused(() => store.Begin("a", -1)));
        Assert.Empty(Files());
        store.Begin("a", 100);
    }

    [Fact]
    public void TheDefaultLimit_IsTheLargestDocument()
    {
        Assert.Equal(Yawble.Core.Teams.TeamDocuments.MaxUploadBytes, new UploadLimits().MaxBytes);
        Assert.Equal("too_large", Refused(() => Store().Begin("a", Yawble.Core.Teams.TeamDocuments.MaxUploadBytes + 1)));
    }

    [Theory]
    [InlineData(1)]  // skipped ahead
    [InlineData(-1)]
    public void APieceOutOfOrder_EndsTheUpload(int index)
    {
        var store = Store();
        var id = store.Begin("a", 6);
        Assert.Equal("bad_params", Refused(() => store.Chunk("a", id, index, B64(1, 2, 3))));
        Assert.Empty(Files());
        Assert.Equal("bad_params", Refused(() => store.Chunk("a", id, 0, B64(1, 2, 3))));
    }

    [Fact]
    public void APieceSentTwice_EndsTheUpload()
    {
        var store = Store();
        var id = store.Begin("a", 6);
        store.Chunk("a", id, 0, B64(1, 2, 3));
        Assert.Equal("bad_params", Refused(() => store.Chunk("a", id, 0, B64(1, 2, 3))));
        Assert.Empty(Files());
        Assert.Equal(0, store.Open);
    }

    [Fact]
    public void PiecesPastTheSizeTheUploadBeganWith_EndIt_AndNothingMoreIsWritten()
    {
        var store = Store();
        var id = store.Begin("a", 4);
        store.Chunk("a", id, 0, B64(1, 2, 3));
        Assert.Equal("bad_params", Refused(() => store.Chunk("a", id, 1, B64(4, 5))));
        Assert.Empty(Files());
    }

    [Fact]
    public void APieceLargerThanTheLimit_IsRefusedByItsLength_AndEndsTheUpload()
    {
        var store = Store(new UploadLimits { MaxChunkBytes = 30 });
        var id = store.Begin("a", 1000);
        store.Chunk("a", id, 0, B64(Bytes(30)));
        Assert.Equal("bad_params", Refused(() => store.Chunk("a", id, 1, B64(Bytes(31)))));
        Assert.Empty(Files());
    }

    [Theory]
    [InlineData("")]
    [InlineData("AAA")]       // cut short
    [InlineData("!!!!")]      // not base64
    [InlineData("AA=A")]
    public void APieceThatIsNotWholeBase64_EndsTheUpload(string base64)
    {
        var store = Store();
        var id = store.Begin("a", 100);
        Assert.Equal("bad_params", Refused(() => store.Chunk("a", id, 0, base64)));
        Assert.Empty(Files());
        Assert.Equal(0, store.Open);
    }

    [Fact]
    public void AnUploadThatIsNotWhole_CannotBeTaken_AndIsGone()
    {
        var store = Store();
        var id = store.Begin("a", 6);
        store.Chunk("a", id, 0, B64(1, 2, 3));
        Assert.Equal("bad_params", Refused(() => store.Take("a", id)));
        Assert.Empty(Files());
        Assert.Equal(0, store.Open);
    }

    [Fact]
    public void AnEmptyFile_IsAnUploadWithNoPieces()
    {
        var store = Store();
        Assert.Empty(store.Take("a", store.Begin("a", 0)));
        Assert.Empty(Files());
    }

    [Fact]
    public void AnotherCaller_CannotAddToTakeOrCancelAnUpload_AndIsToldWhatAMissingOneIsTold()
    {
        var store = Store();
        var id = store.Begin("a", 3);
        var missing = Assert.Throws<RpcException>(() => store.Chunk("b", "00000000000000000000000000000000", 0, B64(1, 2, 3)));
        var others = Assert.Throws<RpcException>(() => store.Chunk("b", id, 0, B64(1, 2, 3)));
        Assert.Equal((missing.Code, missing.Message), (others.Code, others.Message));
        Assert.Equal(missing.Message, Assert.Throws<RpcException>(() => store.Take("b", id)).Message);
        Assert.False(store.Cancel("b", id));

        // The owner's upload is untouched by the other caller's tries.
        store.Chunk("a", id, 0, B64(1, 2, 3));
        Assert.Equal([1, 2, 3], store.Take("a", id));
    }

    [Fact]
    public void Cancel_RemovesTheFile()
    {
        var store = Store();
        var id = store.Begin("a", 3);
        store.Chunk("a", id, 0, B64(1, 2));
        Assert.True(store.Cancel("a", id));
        Assert.Empty(Files());
        Assert.False(store.Cancel("a", id));
    }

    [Fact]
    public void OneCallerHasAtMostSoManyOpen_AndEveryoneTogetherToo()
    {
        var store = Store(new UploadLimits { MaxOpenPerOwner = 2, MaxOpen = 3 });
        var first = store.Begin("a", 1);
        store.Begin("a", 1);
        Assert.Equal("busy", Refused(() => store.Begin("a", 1)));
        store.Begin("b", 1);
        Assert.Equal("busy", Refused(() => store.Begin("c", 1)));
        Assert.Equal(3, Files().Length);

        // A place comes back when an upload ends.
        store.Cancel("a", first);
        store.Begin("c", 1);
    }

    [Fact]
    public void AnUploadNobodyAddsTo_IsRemoved_AndOneStillArrivingIsKept()
    {
        var store = Store(new UploadLimits { IdleFor = TimeSpan.FromMinutes(10) });
        var left = store.Begin("a", 6);
        var arriving = store.Begin("a", 6);
        _clock.Now += TimeSpan.FromMinutes(6);
        store.Chunk("a", arriving, 0, B64(1, 2, 3));
        _clock.Now += TimeSpan.FromMinutes(6);

        Assert.Equal(1, store.Sweep());
        Assert.Equal([arriving + ".part"], Files().Select(Path.GetFileName));
        Assert.Equal("bad_params", Refused(() => store.Chunk("a", left, 0, B64(1, 2, 3))));
        store.Chunk("a", arriving, 1, B64(4, 5, 6));
        Assert.Equal([1, 2, 3, 4, 5, 6], store.Take("a", arriving));
    }

    [Fact]
    public void BeginningAnUpload_SweepsTheOnesLeftBehind_SoTheirPlacesComeBack()
    {
        var store = Store(new UploadLimits { MaxOpenPerOwner = 1 });
        store.Begin("a", 1);
        Assert.Equal("busy", Refused(() => store.Begin("a", 1)));
        _clock.Now += TimeSpan.FromMinutes(11);
        store.Begin("a", 1);
        Assert.Single(Files());
    }

    [Fact]
    public void AStoreThatStarts_RemovesWhatAnEarlierOneLeft()
    {
        var earlier = Store();
        earlier.Begin("a", 3);
        Assert.Single(Files());
        var store = Store();
        Assert.Empty(Files());
        Assert.Equal(0, store.Open);
    }
}
