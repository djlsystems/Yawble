namespace Yawble.Core.Agents;

/// <summary>
/// One model as the order sees it. <see cref="Tier"/> is premium, general or budget (null or anything else: no tier);
/// <see cref="Blended"/> is the stored blended price (null: no price); <see cref="NotInCatalog"/> marks a model only the
/// person's CLI or settings named.
/// </summary>
public sealed record CatalogModel(string Agent, string AgentName, string Id, string? Tier = null, double? Blended = null, bool NotInCatalog = false);

/// <summary>
/// The one place that knows the order of models: agent ascending (by display name, case-insensitive, then agent id),
/// then tier (premium, general, budget, any other), then models not in the catalog (in the order given), then blended
/// price descending (no price last), then model id ascending. The desktop shell and the cloud keep a copy that passes
/// the same vector file.
/// </summary>
public static class CatalogOrder
{
    public const string Premium = "premium", General = "general", Budget = "budget";

    /// <summary>0 premium, 1 general, 2 budget, 3 no tier or an unknown one.</summary>
    public static int TierRank(string? tier) => (tier ?? "").Trim().ToLowerInvariant() switch
    {
        Premium => 0,
        General => 1,
        Budget => 2,
        _ => 3,
    };

    /// <summary>The label a picker or page shows for a tier: "Premium", "General", "Budget", else "Not in catalog".</summary>
    public static string TierLabel(string? tier) => TierRank(tier) switch
    {
        0 => "Premium",
        1 => "General",
        2 => "Budget",
        _ => "Not in catalog",
    };

    public static int Compare(CatalogModel a, CatalogModel b)
    {
        int c = string.Compare(a.AgentName, b.AgentName, StringComparison.OrdinalIgnoreCase);
        if (c != 0) return c;
        c = string.CompareOrdinal(a.Agent, b.Agent);
        if (c != 0) return c;
        c = Group(a).CompareTo(Group(b));
        if (c != 0) return c;
        if (a.NotInCatalog) return 0; // both are: the order they came in
        c = (b.Blended ?? double.NegativeInfinity).CompareTo(a.Blended ?? double.NegativeInfinity);
        if (c != 0) return c;
        return string.CompareOrdinal(a.Id, b.Id);
    }

    /// <summary>A stable sort in the canonical order.</summary>
    public static List<CatalogModel> Sort(IEnumerable<CatalogModel> models) =>
        models.Select((m, i) => (m, i)).OrderBy(x => x.m, Comparer<CatalogModel>.Create(Compare)).ThenBy(x => x.i).Select(x => x.m).ToList();

    private static int Group(CatalogModel m) => m.NotInCatalog ? 4 : TierRank(m.Tier);
}
