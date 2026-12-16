namespace Yawble.Core.Agents;

/// <summary>
/// One model as the order sees it. <see cref="AgentName"/> is the agent's display name (null: the agent id stands in for it);
/// <see cref="Tier"/> is premium, general or budget (anything else or null counts as no tier); <see cref="Blended"/> is the
/// stored blended price (null or not finite: no price); <see cref="NotInCatalog"/> marks a model only a CLI or the person's
/// settings named.
/// </summary>
public sealed record CatalogModel(
    string Agent,
    string Id,
    string? AgentName = null,
    string? Tier = null,
    double? Blended = null,
    bool NotInCatalog = false);

/// <summary>
/// The one place that knows the order models are shown in (the shell's catalogOrder.ts and the cloud's CatalogOrder agree with it,
/// pinned by the shared catalog-order.json vectors): agent by display name (ignoring case, then agent id ordinal), then tier
/// premium, general, budget, any other last, then blended price descending (no price last), then model id ordinal. A model not
/// in the catalog goes after every catalog model of its agent and keeps the order it was given.
/// </summary>
public static class CatalogOrder
{
    public const string Premium = "premium", General = "general", Budget = "budget";

    /// <summary>0 premium, 1 general, 2 budget, 3 anything else (no tier, an unknown tier). Letter case and outer spaces do not matter.</summary>
    public static int TierRank(string? tier) => (tier ?? "").Trim().ToLowerInvariant() switch
    {
        Premium => 0,
        General => 1,
        Budget => 2,
        _ => 3,
    };

    /// <summary>The label a picker or page shows for a tier: Premium, General, Budget, and "Not in catalog" for the rest.</summary>
    public static string TierLabel(string? tier) => TierRank(tier) switch
    {
        0 => "Premium",
        1 => "General",
        2 => "Budget",
        _ => "Not in catalog",
    };

    /// <summary>Negative when <paramref name="a"/> shows before <paramref name="b"/>, 0 when the order leaves them as given (two models not in the catalog of one agent).</summary>
    public static int Compare(CatalogModel a, CatalogModel b)
    {
        int c = CompareAgent(a, b);
        if (c != 0) return c;
        if (a.NotInCatalog != b.NotInCatalog) return a.NotInCatalog ? 1 : -1;
        if (a.NotInCatalog) return 0;
        c = TierRank(a.Tier).CompareTo(TierRank(b.Tier));
        if (c != 0) return c;
        bool pa = HasPrice(a.Blended), pb = HasPrice(b.Blended);
        if (pa != pb) return pa ? -1 : 1;
        if (pa)
        {
            c = b.Blended!.Value.CompareTo(a.Blended!.Value);
            if (c != 0) return c;
        }
        return string.CompareOrdinal(a.Id, b.Id);
    }

    /// <summary>The agents' order alone (for a list of agents): display name ignoring case, then agent id ordinal.</summary>
    public static int CompareAgent(CatalogModel a, CatalogModel b)
    {
        int c = string.Compare(DisplayName(a), DisplayName(b), StringComparison.OrdinalIgnoreCase);
        return c != 0 ? c : string.CompareOrdinal(a.Agent, b.Agent);
    }

    /// <summary>The models in the canonical order; equal ones keep the order they came in.</summary>
    public static List<CatalogModel> Sort(IEnumerable<CatalogModel> models) =>
        models.Select((m, i) => (m, i))
            .OrderBy(x => x.m, Comparer<CatalogModel>.Create(Compare))
            .ThenBy(x => x.i)
            .Select(x => x.m)
            .ToList();

    private static string DisplayName(CatalogModel m) => string.IsNullOrWhiteSpace(m.AgentName) ? m.Agent : m.AgentName;

    private static bool HasPrice(double? v) => v is { } d && double.IsFinite(d);
}
