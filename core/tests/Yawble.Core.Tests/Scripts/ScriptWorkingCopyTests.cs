using Yawble.Core.Ops;
using Yawble.Core.Scripts;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// The way back from an agent's copy of a script's working files: only what differs is written, each file through the
/// script's path rules; what they refuse is left out and named; nothing is deleted for what was not read. A temporary
/// folder and a local git only.
/// </summary>
public sealed class ScriptWorkingCopyTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-code-").FullName;
    private readonly ScriptFolders _folders;
    private const long Team = 3;
    private const string Key = "sorter";

    public ScriptWorkingCopyTests() => _folders = new ScriptFolders(Path.Combine(_dir, "scripts"), new HostGit(Path.Combine(_dir, "gitconfig-empty")));

    public void Dispose()
    {
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Before => Path.Combine(_dir, "before");
    private string After => Path.Combine(_dir, "after");
    private string Script => _folders.FolderOf(Key);

    /// <summary>A script with some files, a copy of it as the base, and the agent's copy.</summary>
    private async Task Given(params (string Path, string Text)[] files)
    {
        await _folders.CreateAsync(Key, ScriptManifest.New("Sorter", ""), "import { log } from 'yawble';\n", Ct);
        foreach (var (path, text) in files) _folders.Write(Key, path, text);
        _folders.CopyWorkingFiles(Key, Before);
        ScriptWorkingCopy.CopyTree(Before, After);
    }

    private ScriptChanges Apply() => ScriptWorkingCopy.Apply(_folders, Key, Before, After);

    private string[] Files() => [.. _folders.Files(Key).Select(f => f.Path)];

    [Fact]
    public async Task TheCopy_HoldsTheWorkingFilesAndFolders_WithoutGitAndWithoutLinks()
    {
        await Given(("lib/a.js", "a"), ("notes.md", "n"));
        _folders.MakeFolder(Key, "empty");
        var linked = Path.Combine(Script, "linked");
        Directory.CreateDirectory(linked);
        File.WriteAllText(Path.Combine(linked, "secret.txt"), "elsewhere");
        PathLinks.SeenAsLink.Value = p => string.Equals(p, linked, StringComparison.OrdinalIgnoreCase);
        try { _folders.CopyWorkingFiles(Key, Before); }
        finally { PathLinks.SeenAsLink.Value = null; }

        var copied = Directory.EnumerateFileSystemEntries(Before, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(Before, p).Replace('\\', '/')).Order().ToArray();
        Assert.Equal(["empty", "lib", "lib/a.js", "main.js", "notes.md", "script.json"], copied);
        // The copy is beside the scripts, never inside one.
        Assert.StartsWith(Path.Combine(_dir, "scripts", ".code", Key), _folders.CodeFolderOf(Key));
        Assert.Throws<ScriptProblem>(() => _folders.CodeFolderOf("../x"));
    }

    [Fact]
    public async Task OnlyWhatDiffers_IsWritten_AndAnUntouchedCopyChangesNothing()
    {
        await Given(("lib/a.js", "a"), ("lib/b.js", "b"), ("old/gone.js", "x"), ("data.bin", "d"));
        Assert.False(Apply().Any);

        var stamp = File.GetLastWriteTimeUtc(Path.Combine(Script, "lib", "b.js"));
        File.WriteAllText(Path.Combine(After, "lib", "a.js"), "a2");
        Directory.CreateDirectory(Path.Combine(After, "new", "deep"));
        File.WriteAllBytes(Path.Combine(After, "new", "deep", "c.bin"), [0, 255, 10, 13]);
        Directory.CreateDirectory(Path.Combine(After, "hollow"));
        Directory.Delete(Path.Combine(After, "old"), recursive: true);
        // A file where a folder was, and a folder where a file was.
        File.Delete(Path.Combine(After, "data.bin"));
        Directory.CreateDirectory(Path.Combine(After, "data.bin"));
        File.WriteAllText(Path.Combine(After, "data.bin", "inside.txt"), "i");

        var changes = Apply();

        Assert.Equal(["data.bin/inside.txt", "new/deep/c.bin"], changes.Added);
        Assert.Equal(["lib/a.js"], changes.Changed);
        Assert.Equal(["data.bin", "old/gone.js"], changes.Deleted);
        Assert.Empty(changes.LeftOut);
        Assert.Equal(["data.bin", "data.bin/inside.txt", "hollow", "lib", "lib/a.js", "lib/b.js", "new", "new/deep", "new/deep/c.bin", "main.js", "script.json"], Files());
        Assert.Equal("a2", _folders.Read(Key, "lib/a.js"));
        Assert.Equal([0, 255, 10, 13], File.ReadAllBytes(Path.Combine(Script, "new", "deep", "c.bin")));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(Script, "lib", "b.js")));
    }

    [Fact]
    public async Task WhatTheScriptsRulesRefuse_IsLeftOutAndNamed_AndTheRestLands()
    {
        await Given(("keep.js", "k"));
        File.WriteAllText(Path.Combine(After, "fine.js"), "ok");
        Directory.CreateDirectory(Path.Combine(After, ".git"));
        File.WriteAllText(Path.Combine(After, ".git", "config"), "[core]\n\thooksPath = /tmp/evil\n");
        Directory.CreateDirectory(Path.Combine(After, "lib", ".GIT"));
        File.WriteAllText(Path.Combine(After, "lib", ".GIT", "x"), "x");
        File.WriteAllBytes(Path.Combine(After, "huge.txt"), new byte[ScriptFolders.MaxFileBytes + 1]);
        // A link in the copy is never followed: what it points at stays where it is, and what it replaced is not deleted.
        var outside = Path.Combine(_dir, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "passwords.txt"), "secret");
        File.Delete(Path.Combine(After, "keep.js"));
        Directory.CreateDirectory(Path.Combine(After, "keep.js"));
        File.WriteAllText(Path.Combine(After, "keep.js", "passwords.txt"), "secret");
        var link = Path.Combine(After, "keep.js");
        ScriptChanges changes;
        PathLinks.SeenAsLink.Value = p => string.Equals(p, link, StringComparison.OrdinalIgnoreCase);
        try { changes = Apply(); }
        finally { PathLinks.SeenAsLink.Value = null; }

        Assert.Equal(["fine.js"], changes.Added);
        Assert.Empty(changes.Changed);
        Assert.Empty(changes.Deleted);
        Assert.Equal([".git", "keep.js", "lib/.GIT", "huge.txt"], changes.LeftOut.Select(x => x.Path));
        Assert.Contains("a link", changes.LeftOut[1].Why);
        Assert.Equal(["lib", "fine.js", "keep.js", "main.js", "script.json"], Files());
        Assert.Equal("k", _folders.Read(Key, "keep.js"));
        Assert.DoesNotContain("hooksPath", File.ReadAllText(Path.Combine(Script, ".git", "config")));
    }

    [Fact]
    public async Task ACopyWithMoreFilesThanIsRead_DeletesNothing_AndAScriptStillHoldsAtMostItsLimit()
    {
        await Given(("zz-last.js", "z"));
        for (var i = 0; i < ScriptWorkingCopy.MaxEntries + 10; i++) File.WriteAllText(Path.Combine(After, $"f{i:0000}.txt"), "x");
        File.Delete(Path.Combine(After, "zz-last.js"));

        var changes = Apply();

        Assert.Empty(changes.Deleted);
        Assert.Equal("z", _folders.Read(Key, "zz-last.js"));
        Assert.Equal(ScriptFolders.MaxFiles, _folders.Files(Key).Count(f => !f.Folder));
        Assert.Equal(ScriptFolders.MaxFiles - 3, changes.Added.Count);
        Assert.Contains(changes.LeftOut, x => x.Why.Contains("at most 500 files"));
        Assert.Contains("nothing was deleted", changes.LeftOut[0].Why);
        // The left-out files are named up to a point, then counted.
        Assert.Equal(ScriptWorkingCopy.MaxLeftOutNamed + 1, changes.LeftOut.Count);
        Assert.Matches(@"^and \d+ more were left out$", changes.LeftOut[^1].Why);
    }

    [Fact]
    public async Task PuttingTheFilesBack_MakesTheFolderExactlyTheCopy_AndKeepsTheVersions()
    {
        await Given(("lib/a.js", "a"));
        var saved = await _folders.SaveAsync(Key, new ScriptSaver("person", "dana"), Ct);
        _folders.CopyWorkingFiles(Key, Before);
        _folders.Write(Key, "lib/a.js", "changed");
        _folders.Write(Key, "added/later.js", "x");
        _folders.DeleteFile(Key, "main.js");

        _folders.PutBackWorkingFiles(Key, Before);

        Assert.Equal(["lib", "lib/a.js", "main.js", "script.json"], Files());
        Assert.Equal("a", _folders.Read(Key, "lib/a.js"));
        Assert.False(await _folders.HasUnsavedAsync(Key, Ct));
        Assert.Equal(saved, Assert.Single(await _folders.HistoryAsync(Key, 10, Ct)).Commit);
        Assert.Throws<ScriptProblem>(() => _folders.PutBackWorkingFiles(Key, Path.Combine(_dir, "missing")));

        // Deleting the script removes what was kept for its code concierge.
        var kept = Path.Combine(_folders.CodeFolderOf(Key), "undo");
        _folders.CopyWorkingFiles(Key, kept);
        _folders.Delete(Key);
        Assert.False(Directory.Exists(_folders.CodeFolderOf(Key)));
    }
}
