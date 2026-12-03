using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Concierge;

/// <summary>
/// The Concierge's notes: whole in every turn's prompt up to their limit (Settings > Concierge), a write refused when
/// it was not made from the whole notes as they are now, a write that drops much of them refused unless it says it
/// compacts, every write a version the person can restore. A temp database and a bus that never runs: no agent.
/// </summary>
public class ConciergeNotesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDb _db = new();
    private readonly BusEngine _bus;
    private readonly ConciergeStore _store;

    public ConciergeNotesTests()
    {
        _bus = new BusEngine(_db.OpenStore(), new UnavailableRunner());
        _store = new ConciergeStore(_db.ConnectionString);
        _store.Create("c1", "t", "claude", null);
    }

    public void Dispose()
    {
        _bus.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _db.Dispose();
    }

    private ConciergeTools Turn(int? seen)
    {
        var turn = new ConciergeTurn("c1", byPerson: true, remote: false);
        return new ConciergeTools(_bus, _store, (_, _, _) => Task.FromResult<JsonNode?>(null), () => null, "c1", null, null, false, turn) { NotesSeen = seen };
    }

    private static async Task<(string Text, bool Error)> Call(ConciergeTools tools, string name, JsonObject args)
    {
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = name, ["arguments"] = args } };
        var reply = JsonNode.Parse((await tools.HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct)).Json!)!["result"]!;
        return (reply["content"]![0]!["text"]!.GetValue<string>(), reply["isError"]?.GetValue<bool>() == true);
    }

    private static string Lines(int n, string what = "line") => string.Join("\n", Enumerable.Range(1, n).Select(i => $"- {what} {i}: {new string('x', 60)}"));

    [Fact]
    public async Task AWriteFromAPartOfTheNotes_IsRefused_AndTheRestIsNeverErased()
    {
        var full = Lines(200); // ~14,000 characters, past the old 4,000 the prompt showed
        _store.SaveNotes(full);
        var now = _store.NotesNow();

        // A turn that saw only part of them (the prompt clipped them, notes_read not called): refused, nothing changes.
        var partial = await Call(Turn(null), "notes_write", new() { ["text"] = full[..4_000] + "\n- a new line" });
        Assert.True(partial.Error);
        Assert.Contains("notes_read", partial.Text);
        Assert.Equal(full, _store.Notes());

        // Saw them whole, but they changed since (another conversation wrote): refused again.
        var stale = Turn(now.Version);
        _store.SaveNotes(full + "\n- from another conversation");
        Assert.Contains("changed since you read them", (await Call(stale, "notes_write", new() { ["text"] = full + "\n- mine" })).Text);

        // notes_read, merge, write: saved as a new version.
        var read = await Call(stale, "notes_read", []);
        Assert.EndsWith("from another conversation", read.Text);
        var ok = await Call(stale, "notes_write", new() { ["text"] = read.Text + "\n- mine" });
        Assert.False(ok.Error, ok.Text);
        Assert.StartsWith("ok: notes saved as version 3", ok.Text);
        Assert.EndsWith("- mine", _store.Notes());

        // The same turn may write again: it saw its own write.
        Assert.False((await Call(stale, "notes_write", new() { ["text"] = _store.Notes() + "\n- and more" })).Error);
    }

    [Fact]
    public async Task AWriteThatDropsMostOfTheNotes_NeedsCompact_AndTheLimitIsTheSettings()
    {
        var full = Lines(100);
        var seen = _store.SaveNotes(full);
        var turn = Turn(seen);

        var shrink = await Call(turn, "notes_write", new() { ["text"] = Lines(20) });
        Assert.True(shrink.Error);
        Assert.Contains("compact: true", shrink.Text);
        Assert.Equal(full, _store.Notes());

        Assert.False((await Call(turn, "notes_write", new() { ["text"] = Lines(20), ["compact"] = true })).Error);
        Assert.Equal(Lines(20), _store.Notes());

        // The limit: 32,000 by default, one of the choices in Settings > Concierge; over it, refused with how to compact.
        Assert.Equal(ConciergeStore.DefaultNotesLimit, _store.NotesLimit());
        var tooLong = await Call(turn, "notes_write", new() { ["text"] = new string('y', 32_001) });
        Assert.True(tooLong.Error);
        Assert.Contains("32,000", tooLong.Text);
        Assert.Contains("Keep every preference", tooLong.Text);
        _store.SetNotesLimit(64_000);
        Assert.False((await Call(turn, "notes_write", new() { ["text"] = new string('y', 32_001) })).Error);
        Assert.Throws<ArgumentException>(() => _store.SetNotesLimit(5));

        // Near the limit, the answer says to compact next time.
        Assert.Contains("of your limit", (await Call(turn, "notes_write", new() { ["text"] = new string('z', 50_000) })).Text);
    }

    [Fact]
    public async Task EveryWriteIsAVersion_TheNewestFiftyAreKept_AndRestoreIsThePersonsNewVersion()
    {
        for (var i = 1; i <= 55; i++) _store.SaveNotes($"notes {i}");
        var versions = _store.NotesVersions();
        Assert.Equal(ConciergeStore.NotesVersionsKept, versions.Count);
        Assert.Equal((55, "concierge", "notes 55".Length), (versions[0].Version, versions[0].Writer, versions[0].Chars));
        Assert.Equal(6, versions[^1].Version);
        Assert.Null(_store.NotesVersionText(5));

        var restored = _store.SaveNotes(_store.NotesVersionText(10)!, ConciergeStore.NotesWriterPerson);
        Assert.Equal((56, "notes 10", ConciergeStore.NotesWriterPerson), (restored, _store.Notes(), _store.NotesVersions()[0].Writer));

        // A turn that saw version 55 cannot write over the person's restore unread.
        var (text, error) = await Call(Turn(55), "notes_write", new() { ["text"] = "notes 55 and mine" });
        Assert.True(error);
        Assert.Contains("changed since", text);
    }

    [Fact]
    public void ThePromptCarriesTheNotesWhole_UpToTheLimit_AndGrowsByThem()
    {
        var notes = Lines(200);
        var prompt = ConciergePrompt.Build("(teams)", null, notes, [], DateTimeOffset.Now, notesLimit: 32_000);
        Assert.Contains(notes, prompt);
        Assert.Contains($"## Your notes ({notes.Length:N0} of 32,000 characters)", prompt);
        Assert.DoesNotContain("call notes_read before notes_write", prompt);
        Assert.True(ConciergePrompt.NotesWhole(notes, 32_000));

        // A limit lowered below the notes: the prompt shows part, says so, and the turn must read them before writing.
        var clipped = ConciergePrompt.Build("(teams)", null, notes, [], DateTimeOffset.Now, notesLimit: 4_000);
        Assert.DoesNotContain(notes, clipped);
        Assert.Contains("only part of your notes: call notes_read before notes_write", clipped);
        Assert.False(ConciergePrompt.NotesWhole(notes, 4_000));

        // Past three quarters of what binds (the limit, or the prompt's room for them when that is less): told to compact on
        // the next write.
        Assert.Contains("on your next notes_write, compact them", ConciergePrompt.Build("(teams)", null, notes, [], DateTimeOffset.Now, notesLimit: 16_000));
    }

    [Fact]
    public void ThePromptNeverPassesTheCommandLinesRoom_TheNotesThenTheLessonsGiveWay_AndTheNewMessageStaysWhole()
    {
        // Long notes under the highest limit, lessons and a full team list: past what Windows takes on a command line.
        var notes = string.Join("\n", Enumerable.Range(1, 300).Select(i => $"- note {i}: {new string('n', 45)}")); // ~16,000
        var lessons = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"- lesson {i}: {new string('l', 45)}")); // ~2,300
        var teams = new string('t', ConciergePrompt.TeamsChars);
        var history = Enumerable.Range(1, 10).Select(i => new ConciergeMessageRow(i, "c", i % 2 == 1 ? "user" : "assistant",
            $"message {i} " + new string('m', 1_500), "2026-12-03T20:00:00Z", null, null, [], null, null)).ToList();
        history.Add(new ConciergeMessageRow(11, "c", "user", "can you clear the message?", "2026-12-03T20:01:00Z", null, null, [], null, null));

        var turn = ConciergePrompt.BuildTurn(teams, "agent test", notes, history, DateTimeOffset.Now, lessons: lessons, notesLimit: 32_000, lessonsLimit: 8_000);
        Assert.True(turn.Text.Length <= ConciergePrompt.CommandLineChars, $"{turn.Text.Length:N0} characters");
        Assert.False(turn.NotesWhole);
        Assert.Contains("only part of your notes: call notes_read before notes_write", turn.Text);
        Assert.True(turn.LessonsWhole);
        Assert.Contains(lessons, turn.Text);
        Assert.EndsWith("## The person now says\ncan you clear the message?", turn.Text.TrimEnd());
        Assert.Contains("## The conversation so far", turn.Text);

        // Notes and lessons both at the highest limits: both give way, each keeping its least part.
        var hugeLessons = string.Join("\n", Enumerable.Range(1, 500).Select(i => $"- lesson {i}: {new string('l', 45)}")); // ~29,000
        var both = ConciergePrompt.BuildTurn(teams, null, notes, history, DateTimeOffset.Now, lessons: hugeLessons, notesLimit: 32_000, lessonsLimit: 32_000);
        Assert.True(both.Text.Length <= ConciergePrompt.CommandLineChars, $"{both.Text.Length:N0} characters");
        Assert.False(both.NotesWhole);
        Assert.False(both.LessonsWhole);
        Assert.Contains("only part of your lessons", both.Text);

        // A prompt that fits is unchanged: everything whole.
        var small = ConciergePrompt.BuildTurn("(teams)", null, "short notes", [], DateTimeOffset.Now, lessons: "- a lesson", notesLimit: 32_000);
        Assert.True(small.NotesWhole && small.LessonsWhole);
        Assert.Equal(small.Text, ConciergePrompt.Build("(teams)", null, "short notes", [], DateTimeOffset.Now, lessons: "- a lesson", notesLimit: 32_000));
    }

    [Fact]
    public async Task TheLessonsLimit_IsASetting_TheWriteKeepsToIt_AndThePromptCarriesThemWhole()
    {
        Assert.Equal(Yawble.Core.Skills.ConciergeRetros.DefaultMaxChars, _store.LessonsLimit());
        Assert.Equal(8_000, _store.LessonsLimit());
        Assert.Throws<ArgumentException>(() => _store.SetLessonsLimit(5_000));

        var turn = Turn(null);
        turn.LessonsSeen = 0;
        var big = "## All teams\n" + string.Join("\n", Enumerable.Range(1, 120).Select(i => $"- lesson {i}: {new string('x', 60)}")); // ~8,900
        var refused = await Call(turn, "concierge_retros_write", new() { ["text"] = big });
        Assert.True(refused.Error);
        Assert.Contains("8,000", refused.Text);

        _store.SetLessonsLimit(16_000);
        var ok = await Call(turn, "concierge_retros_write", new() { ["text"] = big });
        Assert.False(ok.Error, ok.Text);

        var prompt = ConciergePrompt.Build("(teams)", null, "", [], DateTimeOffset.Now, lessons: big, lessonsLimit: 16_000);
        Assert.Contains(big.Trim(), prompt);
        Assert.Contains($"(of 16,000 characters)".Replace("(of", $"({big.Trim().Length:N0} of"), prompt);
        Assert.DoesNotContain("of your limit: in your next retrospective", prompt);
        Assert.Contains("of your limit: in your next retrospective", ConciergePrompt.Build("(teams)", null, "", [], DateTimeOffset.Now, lessons: big, lessonsLimit: 8_000));
    }

    [Fact]
    public void TheMigrationKeepsTheNotesAsTheFirstVersion()
    {
        // TempDb runs every migration on an empty database; a database with notes before 0078 gets them as version 1.
        using var c = Yawble.Core.Storage.Db.Open(_db.ConnectionString);
        Assert.Equal(0, _store.NotesNow().Version);
        _store.SaveNotes("before");
        Assert.Equal(1, _store.NotesNow().Version);
        var sql = typeof(ConciergeStore).Assembly.GetManifestResourceStream("Yawble.Core.Migrations.0078_concierge_notes_versions.sql");
        Assert.NotNull(sql);
        Assert.Contains("SELECT text, 'concierge', updated_at FROM concierge_notes", new StreamReader(sql!).ReadToEnd());
    }
}
