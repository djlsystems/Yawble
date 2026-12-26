import type { MoveKeyRow } from '../../shared/coreTypes';
import { errorCode, errorText } from './api';

/** How often the window asks the core which key codes wait for a comparison. */
export const MOVE_KEY_POLL_MS = 5000;
/** How long Same and Not the same stay off after the list of waiting codes changed. */
export const MOVE_KEY_ANSWER_LOCK_MS = 1000;

/** The code in 4 groups of 5, as the person compares it; the core always gets the code as it came. */
export function groupedCode(code: string): string {
  return code.replace(/\s+/g, '').replace(/(.{5})(?=.)/g, '$1 ');
}

/** The old computer's row: it names the new computer (`target`). */
export const isOldComputerRow = (r: MoveKeyRow): boolean => typeof r.target === 'string';
/** The new computer's row: it names the old computer (`source`) and has no answer to give. */
export const isNewComputerRow = (r: MoveKeyRow): boolean => !isOldComputerRow(r) && typeof r.source === 'string';

/** The sentence the old computer's window always carries. */
export function fixedSentence(newComputer: string): string {
  return `If ${newComputer} shows no code for this move, or another code, choose Not the same.`;
}

/** Which kind of move the code is for, as the person confirms it with the code; empty when the core did not say. */
export function kindSentence(r: MoveKeyRow): string {
  if (typeof r.creates !== 'boolean') return '';
  const where = isOldComputerRow(r) ? `on ${r.target}` : 'here';
  const window = isOldComputerRow(r) ? `${r.target}'s window` : 'this computer\'s window';
  return r.creates
    ? `This move makes the team's Connections and integrations ${where}: secrets go into the ones it makes.`
    : `This move creates nothing ${where}: secrets go only into Connections of the same name that you confirmed at ${window}; the others are listed in the Ready list ${isOldComputerRow(r) ? 'there' : 'here'}, to set again.`;
}

/** What each refusal of an answer says, in plain words. Other errors say what the core said. */
export function answerRefusalText(e: unknown): string {
  switch (errorCode(e)) {
    case 'key_changed': return 'The code changed while you compared. Nothing was confirmed. Show the new code and compare it again before you answer.';
    case 'not_found': return 'This comparison has ended, so nothing was answered. If the move is still wanted, start it again from the cloud.';
    case 'not_legal': return 'The secrets may already be on their way. Cancel the move.';
    case 'bad_request': return 'The answer could not be read by this computer. Try again; if it happens again, update Yawble.';
    case 'forbidden': return 'Only the window on this computer itself can answer this.';
    default: return errorText(e);
  }
}

/** Whether a refusal means the row is over (no new comparison will come with the same move id). */
export const refusalEndsRow = (e: unknown): boolean => errorCode(e) === 'not_found';
/** Whether a refusal means the code changed and the person must compare again. */
export const refusalChangedCode = (e: unknown): boolean => errorCode(e) === 'key_changed';

/** Whether it is not known if the answer arrived: the call failed without a code (the connection closed), so the core refused nothing. */
export const answerFateUnknown = (e: unknown): boolean => errorCode(e) === null;

/** What key_changed says after an earlier answer that may have arrived: nothing about what was confirmed. */
export const CHANGED_AFTER_UNKNOWN_TEXT = 'The code changed while you compared. Show the new code and compare it again before you answer.';

/** A code that was on screen and went without an answer. */
export const endedSentence = (team: string): string => `The comparison for the team ${team} ended and nothing was confirmed.`;

/** A code that went after an answer that may or may not have arrived. */
export const unknownAnswerSentence = (team: string, same: boolean): string =>
  `The connection to Yawble's core was lost while you answered ${same ? 'Same' : 'Not the same'} for the team ${team}. `
  + 'This window does not know whether the answer arrived. Look at the move in Yawble Cloud.';

/** What the person answered; the row is gone from the core's list once answered. */
export function answeredSentence(team: string, same: boolean): string {
  return same
    ? `You answered Same for the team ${team}. If that was a mistake, cancel the move in Yawble Cloud.`
    : `You answered Not the same for the team ${team}.`;
}
