using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Tests.Ui;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Integrations;

/// <summary>Migration 0041 on a database with asks in it (the table has its columns of that time).</summary>
public sealed partial class TeamNetworkAllowTests
{
    [Fact]
    public void Migration0041_KeepsEveryAsk_AndFillsMemberIdFromTheMembersStillThere()
    {
        using var db = new TempDb();
        // Back to the 0040 shape: no team list, network_asks without member_id or the closed state.
        Exec(db, """
            DROP TABLE team_network_allows;
            DROP TABLE network_asks;
            CREATE TABLE network_asks (
                id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL, team_id INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
                member TEXT NOT NULL, host TEXT NOT NULL, reason TEXT NULL, method TEXT NULL, path_sample TEXT NULL,
                count INTEGER NOT NULL DEFAULT 1, last_seen TEXT NOT NULL, workflow INTEGER NULL, causation_seq INTEGER NULL,
                state TEXT NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'allowed', 'denied')),
                scope TEXT NULL CHECK (scope IS NULL OR scope IN ('agent', 'team', 'everywhere')),
                decided_by TEXT NULL, decided_via TEXT NULL, decided_at TEXT NULL, note TEXT NULL) STRICT;
            DELETE FROM schema_migrations WHERE name LIKE '0041%';
            INSERT INTO teams (id, name, created_at) VALUES (7, 'Alpha', 't');
            INSERT INTO members (id, team_id, name, role, created_at) VALUES (70, 7, 'Priya', 'member', 't');
            INSERT INTO network_asks (at, team_id, member, host, count, last_seen, state, decided_at) VALUES
                ('t', 7, 'Alpha/Priya', 'pypi.org', 1, 't', 'denied', 't'),
                ('t', 7, 'Alpha/Gone', 'pypi.org', 2, 't', 'pending', NULL);
            """);

        Yawble.Core.Storage.SchemaMigrator.Migrate(db.ConnectionString);
        // 0041 rebuilt the table with its column of that time; 0060 (already applied here) names it deliverable.
        Exec(db, "ALTER TABLE network_asks RENAME COLUMN workflow TO deliverable;");
        // and 0080 (already applied here) adds ask_group.
        Exec(db, "ALTER TABLE network_asks ADD COLUMN ask_group TEXT;");

        var asks = new NetworkAskService(db.ConnectionString, Store(new PolicyStore(db.ConnectionString)), (_, _, _, _, _) => Task.CompletedTask).Asks(pendingOnly: false);
        Assert.Equal(2, asks.Count);
        Assert.Equal(70, asks.Single(a => a.MemberName == "Priya").MemberId);
        Assert.Null(asks.Single(a => a.MemberName == "Gone").MemberId);
        Assert.Equal(2, asks.Single(a => a.MemberName == "Gone").Count);
        Assert.Empty(new PolicyStore(db.ConnectionString).TeamHosts(7));
    }
}
