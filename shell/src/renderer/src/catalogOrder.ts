/** One model as the order sees it (the same shape as core's CatalogModel). */
export interface CatalogModel {
  agent: string;
  agentName: string;
  id: string;
  tier?: string | null;
  blended?: number | null;
  notInCatalog?: boolean;
}

/** 0 premium, 1 general, 2 budget, 3 no tier or an unknown one. */
export function tierRank(tier: string | null | undefined): number {
  switch ((tier ?? '').trim().toLowerCase()) {
    case 'premium': return 0;
    case 'general': return 1;
    case 'budget': return 2;
    default: return 3;
  }
}

/** The label a picker shows for a tier: Premium, General, Budget, else "Not in catalog". */
export function tierLabel(tier: string | null | undefined): string {
  return ['Premium', 'General', 'Budget', 'Not in catalog'][tierRank(tier)];
}

const ord = (a: string, b: string): number => (a < b ? -1 : a > b ? 1 : 0);

function group(m: CatalogModel): number {
  return m.notInCatalog ? 4 : tierRank(m.tier);
}

/**
 * The one order of models, the same as core's CatalogOrder: agent (display name, case-insensitive, then agent id), tier
 * (premium, general, budget, other), models not in the catalog (in the order given), blended price descending (no price
 * last), model id ascending.
 */
export function compareModels(a: CatalogModel, b: CatalogModel): number {
  const an = a.agentName.toLowerCase();
  const bn = b.agentName.toLowerCase();
  let c = ord(an, bn) || ord(a.agent, b.agent) || group(a) - group(b);
  if (c) return c;
  if (a.notInCatalog) return 0;
  c = (b.blended ?? -Infinity) === (a.blended ?? -Infinity) ? 0 : (b.blended ?? -Infinity) < (a.blended ?? -Infinity) ? -1 : 1;
  return c || ord(a.id, b.id);
}

/** A stable sort in the canonical order; the input is not changed. */
export function sortModels<T extends CatalogModel>(models: readonly T[]): T[] {
  return models.map((m, i) => ({ m, i })).sort((x, y) => compareModels(x.m, y.m) || x.i - y.i).map((x) => x.m);
}
