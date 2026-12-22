import type { ImportLink, LinkCandidate } from '../../src/shared/coreTypes';

// Entries of a team file and candidates on this computer, with the field names the core answers.
export const candidate = (over: Partial<LinkCandidate> = {}): LinkCandidate => ({
  id: 7, name: 'Billing EU', service: 'https://api.example.com/v1', account: 'ann@example.com', match: 'same', works: true, ...over,
});
export const importLink = (over: Partial<ImportLink> = {}): ImportLink => ({
  key: 'api:3', type: 'api', name: 'Billing', service: 'https://api.example.com/v1', account: 'ann@example.com',
  fields: [{ key: 'token', label: 'API token', secret: true }], scopes: ['read'], connection: 'Billing login',
  neededBy: ['the team', 'program build'], note: 'Get the key under Account > API', hidden: [], rules: [],
  state: 'suggested', candidates: [candidate()], suggestedId: 7, differs: null, ...over,
});
/** Same service, two accounts: nothing preselected. */
export const chooseLink = (over: Partial<ImportLink> = {}): ImportLink => importLink({
  key: 'mcp:1', type: 'mcp', name: 'Tickets', state: 'choose', suggestedId: null,
  candidates: [candidate({ id: 11, name: 'Tickets A', account: 'bob@example.com', match: 'otherAccount' }), candidate({ id: 12, name: 'Tickets B', account: null, match: 'unconfirmed', works: false })], ...over,
});
