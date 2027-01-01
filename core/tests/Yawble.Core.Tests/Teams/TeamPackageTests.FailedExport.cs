using Xunit;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>An export that fails leaves nothing behind on the database connection it read with.</summary>
public partial class TeamPackageTests
{
    [Fact]
    public async Task Export_ThatFailsWhileTheMessagesAreWritten_LeavesNoTransactionOpen()
    {
        var (source, id) = await SourceWithAlpha(pooled: true);
        await source.Engine.PauseTeamAsync("Alpha", Ct);
        // Only a message's row is this large, so the failure comes while the messages are written.
        source.Exec("UPDATE messages SET payload = json_set(payload, '$.pad', hex(zeroblob(60000)));");
        var full = new IOException("There is not enough space on the disk.");
        var hooks = new PackageHooks { Bytes = n => { if (n > 100_000) throw full; } };

        var thrown = Assert.Throws<IOException>(() => TeamPackage.Export(source.Db.ConnectionString, id, Path.Combine(_dir, "failed.yawble-team"),
            new ExportSource(source.Root, null, []), source.Git, ct: Ct, hooks: hooks));

        Assert.Same(full, thrown);
        source.Exec("UPDATE teams SET env = '{\"AFTER\":\"1\"}' WHERE id = $id;", ("$id", id));
        using (var next = Yawble.Core.Storage.Db.OpenReadOnly(source.Db.ConnectionString))
        {
            Assert.NotEqual(0, SQLitePCL.raw.sqlite3_get_autocommit(next.Handle));
            Assert.Equal("{\"AFTER\":\"1\"}", next.ScalarString("SELECT env FROM teams WHERE id = $id;", ("$id", id)));
        }
        Assert.True(File.Exists(Export(source, id)));
    }
}
