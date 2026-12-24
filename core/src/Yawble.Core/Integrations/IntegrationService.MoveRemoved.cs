using System.Text.Json;
using Microsoft.Data.Sqlite;
using Yawble.Core.Connections;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Integrations;

/// <summary>What a team move's guarded Remove has to do besides the delete, as a person's own removal does it (see <see cref="IMoveRemovalCleanup"/>).</summary>
public sealed partial class IntegrationService : IMoveRemovalCleanup
{
    private sealed record MoveRemovedState(string Type, long Id, string Name, IReadOnlyList<long> AskIds, string? Partition, string? PagesOf);

    /// <summary>
    /// Inside the transaction that deletes the entry: every ask of it still waiting is recorded as cancelled in the call history and deleted
    /// (with its joins), so an old ask can never run against a later entry of the same name. Reads what the later steps need while the row is there.
    /// </summary>
    object? IMoveRemovalCleanup.Deleting(SqliteConnection c, SqliteTransaction tx, string type, long id)
    {
        if (type == TeamLinks.Connection)
        {
            var login = c.Query(tx, "SELECT kind, store_key FROM connections WHERE id = $i;", r => (Kind: r.GetString(0), Key: r.GetString(1)), ("$i", id));
            return login.Count > 0 && login[0].Kind == "website" ? new MoveRemovedState(type, id, "", [], WebsitePartitionPrefix + login[0].Key, null) : null;
        }
        var table = TeamMoveCreated.TableOf(type);
        var row = c.Query(tx, $"SELECT name{(type is TeamLinks.Api or TeamLinks.Website ? ", kind" : ", ''")} FROM {table} WHERE id = $i;", r => (Name: r.GetString(0), Kind: r.GetString(1)), ("$i", id));
        if (row.Count == 0) return null;
        var name = row[0].Name;
        var integration = type switch
        {
            TeamLinks.Api or TeamLinks.Website => "api:" + name,
            TeamLinks.Mcp => "mcp:" + name,
            TeamLinks.Email => EmailIntegrationPrefix + name,
            _ => name,
        };
        var pending = c.Query(tx, "SELECT id, member, deliverable, args FROM integration_asks WHERE state = 'pending' AND integration = $n COLLATE NOCASE ORDER BY id;",
            r => (Id: r.GetInt64(0), Member: r.GetString(1), Deliverable: r.GetInt64(2), Args: JsonSerializer.Deserialize<List<string>>(r.GetString(3)) ?? []), ("$n", integration));
        foreach (var a in pending)
        {
            var askers = c.Query(tx, "SELECT member, deliverable FROM integration_ask_joins WHERE ask_id = $i ORDER BY id;", r => (Member: r.GetString(0), Deliverable: r.GetInt64(1)), ("$i", a.Id))
                .Prepend((a.Member, a.Deliverable));
            foreach (var asker in askers)
            {
                var slash = asker.Member.IndexOf('/');
                Insert(integration, slash > 0 ? asker.Member[..slash] : null, asker.Member, asker.Deliverable, a.Args, "cancelled", WhyRemoved(type), null, null, c, tx);
            }
            Exec(c, tx, "DELETE FROM integration_ask_joins WHERE ask_id = $id;", ("$id", a.Id));
            Exec(c, tx, "DELETE FROM integration_asks WHERE id = $id AND state = 'pending';", ("$id", a.Id));
        }
        var website = type is TeamLinks.Api or TeamLinks.Website && row[0].Kind == "website";
        return new MoveRemovedState(type, id, name, pending.Select(a => a.Id).ToList(), website ? PublicWebsitePartition(id) : null, website ? id + ":" : null);
    }

    /// <summary>
    /// After the delete is committed: the script calls that waited are answered, the count of asks is told, a running MCP client is stopped and its
    /// scrubber entry forgotten, and a website's session and open pages are asked to go. Nothing here starts anything.
    /// </summary>
    void IMoveRemovalCleanup.Deleted(object? state)
    {
        if (state is not MoveRemovedState s) return;
        foreach (var id in s.AskIds)
            ScriptWaiter(id)?.TrySetResult(new ScriptAskAnswer(false, WhyRemoved(s.Type), new Provenance.Actor(ScriptVia, null)));
        if (s.AskIds.Count > 0) AsksChanged?.Invoke();
        if (s.Type == TeamLinks.Mcp)
        {
            SecretScrubber.Forget(_mcpScrubOwner, s.Id);
            if (_clients.TryRemove(s.Name, out var client)) client.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        if (s.Partition is not null) ForgetWebsiteAsync(s.Partition, s.PagesOf).GetAwaiter().GetResult();
    }

    /// <summary>For tests: puts a client in the table as a running MCP server's, and whether one is there.</summary>
    internal void AdoptMcpClient(string name, IMcpClient client) => _clients[name] = client;

    internal bool HasMcpClient(string name) => _clients.ContainsKey(name);

    /// <summary>For tests: a script call that waits for the ask; completes with whether it was approved, and the note.</summary>
    internal Task<(bool Approved, string? Note)> WaitScriptAsk(long askId)
    {
        var waiter = new TaskCompletionSource<ScriptAskAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_scriptAskGate) _scriptAsks[askId] = waiter;
        return waiter.Task.ContinueWith(t => (t.Result.Approved, t.Result.Note), TaskScheduler.Default);
    }

    private static string WhyRemoved(string type) => type switch
    {
        TeamLinks.Api => "API removed",
        TeamLinks.Website => "Website removed",
        TeamLinks.Mcp => "MCP server removed",
        TeamLinks.Email => "the mailbox was removed",
        _ => "CLI removed",
    };
}
