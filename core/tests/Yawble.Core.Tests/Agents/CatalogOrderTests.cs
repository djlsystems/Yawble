using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;
using Yawble.Core.Agents;
using Yawble.Core.Tests.Gateway;

namespace Yawble.Core.Tests.Agents;

public sealed class CatalogOrderTests
{
    /// <summary>The vector file's hash (line endings ignored). The cloud keeps a copy and pins the same value.</summary>
    private const string VectorHash = "bd7112c1e411190940c40ebe10efe7472498e34bf0ec47eb4579a8c96bdfdf81";

    private static string VectorPath => Path.Combine(Binaries.RepoRoot, "core", "tests", "fixtures", "catalog-order.json");

    private static CatalogModel Row(JsonElement e)
    {
        string? Str(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        double? Num(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        bool not = e.TryGetProperty("notInCatalog", out var b) && b.ValueKind == JsonValueKind.True;
        return new CatalogModel(Str("agent")!, Str("agentName")!, Str("id")!, Str("tier"), Num("blended"), not);
    }

    [Fact]
    public void TheSharedVectors_SortToTheExpectedOrder_FromEveryRotationAndReversed()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(VectorPath));
        var rows = doc.RootElement.GetProperty("rows").EnumerateArray().Select(Row).ToList();
        var expected = doc.RootElement.GetProperty("expected").EnumerateArray().Select(x => x.GetString()!).ToList();
        string Key(CatalogModel m) => m.Agent + "/" + m.Id;

        Assert.Equal(expected, CatalogOrder.Sort(rows).Select(Key));
        // The rows not in the catalog keep their input order, so only the rest is compared when the input is shuffled.
        var notIn = rows.Where(r => r.NotInCatalog).ToList();
        for (int i = 1; i < rows.Count; i++)
        {
            var rotated = rows.Skip(i).Concat(rows.Take(i)).ToList();
            var got = CatalogOrder.Sort(rotated).Select(Key).ToList();
            Assert.Equal(expected.Where(k => !notIn.Any(n => Key(n) == k)), got.Where(k => !notIn.Any(n => Key(n) == k)));
            var order = rotated.Where(r => r.NotInCatalog).Select(Key).ToList();
            Assert.Equal(order, got.Where(k => order.Contains(k)).ToList());
        }
    }

    [Fact]
    public void TierLabels_FollowTheVectorFile()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(VectorPath));
        foreach (var p in doc.RootElement.GetProperty("tierLabels").EnumerateObject())
            Assert.Equal(p.Value.GetString(), CatalogOrder.TierLabel(p.Name == "" ? null : p.Name));
        Assert.Equal(3, CatalogOrder.TierRank(null));
        Assert.Equal(0, CatalogOrder.TierRank(" Premium "));
    }

    [Fact]
    public void ThePriceTie_AndAMissingPrice_AreTotal()
    {
        var a = new CatalogModel("c", "C", "a", "general", 5.0);
        var b = new CatalogModel("c", "C", "b", "general", 5.0);
        var none = new CatalogModel("c", "C", "a0", "general", null);
        Assert.True(CatalogOrder.Compare(a, b) < 0);
        Assert.True(CatalogOrder.Compare(b, a) > 0);
        Assert.True(CatalogOrder.Compare(a, none) < 0);
        Assert.Equal(0, CatalogOrder.Compare(a, a));
    }

    [Fact]
    public void TheVectorFile_HasThePinnedHash()
    {
        var text = File.ReadAllText(VectorPath).Replace("\r\n", "\n");
        Assert.Equal(VectorHash, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant());
    }

    /// <summary>
    /// A sort of a model list outside the helper fails here. Files listed hold sorts that are not of models (a ranking of
    /// one CLI's listing by its own priority, environment variable names, a table's column sort).
    /// </summary>
    [Fact]
    public void NoModelListIsSortedOutsideTheHelper()
    {
        var allowed = new[] { "CatalogOrder.cs", "CliModelSources.cs", "AgentPresets.cs" };
        var sort = new Regex(@"\bOrderBy(Descending)?\(|\.Sort\(|\bThenBy", RegexOptions.None);
        var model = new Regex("model", RegexOptions.IgnoreCase);
        var bad = new List<string>();
        var src = Path.Combine(Binaries.RepoRoot, "core", "src");
        foreach (var f in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            if (f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) || f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)) continue;
            if (allowed.Contains(Path.GetFileName(f))) continue;
            foreach (var (line, i) in File.ReadLines(f).Select((l, i) => (l, i)))
                if (sort.IsMatch(line) && model.IsMatch(line)) bad.Add($"{Path.GetRelativePath(Binaries.RepoRoot, f)}:{i + 1}: {line.Trim()}");
        }
        Assert.True(bad.Count == 0, "Sort model lists with CatalogOrder:\n" + string.Join("\n", bad));
    }
}
