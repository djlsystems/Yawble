using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Storage;

namespace Yawble.Core.Tests.Storage;

/// <summary>
/// One statement in one call (run, one value, rows) and a unit of work that is all or nothing. Fakes only: a database
/// in memory with one table.
/// </summary>
public sealed class DbCommandsTests : IDisposable
{
    private readonly SqliteConnection _c = new("Data Source=:memory:");

    public DbCommandsTests()
    {
        _c.Open();
        _c.Exec("CREATE TABLE things (id INTEGER PRIMARY KEY, name TEXT NOT NULL, note TEXT, size INTEGER);");
    }

    public void Dispose() => _c.Dispose();

    private long Count() => _c.ScalarLong("SELECT COUNT(*) FROM things;");

    [Fact]
    public void Exec_binds_the_parameters_and_says_how_many_rows_changed()
    {
        Assert.Equal(1, _c.Exec("INSERT INTO things (name, size) VALUES ($n, $s);", ("$n", "a"), ("$s", 3L)));
        Assert.Equal(1, _c.Exec("INSERT INTO things (name, size) VALUES ($n, $s);", ("$n", "b"), ("$s", 3L)));

        Assert.Equal(2, _c.Exec("UPDATE things SET size = $to WHERE size = $from;", ("$from", 3L), ("$to", 4L)));
        Assert.Equal(0, _c.Exec("DELETE FROM things WHERE name = $n;", ("$n", "nobody")));
    }

    [Fact]
    public void A_null_parameter_is_stored_as_NULL()
    {
        _c.Exec("INSERT INTO things (name, note) VALUES ($n, $note);", ("$n", "a"), ("$note", null));

        Assert.Equal(1, _c.ScalarLong("SELECT COUNT(*) FROM things WHERE note IS NULL;"));
    }

    [Fact]
    public void A_parameter_the_statement_does_not_name_is_ignored()
    {
        _c.Exec("INSERT INTO things (name) VALUES ($n);", ("$n", "a"), ("$unused", 7L));

        Assert.Equal("a", _c.ScalarString("SELECT name FROM things;"));
    }

    [Fact]
    public void A_parameter_the_statement_names_and_the_call_leaves_out_fails()
    {
        Assert.Throws<InvalidOperationException>(() => _c.Exec("INSERT INTO things (name) VALUES ($n);"));
    }

    [Fact]
    public void A_statement_that_breaks_a_rule_of_the_table_throws()
    {
        Assert.Throws<SqliteException>(() => _c.Exec("INSERT INTO things (name) VALUES ($n);", ("$n", null)));
    }

    [Fact]
    public void Scalar_is_null_for_no_row_and_for_NULL()
    {
        _c.Exec("INSERT INTO things (name) VALUES ('a');");

        Assert.Null(_c.Scalar("SELECT name FROM things WHERE id = $id;", ("$id", 99L)));
        Assert.Null(_c.Scalar("SELECT note FROM things;"));
        Assert.Equal("a", _c.Scalar("SELECT name FROM things;"));
        Assert.Equal(1L, _c.Scalar("SELECT id FROM things;"));
    }

    [Fact]
    public void ScalarLong_is_zero_for_no_row_and_for_NULL()
    {
        _c.Exec("INSERT INTO things (name, size) VALUES ('a', 12);");
        _c.Exec("INSERT INTO things (name) VALUES ('b');");

        Assert.Equal(12, _c.ScalarLong("SELECT size FROM things WHERE name = 'a';"));
        Assert.Equal(0, _c.ScalarLong("SELECT size FROM things WHERE name = 'b';"));
        Assert.Equal(0, _c.ScalarLong("SELECT size FROM things WHERE name = 'nobody';"));
        Assert.Equal(0, _c.ScalarLong("SELECT MAX(size) FROM things WHERE name = 'nobody';"));
    }

    [Fact]
    public void ScalarString_is_the_value_as_text_and_null_for_no_row_and_for_NULL()
    {
        _c.Exec("INSERT INTO things (name, size) VALUES ('a', 12);");

        Assert.Equal("a", _c.ScalarString("SELECT name FROM things;"));
        Assert.Equal("12", _c.ScalarString("SELECT size FROM things;"));
        Assert.Equal("", _c.ScalarString("SELECT '';"));
        Assert.Null(_c.ScalarString("SELECT note FROM things;"));
        Assert.Null(_c.ScalarString("SELECT name FROM things WHERE id = 99;"));
    }

    [Fact]
    public void Query_maps_every_row_in_order()
    {
        _c.Exec("INSERT INTO things (name, note, size) VALUES ('b', 'second', 2), ('a', NULL, NULL), ('c', 'third', 3);");

        var rows = _c.Query("SELECT name, note, size FROM things WHERE name <> $skip ORDER BY name;",
            r => (Name: r.GetString(0), Note: r.StringOrNull(1), Size: r.LongOrNull(2)), ("$skip", "c"));

        Assert.Equal([("a", null, null), ("b", "second", 2L)], rows);
    }

    [Fact]
    public void Query_of_no_rows_is_an_empty_list()
    {
        Assert.Empty(_c.Query("SELECT name FROM things;", r => r.GetString(0)));
    }

    [Fact]
    public void QueryFirst_is_the_first_row_or_the_default()
    {
        _c.Exec("INSERT INTO things (name, size) VALUES ('a', 1), ('b', 2);");

        Assert.Equal("b", _c.QueryFirst("SELECT name FROM things ORDER BY name DESC;", r => r.GetString(0)));
        Assert.Null(_c.QueryFirst("SELECT name FROM things WHERE size = $s;", r => r.GetString(0), ("$s", 9L)));
        Assert.Equal(0, _c.QueryFirst("SELECT size FROM things WHERE size = 9;", r => r.GetInt64(0)));
        Assert.Null(_c.QueryFirst("SELECT size FROM things WHERE size = 9;", r => (long?)r.GetInt64(0)));
    }

    [Fact]
    public void A_mapper_that_throws_leaves_the_connection_usable()
    {
        _c.Exec("INSERT INTO things (name) VALUES ('a');");

        Assert.Throws<FormatException>(() => _c.Query<string>("SELECT name FROM things;", _ => throw new FormatException("no")));

        Assert.Equal(1, _c.Exec("UPDATE things SET note = 'x';"));
    }

    [Fact]
    public void InTransaction_keeps_everything_when_the_work_returns()
    {
        _c.InTransaction(tx =>
        {
            _c.Exec(tx, "INSERT INTO things (name) VALUES ('a');");
            _c.Exec(tx, "INSERT INTO things (name) VALUES ('b');");
        });

        Assert.Equal(2, Count());
    }

    [Fact]
    public void InTransaction_keeps_nothing_when_the_work_throws_and_the_exception_goes_on()
    {
        _c.Exec("INSERT INTO things (name) VALUES ('before');");

        var e = Assert.Throws<InvalidOperationException>(() => _c.InTransaction(tx =>
        {
            _c.Exec(tx, "INSERT INTO things (name) VALUES ('a');");
            Assert.Equal(2, _c.ScalarLong(tx, "SELECT COUNT(*) FROM things;"));
            throw new InvalidOperationException("stop");
        }));

        Assert.Equal("stop", e.Message);
        Assert.Equal(1, Count());
    }

    [Fact]
    public void InTransaction_keeps_nothing_when_a_statement_fails()
    {
        Assert.Throws<SqliteException>(() => _c.InTransaction(tx =>
        {
            _c.Exec(tx, "INSERT INTO things (name) VALUES ('a');");
            _c.Exec(tx, "INSERT INTO things (name) VALUES (NULL);");
        }));

        Assert.Equal(0, Count());
    }

    [Fact]
    public void A_call_without_a_transaction_joins_the_one_open_on_the_connection()
    {
        Assert.Throws<FormatException>(() => _c.InTransaction(_ =>
        {
            _c.Exec("INSERT INTO things (name) VALUES ('a');");
            Assert.Equal(1, Count());
            throw new FormatException("no");
        }));

        Assert.Equal(0, Count());
    }

    [Fact]
    public void InTransaction_returns_what_the_work_returns_and_another_can_follow()
    {
        var id = _c.InTransaction(tx =>
        {
            _c.Exec(tx, "INSERT INTO things (name) VALUES ('a');");
            return _c.ScalarLong(tx, "SELECT last_insert_rowid();");
        });
        Assert.Throws<FormatException>(() => _c.InTransaction<long>(_ => throw new FormatException("no")));
        var names = _c.InTransaction(tx => _c.Query(tx, "SELECT name FROM things;", r => r.GetString(0)));

        Assert.Equal(1, id);
        Assert.Equal(["a"], names);
    }

    [Fact]
    public void Command_gives_the_bound_command_for_a_read_the_caller_steps_through()
    {
        _c.Exec("INSERT INTO things (name) VALUES ('a'), ('b');");

        using var cmd = _c.Command("SELECT name FROM things WHERE name > $n ORDER BY name;", ("$n", "a"));
        using var r = cmd.ExecuteReader();

        Assert.True(r.Read());
        Assert.Equal("b", r.GetString(0));
        Assert.False(r.Read());
    }
}
