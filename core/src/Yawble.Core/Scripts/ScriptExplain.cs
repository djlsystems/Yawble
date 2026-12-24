using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Yawble.Core.Ipc;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Ui;

namespace Yawble.Core.Scripts;

/// <summary>A script's kept words (0085): the saved files' <see cref="ScriptExplain.CodeHash"/> they were written for, and the checked JSON.</summary>
public sealed record ScriptExplanation(long ScriptId, string CodeHash, string Words, string UpdatedAt);

/// <summary>
/// The plain-language words of a script's Explain dialog. An agent pass reads the script's SAVED version (one reply, no
/// tools, nothing changed), and its reply is kept only once <see cref="ScriptExplainWords"/> checked it; a failed pass
/// keeps the words there were and says why. Words are written for one saved version (its <see cref="CodeHash"/>): a
/// later Save makes them stale, and a script that has words is then explained again by itself. A script never
/// explained is explained only when the person asks (<see cref="RefreshAsync"/>). One pass per script at a time.
/// </summary>
public sealed partial class ScriptExplain
{
    /// <summary>A script's words changed, or a pass started or ended: { id } and the <see cref="ExplainAsync"/> answer.</summary>
    public const string WordsEvent = "scripts.explainChanged";

    private readonly ScriptStore _scripts;
    private readonly ScriptFolders _folders;
    private readonly string _connectionString;
    private readonly Func<ScriptRow, string, CancellationToken, Task<string>> _agent;
    private readonly AppEvents? _events;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<long, Pass> _passes = new();
    private readonly ConcurrentDictionary<long, string> _errors = new();

    private sealed class Pass
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Done => _done.Task;
        public void Ended() => _done.TrySetResult();

        /// <summary>The script was saved again while this pass ran: once it ends, a pass for the newer version follows.</summary>
        public volatile bool Again;
    }

    /// <summary>The hosts of the integrations a script names (an API's or website's address); null: none are given.</summary>
    public Func<IReadOnlyList<string>, IReadOnlyList<string>>? HostsOf { get; set; }

    /// <param name="agent">One agent pass: the script and the prompt in, the agent's reply text out (throws when the run failed).</param>
    public ScriptExplain(ScriptStore scripts, ScriptFolders folders, string connectionString,
        Func<ScriptRow, string, CancellationToken, Task<string>> agent, AppEvents? events, TimeProvider? clock = null)
    {
        _scripts = scripts;
        _folders = folders;
        _connectionString = connectionString;
        _agent = agent;
        _events = events;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Whether a pass runs on the script.</summary>
    public bool IsWorking(long scriptId) => _passes.ContainsKey(scriptId);

    /// <summary>The going pass of a script, or a finished task when none goes (a pass that follows a save goes on in it).</summary>
    public async Task IdleAsync(long scriptId)
    {
        while (_passes.TryGetValue(scriptId, out var pass)) await pass.Done;
    }

    // ---------------------------------------------------------------- reading

    /// <summary>
    /// scripts.explain: { words, stale, working, error?, needs, savedCode }. words: the kept words (null: none yet); stale: words
    /// there are, written for another saved version than the script's now; working: a pass runs; error: why the last
    /// pass failed (the words kept are the earlier ones); needs: what the saved version needs, from its script.json and
    /// code, never from the agent; savedCode: the saved version's JavaScript files' text by path.
    /// </summary>
    public async Task<JsonObject> ExplainAsync(ScriptRow script, CancellationToken ct)
    {
        var saved = await SavedAsync(script, ct);
        var kept = Get(script.Id);
        var answer = new JsonObject
        {
            ["words"] = kept is null ? null : JsonNode.Parse(kept.Words),
            ["stale"] = kept is not null && !string.Equals(kept.CodeHash, saved?.Hash, StringComparison.Ordinal),
            ["working"] = IsWorking(script.Id),
        };
        if (_errors.TryGetValue(script.Id, out var error)) answer["error"] = error;
        answer["needs"] = Needs(script, saved);
        answer["savedCode"] = SavedCode(saved);
        return answer;
    }

    /// <summary>
    /// The saved version's JavaScript files by path, line endings as "\n" (null before the first Save): the dialog charts
    /// these, never the editor's unsaved text, so the words' lines land on the boxes they were written for.
    /// </summary>
    private static JsonObject? SavedCode(Saved? saved)
    {
        if (saved is null) return null;
        var code = new JsonObject();
        foreach (var f in saved.Files)
            if (!f.Binary && JavaScriptFile().IsMatch(f.Path)) code[f.Path] = f.Text;
        return code;
    }

    [GeneratedRegex(@"\.(m?js|cjs)$", RegexOptions.IgnoreCase)]
    private static partial Regex JavaScriptFile();

    /// <summary>What the script needs: its integrations, host tasks, settings and the hosts of its integrations.</summary>
    private JsonObject Needs(ScriptRow script, Saved? saved)
    {
        ScriptManifest? manifest = null;
        try
        {
            // The saved version's script.json; before the first Save, the working one.
            var text = saved is null ? _folders.Read(script.Key, ScriptManifest.File)
                : saved.Files.FirstOrDefault(f => f.Path == ScriptManifest.File)?.Text ?? throw new ScriptProblem("the saved version has no script.json");
            manifest = ScriptManifest.Parse(text);
        }
        catch (Exception e) when (e is ScriptProblem or IOException or UnauthorizedAccessException) { /* nothing is known of it */ }
        var integrations = manifest?.Integrations ?? [];
        var hostTasks = (saved?.Files ?? [])
            .Where(f => f.Path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) || f.Path.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase))
            .SelectMany(f => HostTaskCall().Matches(f.Text).Select(m => m.Groups["name"].Value.Trim()))
            .Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        var read = ReadNames(script, integrations);
        var hosts = read.Count == 0 ? [] : HostsOf?.Invoke(read) ?? [];
        return new JsonObject
        {
            ["integrations"] = Strings(integrations),
            ["hostTasks"] = Strings(hostTasks),
            ["settings"] = Strings(manifest?.Settings.Select(s => s.Name) ?? []),
            ["hosts"] = Strings(hosts.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)),
        };
    }

    /// <summary>The integrations the script's names stand for on the teams that use it (a team move may have renamed one there); as written when no team does.</summary>
    private IReadOnlyList<string> ReadNames(ScriptRow script, IReadOnlyList<string> integrations)
    {
        var uses = integrations.Count == 0 ? [] : _scripts.UsesOf(script.Id);
        if (uses.Count == 0) return integrations;
        return [.. uses.SelectMany(u => integrations.Select(i => Integrations.IntegrationService.ScriptNameFor(_connectionString, u.TeamId, i)))
            .Where(n => !n.Removed).Select(n => n.Name).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    [GeneratedRegex("""\bhostTask\s*\(\s*(['"`])(?<name>[^'"`\r\n]{1,200})\1\s*\)""")]
    private static partial Regex HostTaskCall();

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode?)JsonValue.Create(v))]);

    /// <summary>
    /// The hosts of the named integrations: each web API's or website's address (integrations named "email:..." or that
    /// are mailboxes have none here).
    /// </summary>
    public static IReadOnlyList<string> IntegrationHosts(string connectionString, IReadOnlyList<string> integrations)
    {
        var hosts = new List<string>();
        using var c = Db.Open(connectionString);
        foreach (var raw in integrations)
        {
            var name = raw.Trim();
            if (name.StartsWith("email:", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.StartsWith("api:", StringComparison.OrdinalIgnoreCase)) name = name[4..].Trim();
            if (c.Scalar("SELECT base_url FROM apis WHERE name = $n COLLATE NOCASE;", ("$n", name)) is string url
                && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
                hosts.Add(uri.Host);
        }
        return hosts;
    }

    // ---------------------------------------------------------------- a pass

    /// <summary>
    /// scripts.explainRefresh: starts a pass over the saved version; returns the <see cref="ExplainAsync"/> answer
    /// (working: true). A pass already going is not started twice. A script never saved is refused: words are written for
    /// a saved version.
    /// </summary>
    public async Task<JsonObject> RefreshAsync(ScriptRow script, CancellationToken ct)
    {
        if (script.SavedCommit is null) throw new RpcException("refused", "save the script first: its words are written for its saved version");
        Start(script);
        return await ExplainAsync(script, ct);
    }

    /// <summary>
    /// After a Save: a script that has words gets them written again for the new version, in the background. A script
    /// without words is left alone (the person asks for them). Returns when the pass, if any, was started.
    /// </summary>
    public async Task AfterSaveAsync(ScriptRow script, CancellationToken ct)
    {
        if (Get(script.Id) is not { } kept) return;
        if (_passes.TryGetValue(script.Id, out var going))
        {
            going.Again = true;
            return;
        }
        var saved = await SavedAsync(script, ct);
        if (saved is null || string.Equals(saved.Hash, kept.CodeHash, StringComparison.Ordinal)) return;
        Start(script);
    }

    /// <summary><see cref="AfterSaveAsync"/> for a caller that does not wait on it: what goes wrong is kept as the script's error, never thrown.</summary>
    public async Task SafeAfterSaveAsync(ScriptRow script)
    {
        try { await AfterSaveAsync(script, CancellationToken.None); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ScriptProblem or GitException or SqliteException)
        {
            _errors[script.Id] = $"the words could not be written again for the new version: {e.Message}";
        }
    }

    private void Start(ScriptRow script)
    {
        var pass = new Pass();
        if (!_passes.TryAdd(script.Id, pass)) return;
        _errors.TryRemove(script.Id, out _);
        _ = Task.Run(() => RunAsync(script.Id, pass));
    }

    private async Task RunAsync(long scriptId, Pass pass)
    {
        try
        {
            await PublishAsync(scriptId);
            do
            {
                pass.Again = false;
                await OnePassAsync(scriptId);
            }
            while (pass.Again && Get(scriptId) is not null && _scripts.Get(scriptId) is not null);
        }
        catch (Exception e)
        {
            _errors[scriptId] = $"the words could not be written: {e.Message}";
        }
        finally
        {
            _passes.TryRemove(scriptId, out _);
            try { await PublishAsync(scriptId); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ScriptProblem or GitException or SqliteException) { /* the script went meanwhile */ }
            finally { pass.Ended(); }
            // Saved again just as the pass ended: the newer version is explained too.
            if (pass.Again && _scripts.Get(scriptId) is { } script) await SafeAfterSaveAsync(script);
        }
    }

    private async Task OnePassAsync(long scriptId)
    {
        if (_scripts.Get(scriptId) is not { } script) return;
        var saved = await SavedAsync(script, CancellationToken.None);
        if (saved is null) { _errors[scriptId] = "the script has no saved version to explain"; return; }
        var texts = saved.Files.Where(f => !f.Binary).ToList();
        if (texts.Count == 0) { _errors[scriptId] = "the saved version has no text files to explain"; return; }
        var prompt = ScriptExplainPrompt.Build(script.Name, script.Description, [.. texts.Select(f => (f.Path, f.Text))]);
        string reply;
        try { reply = await _agent(script, prompt, CancellationToken.None); }
        catch (RpcException e) { _errors[scriptId] = e.Message; return; }
        var lines = texts.ToDictionary(f => f.Path, f => Lines(f.Text).Length, StringComparer.Ordinal);
        var result = ScriptExplainWords.Check(reply, lines);
        if (result.Words is null) { _errors[scriptId] = result.Error!; return; }
        if (_scripts.Get(scriptId) is null) return;
        try { Put(scriptId, saved.Hash, result.Words.ToJsonString()); }
        catch (SqliteException) when (_scripts.Get(scriptId) is null) { return; } // deleted meanwhile: its words go with it
        _errors.TryRemove(scriptId, out _);
    }

    private async Task PublishAsync(long scriptId)
    {
        if (_events is null || _scripts.Get(scriptId) is not { } script) return;
        var answer = await ExplainAsync(script, CancellationToken.None);
        answer["id"] = scriptId;
        _events.Publish(WordsEvent, answer);
    }

    // ---------------------------------------------------------------- the saved files and their hash

    /// <summary>One saved file: its path ("lib/a.js"), its text with line endings as "\n", and whether it is not text.</summary>
    public sealed record SavedFile(string Path, string Text, bool Binary);

    private sealed record Saved(IReadOnlyList<SavedFile> Files, string Hash);

    /// <summary>The files of the script's saved version, with their hash; null before the first Save.</summary>
    private async Task<Saved?> SavedAsync(ScriptRow script, CancellationToken ct)
    {
        if (script.SavedCommit is not { } commit) return null;
        var to = Path.Combine(_folders.CodeFolderOf(script.Key), "explain-" + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            await _folders.ExportAsync(script.Key, commit, to, ct);
            var files = new List<SavedFile>();
            foreach (var full in Directory.EnumerateFiles(to, "*", SearchOption.AllDirectories))
            {
                var path = System.IO.Path.GetRelativePath(to, full).Replace(System.IO.Path.DirectorySeparatorChar, '/');
                if (path.StartsWith("node_modules/", StringComparison.OrdinalIgnoreCase) || path.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase)) continue;
                var bytes = File.ReadAllBytes(full);
                files.Add(Read(path, bytes));
            }
            files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            return new Saved(files, CodeHash(files));
        }
        finally
        {
            try { ScriptWorkingCopy.Remove(to); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a leftover copy beside the scripts */ }
        }
    }

    /// <summary>A file's text as the words read it: UTF-8, line endings as "\n"; a file with a NUL byte is not text (its bytes as Base64).</summary>
    public static SavedFile Read(string path, byte[] bytes)
    {
        if (Array.IndexOf(bytes, (byte)0) >= 0) return new SavedFile(path, Convert.ToBase64String(bytes), true);
        var text = new UTF8Encoding(false).GetString(bytes);
        if (text.StartsWith((char)0xFEFF)) text = text[1..];
        return new SavedFile(path, Normalise(text), false);
    }

    public static string Normalise(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>A text's lines as the prompt numbers them (from 1): a last line break ends the last line, it starts no new one.</summary>
    public static string[] Lines(string text)
    {
        if (text.Length == 0) return [];
        var lines = text.Split('\n');
        return text.EndsWith('\n') ? lines[..^1] : lines;
    }

    /// <summary>
    /// What names a saved version's files: the SHA-256 of each file's path and content in path order, line endings
    /// normalised, so the same files hash the same however their line endings were saved.
    /// </summary>
    public static string CodeHash(IEnumerable<SavedFile> files)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var f in files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            var path = Encoding.UTF8.GetBytes(f.Path);
            var content = Encoding.UTF8.GetBytes(f.Text);
            sha.AppendData(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{path.Length}:{content.Length}:{(f.Binary ? 'b' : 't')}:")));
            sha.AppendData(path);
            sha.AppendData(content);
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    // ---------------------------------------------------------------- storage

    public ScriptExplanation? Get(long scriptId)
    {
        using var c = Db.Open(_connectionString);
        return c.Query("SELECT script_id, code_hash, words, updated_at FROM script_explanations WHERE script_id = $s;",
            r => new ScriptExplanation(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3)), ("$s", scriptId)).SingleOrDefault();
    }

    public void Put(long scriptId, string codeHash, string words)
    {
        using var c = Db.Open(_connectionString);
        c.Exec("""
            INSERT INTO script_explanations (script_id, code_hash, words, updated_at) VALUES ($s, $h, $w, $at)
            ON CONFLICT(script_id) DO UPDATE SET code_hash = excluded.code_hash, words = excluded.words, updated_at = excluded.updated_at;
            """, ("$s", scriptId), ("$h", codeHash), ("$w", words), ("$at", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)));
    }
}
