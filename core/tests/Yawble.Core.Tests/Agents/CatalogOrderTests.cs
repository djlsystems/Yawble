using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yawble.Core.Agents;
using Yawble.Core.Tests.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// The canonical model order, on the vectors the shell and the cloud read too (core/tests/fixtures/catalog-order.json), and the
/// guard that nothing else sorts a model list.
/// </summary>
public sealed class CatalogOrderTests
{
    /// <summary>SHA-256 of the vector file with line ends as \n. The cloud's test pins the same value, so its copy cannot drift.</summary>
    public const string VectorsSha256 = "1c12edfd28bae4b146a6d4f863657521b71a53eac8d3f836e9b268ed8b2a4eff";

    private static string VectorsPath => Path.Combine(Binaries.RepoRoot, "core", "tests", "fixtures", "catalog-order.json");

    private static JsonElement Vectors() => JsonDocument.Parse(File.ReadAllText(VectorsPath)).RootElement;

    private static CatalogModel Row(JsonElement r) => new(
        r.GetProperty("agent").GetString()!,
        r.GetProperty("id").GetString()!,
        r.TryGetProperty("agentName", out var an) ? an.GetString() : null,
        r.TryGetProperty("tier", out var t) ? t.GetString() : null,
        r.TryGetProperty("blended", out var b) && b.ValueKind == JsonValueKind.Number ? b.GetDouble() : null,
        r.TryGetProperty("notInCatalog", out var n) && n.GetBoolean());

    public static IEnumerable<object[]> CaseNames() =>
        Vectors().GetProperty("cases").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    [Fact]
    public void TheVectorFile_IsTheOneTheCloudPins()
    {
        var text = File.ReadAllText(VectorsPath).Replace("\r\n", "\n");
        Assert.Equal(VectorsSha256, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant());
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Sort_GivesTheExpectedOrder_OnEveryVectorCase(string name)
    {
        var c = Vectors().GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);
        var rows = c.GetProperty("rows").EnumerateArray().Select(Row).ToList();
        var expected = c.GetProperty("expected").EnumerateArray().Select(e => e.GetString()!).ToList();

        Assert.Equal(expected, CatalogOrder.Sort(rows).Select(m => $"{m.Agent}/{m.Id}"));
        // The result does not depend on the order the rows arrive in, except among rows not in the catalog (they keep it).
        var reversed = rows.AsEnumerable().Reverse().ToList();
        var again = CatalogOrder.Sort(reversed).Select(m => $"{m.Agent}/{m.Id}").ToList();
        var notIn = rows.Where(r => r.NotInCatalog).Select(r => $"{r.Agent}/{r.Id}").ToHashSet();
        Assert.Equal(expected.Where(e => !notIn.Contains(e)), again.Where(e => !notIn.Contains(e)));
    }

    [Fact]
    public void TierRankAndLabel_FollowTheVectors()
    {
        foreach (var t in Vectors().GetProperty("tiers").EnumerateArray())
        {
            var tier = t.GetProperty("tier").GetString();
            Assert.Equal(t.GetProperty("rank").GetInt32(), CatalogOrder.TierRank(tier));
            Assert.Equal(t.GetProperty("label").GetString(), CatalogOrder.TierLabel(tier));
        }
    }

    [Fact]
    public void Compare_IsZeroOnlyForTwoModelsNotInTheCatalogOfOneAgent()
    {
        var a = new CatalogModel("x", "one", NotInCatalog: true);
        var b = new CatalogModel("x", "two", NotInCatalog: true);
        Assert.Equal(0, CatalogOrder.Compare(a, b));
        Assert.NotEqual(0, CatalogOrder.Compare(new CatalogModel("x", "one", Tier: "budget"), new CatalogModel("x", "two", Tier: "budget")));
        Assert.NotEqual(0, CatalogOrder.Compare(a, a with { Agent = "y" }));
    }

    [Fact]
    public void ANonFinitePrice_CountsAsNoPrice()
    {
        var list = CatalogOrder.Sort([
            new CatalogModel("x", "nan", Tier: "general", Blended: double.NaN),
            new CatalogModel("x", "ok", Tier: "general", Blended: 1)]);
        Assert.Equal(["ok", "nan"], list.Select(m => m.Id));
    }

    /// <summary>
    /// Guard: one sort helper. A line in core/src that sorts and speaks of a model must be one of the sites below
    /// (each sorts something that is not a list of models shown to the person), so a new model sort fails here
    /// and goes through CatalogOrder instead.
    /// </summary>
    [Fact]
    public void NoCodeOutsideCatalogOrder_SortsAModelList()
    {
        var allowed = new[] { "Sandboxing/AgentPresets.cs" }; // sorts environment variable names for a model's launch
        var src = Path.Combine(Binaries.RepoRoot, "core", "src");
        var sorts = new System.Text.RegularExpressions.Regex(@"\b(OrderBy|OrderByDescending|ThenBy|ThenByDescending|Sort)\s*\(|\.Order\(\)", System.Text.RegularExpressions.RegexOptions.None);
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, file).Replace('\\', '/');
            if (rel.Contains("/obj/") || rel.Contains("/bin/") || rel.EndsWith("Agents/CatalogOrder.cs", StringComparison.Ordinal)) continue;
            if (allowed.Any(a => rel.EndsWith(a, StringComparison.Ordinal))) continue;
            var lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
                // PolicyView.Describe sorts the allowed list's agent ids (the dictionary keys); "models" is only the loop variable on that line.
                if (rel.EndsWith("Link/PolicyView.cs", StringComparison.Ordinal) && lines[i].Contains("a.OrderBy(k => k.Key, StringComparer.Ordinal)", StringComparison.Ordinal)) continue;
                else if (sorts.IsMatch(lines[i]) && lines[i].Contains("model", StringComparison.OrdinalIgnoreCase))
                    found.Add($"{rel}:{i + 1} {lines[i].Trim()}");
        }
        Assert.True(found.Count == 0, "Sort models with CatalogOrder, not here:\n" + string.Join("\n", found));
    }
}
