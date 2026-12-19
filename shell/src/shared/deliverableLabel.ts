/** How a deliverable id reads on screen: an identifier ("ENG-D12") as given, an old integer id (12 or "12") as "#12". */
export function deliverableIdLabel(id: string | number | null | undefined): string {
  if (id === null || id === undefined) return '';
  const s = String(id).trim();
  if (s === '') return '';
  return /^\d+$/.test(s) ? `#${s}` : s;
}

/** The search text a deliverable id answers to: the label, the bare id, and the "#" form when it is an old integer. */
export function deliverableSearchTerms(id: string | number | null | undefined): string[] {
  const s = id === null || id === undefined ? '' : String(id).trim();
  if (s === '') return [];
  return /^\d+$/.test(s) ? [`#${s}`, s] : [s];
}

