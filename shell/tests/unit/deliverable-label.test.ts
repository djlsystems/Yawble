import { describe, expect, it } from 'vitest';
import { deliverableIdLabel, deliverableSearchTerms } from '../../src/shared/deliverableLabel';
import { deliverableLabel, deliverableNodeLabel } from '../../src/renderer/src/monitor/deliverables';
import { tellErrorText } from '../../src/renderer/src/tellErrors';
import { expiryWarningText } from '../../src/renderer/src/deliverableExpiry';
import { matchesText } from '../../src/renderer/src/deliverables/page';
import type { DeliverableRow } from '../../src/shared/coreTypes';

describe('deliverableIdLabel', () => {
  it('prints an identifier as given, with no "#"', () => {
    expect(deliverableIdLabel('ENG-D12')).toBe('ENG-D12');
  });
  it('prints an old integer id, as a number or as digits, with "#"', () => {
    expect(deliverableIdLabel(12)).toBe('#12');
    expect(deliverableIdLabel('12')).toBe('#12');
  });
  it('prints nothing for an empty, null or undefined id', () => {
    expect(deliverableIdLabel('')).toBe('');
    expect(deliverableIdLabel('  ')).toBe('');
    expect(deliverableIdLabel(null)).toBe('');
    expect(deliverableIdLabel(undefined)).toBe('');
  });
  it('searches an identifier by itself and an integer by "#12" and "12"', () => {
    expect(deliverableSearchTerms('ENG-D12')).toEqual(['ENG-D12']);
    expect(deliverableSearchTerms(12)).toEqual(['#12', '12']);
    expect(deliverableSearchTerms(null)).toEqual([]);
  });
});

describe('modules that print a deliverable id', () => {
  it('the wall labels', () => {
    expect(deliverableLabel({ id: 'ENG-D12', title: 'Add a README' } as never)).toBe('ENG-D12 Add a README');
    expect(deliverableLabel({ id: 12 as never, title: 'Add a README' })).toBe('#12 Add a README');
    expect(deliverableNodeLabel({ id: 'ENG-D12', title: 'x' } as never)).toBe('ENG-D12 x');
    expect(deliverableNodeLabel({ id: 12 as never, title: 'x' })).toBe('#12 x');
  });
  it('the tell errors', () => {
    expect(tellErrorText({ code: 'no_such_deliverable' }, 'ENG-D12')).toBe("ENG-D12 is not one of this team's deliverables, so nothing was sent.");
    expect(tellErrorText({ code: 'no_such_deliverable' }, 12 as never)).toBe("#12 is not one of this team's deliverables, so nothing was sent.");
  });
  it('the expiry warning', () => {
    expect(expiryWarningText({ id: 'ENG-D4', question: null })).toBe('ENG-D4 will expire tomorrow; it waits on your answer');
    expect(expiryWarningText({ id: 4 as never, question: null })).toBe('#4 will expire tomorrow; it waits on your answer');
  });
  it('the deliverables search matches both forms', () => {
    const row = (id: unknown) => ({ id, title: 't', team: 'T', members: [] }) as unknown as DeliverableRow;
    expect(matchesText(row('ENG-D12'), 'eng-d12')).toBe(true);
    expect(matchesText(row(12), '#12')).toBe(true);
    expect(matchesText(row(12), '12')).toBe(true);
    expect(matchesText(row('ENG-D12'), '#ENG-D12')).toBe(false);
  });
});
