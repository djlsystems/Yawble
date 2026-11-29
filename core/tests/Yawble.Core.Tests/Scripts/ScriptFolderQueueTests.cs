using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Scripts;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// The folder fires that wait for a script's run to end are merged per trigger: a file is listed once, in first-seen order,
/// with the kind its fires add up to; the list is capped; and it reads back from its stored JSON.
/// </summary>
public class ScriptFolderQueueTests
{
    private static string[] Strings(JsonNode? node) => (node as JsonArray ?? []).Select(n => n!.GetValue<string>()).ToArray();

    // ------------------------------------------------------------------ the merge

    [Fact]
    public void Merge_ListsAFileOnce_InFirstSeenOrder_PerTrigger()
    {
        var q = ScriptFolderQueue.Merge([], "trigger:1", ScriptPayloads.FolderChange("C:/in", ["a.pdf", "b.pdf"], [], []));
        q = ScriptFolderQueue.Merge(q, "trigger:2", ScriptPayloads.FolderChange("C:/other", ["x.pdf"], [], []));
        q = ScriptFolderQueue.Merge(q, "trigger:1", ScriptPayloads.FolderChange("C:/in", ["c.pdf"], ["r.pdf"], ["m.pdf"]));
        q = ScriptFolderQueue.Merge(q, "trigger:1", ScriptPayloads.FolderChange("C:/in", ["b.pdf"], [], ["r.pdf"]));

        q = ScriptFolderQueue.FromJson(ScriptFolderQueue.ToJson(q)); // as stored
        Assert.Equal(["trigger:1", "trigger:2"], q.Select(e => e.Source));
        Assert.Equal([("a.pdf", "added"), ("b.pdf", "added"), ("c.pdf", "added"), ("r.pdf", "changed"), ("m.pdf", "changed")], q[0].Files);
        var p = q[0].Payload();
        Assert.Equal("C:/in", p["root"]!.GetValue<string>());
        Assert.Equal(["a.pdf", "b.pdf", "c.pdf"], Strings(p["added"]));
        Assert.Empty(Strings(p["removed"]));
        Assert.Equal(["r.pdf", "m.pdf"], Strings(p["changed"]));
        Assert.Equal(1L, q[0].TriggerId);
        Assert.Empty(ScriptFolderQueue.FromJson("not json"));
    }

    [Fact]
    public void Merge_KeepsANewFileAdded_DropsOneAddedThenRemoved_AndOtherwiseTakesTheLaterKind()
    {
        var q = ScriptFolderQueue.Merge([], "trigger:1",
            ScriptPayloads.FolderChange("C:/in", ["new.jpg", "gone.jpg"], ["back.jpg", "twice.jpg"], ["edit.jpg", "del.jpg", "again.jpg"]));
        q = ScriptFolderQueue.Merge(q, "trigger:1",
            ScriptPayloads.FolderChange("C:/in", ["back.jpg", "again.jpg"], ["gone.jpg", "del.jpg", "twice.jpg"], ["new.jpg", "edit.jpg"]));

        Assert.Equal(
        [
            ("new.jpg", "added"),     // added, then changed (it finished writing): still added
            ("back.jpg", "changed"),  // removed, then added: a run knew it, so changed
            ("twice.jpg", "removed"),
            ("edit.jpg", "changed"),
            ("del.jpg", "removed"),   // changed, then removed: removed
            ("again.jpg", "changed"), // changed, then added: a run knew it, so changed
        ], q[0].Files); // gone.jpg: added, then removed, so no run ever sees it
        q = ScriptFolderQueue.Merge(q, "trigger:1", ScriptPayloads.FolderChange("C:/in", ["gone.jpg"], [], []));
        Assert.Equal(("gone.jpg", "added"), q[0].Files[^1]); // added once more: a new file at the end
    }

    private static string[] Paths(string prefix, int from, int count) => Enumerable.Range(from, count).Select(i => $"{prefix}{i}.jpg").ToArray();

    [Fact]
    public void Merge_PastTheCap_KeepsTheCap_CountsTheRest_AndWarnsOnce()
    {
        var warnings = new List<string>();
        var cap = ScriptFolderQueue.MaxFilesPerTrigger;
        var q = ScriptFolderQueue.Merge([], "trigger:1", ScriptPayloads.FolderChange("C:/in", Paths("p", 0, cap + 5), [], []), warnings.Add);
        Assert.Equal(cap, q[0].Files.Count);
        Assert.Equal(5, q[0].Dropped);
        var warning = Assert.Single(warnings);
        Assert.Contains("trigger:1", warning);
        Assert.Contains($"{cap} files: 5 more file(s) dropped", warning);

        // Full: a change to a kept file still lands, a removal makes room for one more, further new files are only counted.
        q = ScriptFolderQueue.Merge(q, "trigger:1", ScriptPayloads.FolderChange("C:/in", [], ["p1.jpg"], ["p2.jpg"]), warnings.Add);
        Assert.Equal(cap - 1, q[0].Files.Count); // p1.jpg added, then removed: it left the fire
        Assert.Equal(("p2.jpg", "added"), q[0].Files[1]);
        q = ScriptFolderQueue.Merge(q, "trigger:1", ScriptPayloads.FolderChange("C:/in", Paths("late", 0, 3), [], []), warnings.Add);
        Assert.Single(warnings);
        Assert.Equal(cap, q[0].Files.Count); // late0.jpg took the free place
        Assert.Equal(7, q[0].Dropped);
        Assert.DoesNotContain(q[0].Files, f => f.Path == "p1.jpg");
        Assert.Equal(("late0.jpg", "added"), q[0].Files[^1]);

        q = ScriptFolderQueue.FromJson(ScriptFolderQueue.ToJson(q)); // as stored: the count is kept
        Assert.Equal(7, q[0].Dropped);
    }

    [Fact]
    public void Merge_OfManyPaths_StaysCorrect()
    {
        var q = ScriptFolderQueue.Merge([], "trigger:1", ScriptPayloads.FolderChange("C:/in", Paths("f", 0, 6000), [], Paths("old", 0, 2000)));
        q = ScriptFolderQueue.Merge(q, "trigger:2", ScriptPayloads.FolderChange("C:/other", Paths("f", 0, 10), [], []));
        // Later: every other new file finished writing (changed), the first thousand were removed again, the old ones were removed.
        q = ScriptFolderQueue.Merge(q, "trigger:1", ScriptPayloads.FolderChange("C:/in", Paths("f", 6000, 1000),
            [.. Paths("f", 0, 1000), .. Paths("old", 0, 2000)], Enumerable.Range(0, 2500).Select(i => $"f{1000 + i * 2}.jpg").ToArray()));

        var files = q[0].Files;
        Assert.Equal(5000 + 2000 + 1000, files.Count);
        Assert.Equal(files.Count, files.Select(f => f.Path).Distinct().Count());
        Assert.Equal(Paths("f", 1000, 5000).Concat(Paths("old", 0, 2000)).Concat(Paths("f", 6000, 1000)), files.Select(f => f.Path)); // first-seen order
        Assert.All(files.Where(f => f.Path.StartsWith('f')), f => Assert.Equal("added", f.Kind));
        Assert.All(files.Where(f => f.Path.StartsWith("old", StringComparison.Ordinal)), f => Assert.Equal("removed", f.Kind));
        Assert.Equal(10, q[1].Files.Count);
        Assert.Equal(0, q[0].Dropped);
    }
}
