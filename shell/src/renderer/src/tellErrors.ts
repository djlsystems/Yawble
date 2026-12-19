import { deliverableIdLabel } from '../../shared/deliverableLabel';
import type { Ident } from '../../shared/coreTypes';
import { errorCode, errorText } from './api';

/** The message for a refused bus.tellManager with a deliverableId (nothing was sent). */
export function tellErrorText(err: unknown, deliverable: Ident | number): string {
  switch (errorCode(err)) {
    case 'deliverable_not_open': return `${deliverableIdLabel(deliverable)} has ended, so nothing was sent. Choose "A new deliverable" to start a new one.`;
    case 'no_such_deliverable': return `${deliverableIdLabel(deliverable)} is not one of this team's deliverables, so nothing was sent.`;
    default: return errorText(err);
  }
}

/** The message for a refused bus.openPath. */
export function openPathErrorText(err: unknown, path: string): string {
  switch (errorCode(err)) {
    case 'bad_path': return `${path} cannot be opened: it is not a path inside the team's documents or repository folders.`;
    case 'not_found': return `${path} was not found: it may have been moved or deleted.`;
    case 'not_allowed': return `${path} is a program or script: opening it would run it, so Yawble does not open it.`;
    default: return errorText(err);
  }
}
