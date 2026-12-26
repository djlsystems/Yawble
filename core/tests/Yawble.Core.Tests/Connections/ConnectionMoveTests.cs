using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Connections;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Connections;

/// <summary>The two methods a team move uses on a Connection: <c>CreateForMove</c> in the caller's transaction and <c>RemoveIf</c> with its guard.</summary>
public class ConnectionMoveTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDb _db = new();
    private readonly MemoryCredentialStore _store = new();
    private readonly ConnectionService _svc;

    public ConnectionMoveTests() => _svc = new ConnectionService(_store, _db.ConnectionString);

    public void Dispose() => _db.Dispose();

    private static IReadOnlyList<ConnectionField> Twilio => [new("sid", "Account SID", false, "ACvalue"), new("token", "Auth token", true, null)];

    private (long Id, byte[] Uid) Create(string name, string kind = "secret", IReadOnlyList<ConnectionField>? fields = null)
    {
        using var c = Db.Open(_db.ConnectionString);
        using var tx = c.BeginTransaction();
        var made = _svc.CreateForMove(tx, "move1",name, kind, fields ?? Twilio) ?? throw new InvalidOperationException("name taken");
        tx.Commit();
        return made;
    }

    private long Count(string sql)
    {
        using var c = Db.Open(_db.ConnectionString);
        return c.ScalarLong(sql);
    }

    [Fact]
    public void CreateForMove_MakesTheRowWithItsSecretFieldListed_AndNoStoredValue()
    {
        var (id, uid) = Create("Twilio");
        Assert.Equal(16, uid.Length);
        var view = _svc.Get(id)!;
        Assert.Equal("untested", view.Status);
        Assert.Equal("secret", view.Kind);
        Assert.Equal(["sid", "token"], view.Fields.Select(f => f.Key));
        Assert.Equal("ACvalue", view.Fields[0].Shown);
        Assert.False(view.Fields[1].Set);
        Assert.Empty(_store.Keys);
        Assert.Empty(_svc.Secrets(id));
    }

    [Fact]
    public void AnOAuthConnection_ArrivesAsNeedsReconnect()
    {
        var (id, _) = Create("Gmail", "oauth", []);
        var view = _svc.Get(id)!;
        Assert.Equal("oauth", view.Kind);
        Assert.Equal("needs_reconnect", view.Status);
        Assert.Contains(id, _svc.NeedingReconnect().Select(b => b.Id));
    }

    [Fact]
    public void ATakenName_IsReportedAsNull_AndTheTransactionStaysUsable()
    {
        Create("Twilio");
        using var c = Db.Open(_db.ConnectionString);
        using var tx = c.BeginTransaction();
        var first = _svc.CreateForMove(tx, "move1","Other", "secret", Twilio);
        Assert.NotNull(first);
        Assert.Null(_svc.CreateForMove(tx, "move1","TWILIO", "secret", Twilio));   // names are compared without case
        Assert.NotNull(_svc.CreateForMove(tx, "move1","Twilio (2)", "secret", Twilio));
        tx.Commit();
        Assert.Equal(3, Count("SELECT count(*) FROM connections;"));
    }

    [Fact]
    public void ARolledBackTransaction_LeavesNoRow()
    {
        using (var c = Db.Open(_db.ConnectionString))
        using (var tx = c.BeginTransaction())
        {
            Assert.NotNull(_svc.CreateForMove(tx, "move1","Twilio", "secret", Twilio));
            tx.Rollback();
        }
        Assert.Equal(0, Count("SELECT count(*) FROM connections;"));
    }

    [Fact]
    public void BadInput_IsRefused()
    {
        using var c = Db.Open(_db.ConnectionString);
        using var tx = c.BeginTransaction();
        Assert.Throws<ArgumentException>(() => _svc.CreateForMove(tx, "move1","x", "nope", Twilio));
        Assert.Throws<ArgumentException>(() => _svc.CreateForMove(tx, "move1","  ", "secret", Twilio));
        Assert.Throws<ArgumentException>(() => _svc.CreateForMove(tx, "move1","x", "secret", [new("a", "A", false, "1"), new("a", "A", false, "2")]));
    }

    [Fact]
    public void TheSecret_IsWrittenAfterwardsBySaveOnTheRowsId_AndAValueTheCleaningDroppedWithIt()
    {
        var (id, _) = Create("Twilio", fields: [new("sid", "Account SID", false, ""), new("token", "Auth token", true, null)]);
        var saved = _svc.Save(id, "Twilio", [new("sid", "Account SID", false, "ACdropped"), new("token", "Auth token", true, null)],
            new Dictionary<string, string> { ["token"] = "secret-value-1234" });
        Assert.Equal(id, saved.Id);
        Assert.Equal("secret-value-1234", _svc.Secrets(id)["token"]);
        Assert.Equal("ACdropped", _svc.Get(id)!.Fields[0].Shown);
    }

    [Fact]
    public async Task CreateForMove_BesideARunningSave_DoesNotBlockOnTheServicesLock()
    {
        // The caller's transaction holds the database's write lock; a Save that took the service's lock first waits for it.
        // CreateForMove must not ask for that lock, or the two would wait for each other.
        using var c = Db.Open(_db.ConnectionString);
        using var tx = c.BeginTransaction();
        Assert.NotNull(_svc.CreateForMove(tx, "move1","First", "secret", Twilio));
        var save = Task.Run(() => _svc.Save(null, "Typed", Twilio, new Dictionary<string, string> { ["token"] = "typed-value-1234" }), Ct);
        await Task.Delay(400, Ct);
        Assert.False(save.IsCompleted);
        var second = Task.Run(() => _svc.CreateForMove(tx, "move1","Second", "secret", Twilio), Ct);
        Assert.NotNull(await second.WaitAsync(TimeSpan.FromSeconds(3), Ct));
        tx.Commit();
        Assert.Equal("Typed", (await save.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Name);
        Assert.Equal(3, Count("SELECT count(*) FROM connections;"));
    }

    // ---- RemoveIf

    [Fact]
    public void RemoveIf_WhenTheCheckSaysNo_ChangesNothing_SecretIncluded()
    {
        var (id, _) = Create("Twilio");
        _svc.Save(id, "Twilio", Twilio, new Dictionary<string, string> { ["token"] = "secret-value-1234" });
        Assert.False(_svc.RemoveIf(id, _ => false));
        Assert.NotNull(_svc.Get(id));
        Assert.Equal("secret-value-1234", _svc.Secrets(id)["token"]);
    }

    [Fact]
    public void RemoveIf_WhenTheCheckSaysYes_DeletesTheRow_AndTheStoredSecretOnlyAfterTheCommit()
    {
        var (id, _) = Create("Twilio");
        _svc.Save(id, "Twilio", Twilio, new Dictionary<string, string> { ["token"] = "secret-value-1234" });
        var keys = _store.Keys.ToList();
        Assert.Single(keys);
        bool? stillStored = null;
        var changed = 0;
        _svc.Changed = () => changed++;
        Assert.True(_svc.RemoveIf(id, _ => { stillStored = _store.Keys.Count == 1; return true; }));
        Assert.True(stillStored);          // inside the check the secret is still there
        Assert.Null(_svc.Get(id));
        Assert.Empty(_store.Keys);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void RemoveIf_ARowThatIsNotHere_IsFalse_AndTheCheckDoesNotRun()
    {
        var ran = false;
        Assert.False(_svc.RemoveIf(404, _ => { ran = true; return true; }));
        Assert.False(ran);
    }

    [Fact]
    public void RemoveIf_ACheckThatThrows_LeavesTheRowAndWhatTheCheckWrote()
    {
        var (id, _) = Create("Twilio");
        Run("CREATE TABLE IF NOT EXISTS probe (x INTEGER);");
        Assert.Throws<InvalidOperationException>(() => _svc.RemoveIf(id, tx =>
        {
            tx.Connection!.Exec(tx, "INSERT INTO probe (x) VALUES (1);");
            throw new InvalidOperationException("stop");
        }));
        Assert.NotNull(_svc.Get(id));
        Assert.Equal(0, Count("SELECT count(*) FROM probe;"));
    }

    [Fact]
    public void RemoveIf_HoldsTheWriteLockWhileTheCheckRuns_SoNobodyCanStartUsingTheRowBetweenTheCheckAndTheDelete()
    {
        var (id, _) = Create("Twilio");
        string? other = null;
        Assert.True(_svc.RemoveIf(id, _ =>
        {
            // Another connection that does not wait: its write is refused while the check runs.
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder(_db.ConnectionString) { DefaultTimeout = 1 }.ToString());
            c.Open();
            try { c.Exec("UPDATE connections SET name = name WHERE id = " + id + ";"); other = "wrote"; }
            catch (SqliteException e) { other = "refused " + e.SqliteErrorCode; }
            return true;
        }));
        Assert.StartsWith("refused", other);
        Assert.Null(_svc.Get(id));
    }

    [Fact]
    public async Task RemoveIf_AWriterThatWaitsForTheLock_IsDoneAfterTheDelete_NotBetween()
    {
        var (id, _) = Create("Twilio");
        var inCheck = new ManualResetEventSlim();
        var go = new ManualResetEventSlim();
        var remove = Task.Run(() => _svc.RemoveIf(id, _ => { inCheck.Set(); go.Wait(Ct); return true; }), Ct);
        Assert.True(inCheck.Wait(TimeSpan.FromSeconds(5), Ct));
        var start = Task.Run(() =>
        {
            using var c = Db.Open(_db.ConnectionString);
            return c.Exec("INSERT INTO move_created (move_id, type, row_id, name, made_at, fingerprint) SELECT 'm', 'api', 1, 'x', 'now', 'f' WHERE EXISTS (SELECT 1 FROM connections WHERE id = " + id + ");");
        }, Ct);
        await Task.Delay(300, Ct);
        Assert.False(start.IsCompleted);   // waits for the lock
        go.Set();
        Assert.True(await remove.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(0, await start.WaitAsync(TimeSpan.FromSeconds(10), Ct));   // it saw the row already gone
    }

    private void Run(string sql)
    {
        using var c = Db.Open(_db.ConnectionString);
        c.Exec(sql);
    }
}
