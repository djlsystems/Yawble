import type { NetworkAsk } from '../../shared/coreTypes';

/**
 * One item in Needs you: one member's waiting network asks from one card or deliverable (the core's `group`, e.g.
 * api.nuget.org and registry.npmjs.org asked for card 12), or, for an ask without a group, those that share a
 * registrable domain (the core's `domain`), e.g. crl3.digicert.com, ocsp.digicert.com and crl4.digicert.com. An ask with
 * neither is an item alone. Two cards' asks are never one item. Allow on the item answers every listed host
 * (network.answer with ids); the core refuses ids that are not one item.
 */
export interface NetworkAskGroup {
  key: string;
  /** The asks, oldest first; the first one is the item's own (its id is sent as id). */
  asks: NetworkAsk[];
  hosts: string[];
  /**
   * The domain allow offered for the item ("*.digicert.com"): the first of its asks that offers one, and only when every
   * ask of the item is under that one domain; null otherwise.
   */
  domainPattern: string | null;
  /** The card the item's asks came from (the core's `card`); null when not known. */
  card: string | number | null;
}

const keyOf = (a: NetworkAsk) => `${a.teamId}\u0000${a.member}\u0000${a.group ? `g:${a.group}` : `d:${a.domain || a.host}`}`;

/** Groups the waiting asks by team, member and card (or deliverable), else registrable domain, in the order each item's first ask came. */
export function groupAsks(asks: NetworkAsk[]): NetworkAskGroup[] {
  const groups = new Map<string, NetworkAskGroup>();
  for (const a of [...asks].sort((x, y) => x.id - y.id)) {
    const key = keyOf(a);
    let g = groups.get(key);
    if (!g) groups.set(key, (g = { key, asks: [], hosts: [], domainPattern: null, card: null }));
    g.asks.push(a);
    if (!g.hosts.includes(a.host)) g.hosts.push(a.host);
    g.card ??= typeof a.card === 'string' || typeof a.card === 'number' ? a.card : null;
  }
  for (const g of groups.values()) g.domainPattern = domainPatternOf(g.asks);
  return [...groups.values()];
}

/** The domain allow an item may offer: its asks' first one, only when they all share one registrable domain; else null. */
export function domainPatternOf(asks: NetworkAsk[]): string | null {
  const domain = asks[0]?.domain ?? null;
  if (asks.some((a) => (a.domain ?? null) !== domain)) return null;
  return asks.map((a) => a.domainPattern).find((p) => !!p) ?? null;
}

/** The item's hosts as one line: "api.nuget.org", or "crl3.digicert.com, ocsp.digicert.com, crl4.digicert.com (3 hosts)". */
export function hostsLabel(hosts: string[]): string {
  return hosts.length === 1 ? hosts[0] : `${hosts.join(', ')} (${hosts.length} hosts)`;
}
