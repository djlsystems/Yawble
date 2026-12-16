/**
 * The one order models are shown in, the same as core's CatalogOrder and the cloud's (the shared catalog-order.json vectors pin
 * all three): agent by display name (ignoring letter case, then agent id), then tier premium, general, budget, any other last,
 * then blended price descending (no price last), then model id. A model not in the catalog goes after every catalog model of
 * its agent and keeps the order it was given. Nothing else in the renderer sorts a model list.
 */

/** One model as the order sees it; agentName null/absent = the agent id stands in, tier anything but premium/general/budget = no tier. */
export interface CatalogModel {
  agent: string;
  id: string;
  agentName?: string | null;
  tier?: string | null;
  blended?: number | null;
  notInCatalog?: boolean;
}

/** 0 premium, 1 general, 2 budget, 3 anything else. Letter case and outer spaces do not matter. */
export function tierRank(tier: string | null | undefined): number {
  switch ((tier ?? '').trim().toLowerCase()) {
    case 'premium': return 0;
    case 'general': return 1;
    case 'budget': return 2;
    default: return 3;
  }
}

/** The label a picker shows for a tier: Premium, General, Budget, and "Not in catalog" for the rest. */
export function tierLabel(tier: string | null | undefined): string {
  return ['Premium', 'General', 'Budget', 'Not in catalog'][tierRank(tier)];
}

const ordinal = (a: string, b: string): number => (a < b ? -1 : a > b ? 1 : 0);
const displayName = (m: CatalogModel): string => (m.agentName && m.agentName.trim() ? m.agentName : m.agent);
const hasPrice = (v: number | null | undefined): v is number => typeof v === 'number' && Number.isFinite(v);

/** The agents' order alone: display name ignoring letter case, then agent id. */
export function compareAgent(a: CatalogModel, b: CatalogModel): number {
  return ordinal(displayName(a).toUpperCase(), displayName(b).toUpperCase()) || ordinal(a.agent, b.agent);
}

/** Negative when a shows before b; 0 when the order leaves them as given (two models of one agent not in the catalog). */
export function compare(a: CatalogModel, b: CatalogModel): number {
  const agent = compareAgent(a, b);
  if (agent) return agent;
  const na = !!a.notInCatalog, nb = !!b.notInCatalog;
  if (na !== nb) return na ? 1 : -1;
  if (na) return 0;
  const tier = tierRank(a.tier) - tierRank(b.tier);
  if (tier) return tier;
  const pa = hasPrice(a.blended), pb = hasPrice(b.blended);
  if (pa !== pb) return pa ? -1 : 1;
  if (pa && pb && a.blended !== b.blended) return (b.blended as number) - (a.blended as number);
  return ordinal(a.id, b.id);
}

/** A new array in the canonical order; equal ones keep the order they came in. */
export function sort<T extends CatalogModel>(models: readonly T[]): T[] {
  return models.map((m, i) => ({ m, i })).sort((x, y) => compare(x.m, y.m) || x.i - y.i).map((x) => x.m);
}
