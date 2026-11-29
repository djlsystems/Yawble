using Xunit;
using Yawble.Core.Storage;

namespace Yawble.Core.Tests.Storage;

/// <summary>
/// The data folder's unused folder: moved once, whole, into the backups folder under a dated name, never deleted.
/// Temporary folders only.
/// </summary>
public sealed class LeftoverDataFolderTests : IDisposable
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), "yawble-leftover-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset At = new(2026, 3, 9, 14, 5, 7, TimeSpan.Zero);
    private readonly List<string> _log = [];

    public LeftoverDataFolderTests() => Directory.CreateDirectory(_data);

    public void Dispose()
    {
        try { Directory.Delete(_data, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Folder => Path.Combine(_data, LeftoverDataFolder.Name);

    private string? Move(DateTimeOffset? at = null) => LeftoverDataFolder.MoveAside(_data, () => at ?? At, _log.Add);

    [Fact]
    public void TheFolder_IsMovedWholeIntoBackups_UnderADatedName_AndOnlyOnce()
    {
        Directory.CreateDirectory(Path.Combine(Folder, "7", "runs"));
        File.WriteAllText(Path.Combine(Folder, "7", "definition.json"), "{\"steps\":[]}");
        File.WriteAllText(Path.Combine(Folder, "7", "runs", "1.log"), "started\n");

        var moved = Move();

        Assert.Equal(Path.Combine(_data, "backups", $"unused-{LeftoverDataFolder.Name}-20260309-140507"), moved);
        Assert.False(Directory.Exists(Folder));
        Assert.Equal("{\"steps\":[]}", File.ReadAllText(Path.Combine(moved!, "7", "definition.json")));
        Assert.Equal("started\n", File.ReadAllText(Path.Combine(moved!, "7", "runs", "1.log")));
        Assert.Contains(moved!, Assert.Single(_log));

        // The next start finds nothing to move and leaves the moved folder alone.
        Assert.Null(Move(At.AddDays(1)));
        Assert.Equal([moved], Directory.GetDirectories(Path.Combine(_data, "backups")));
        Assert.Single(_log);
    }

    [Fact]
    public void NoSuchFolder_NothingHappens_AndNoBackupsFolderIsMade()
    {
        File.WriteAllText(Path.Combine(_data, "yawble.db"), "");
        Assert.Null(Move());
        Assert.False(Directory.Exists(Path.Combine(_data, "backups")));
        Assert.Empty(_log);
    }

    [Fact]
    public void AnEmptyFolder_IsMovedToo_AndTheBackupsAlreadyThereStay()
    {
        Directory.CreateDirectory(Folder);
        Directory.CreateDirectory(Path.Combine(_data, "backups"));
        File.WriteAllText(Path.Combine(_data, "backups", "yawble-20260301-000000-daily.db"), "db");

        var moved = Move();

        Assert.True(Directory.Exists(moved));
        Assert.Empty(Directory.GetFileSystemEntries(moved!));
        Assert.Equal("db", File.ReadAllText(Path.Combine(_data, "backups", "yawble-20260301-000000-daily.db")));
    }

    [Fact]
    public void ANameAlreadyTaken_IsNotWrittenOver_TheFolderGetsTheNextName()
    {
        var taken = Path.Combine(_data, "backups", $"unused-{LeftoverDataFolder.Name}-20260309-140507");
        Directory.CreateDirectory(taken);
        File.WriteAllText(Path.Combine(taken, "earlier.txt"), "earlier");
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "later.txt"), "later");

        var moved = Move();

        Assert.Equal(taken + "-2", moved);
        Assert.Equal("earlier", File.ReadAllText(Path.Combine(taken, "earlier.txt")));
        Assert.Equal("later", File.ReadAllText(Path.Combine(moved!, "later.txt")));
    }

    [Fact]
    public void AFolderThatCannotBeMoved_StaysWhereItIs_WithEverythingInIt_AndTheLogSaysWhy()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "kept.txt"), "kept");
        // A file where the backups folder would be: the folder cannot be made, so nothing can move.
        File.WriteAllText(Path.Combine(_data, "backups"), "not a folder");

        Assert.Null(Move());

        Assert.Equal("kept", File.ReadAllText(Path.Combine(Folder, "kept.txt")));
        Assert.Contains("could not be moved", Assert.Single(_log));
    }
}
