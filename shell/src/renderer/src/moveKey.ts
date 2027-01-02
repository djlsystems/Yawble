import type {
  MoveFailedRow, MoveKeyRow, MovePairRow, MoveSendRow, MoveUncheckedRow, MoveWaitRow, TeamSummary,
} from '../../shared/coreTypes';
import { errorCode, errorText } from './api';
import { dueDateText } from './policyView';

/** How often the window asks the core which key codes wait for a comparison. */
export const MOVE_KEY_POLL_MS = 5000;
/** How long Same and Not the same stay off after the list of waiting codes changed. */
export const MOVE_KEY_ANSWER_LOCK_MS = 1000;

/** The code in 4 groups of 5, as the person compares it (an ID in 2 groups); the core always gets the code as it came. */
export function groupedCode(code: string): string {
  return code.replace(/\s+/g, '').replace(/(.{5})(?=.)/g, '$1 ');
}

/** The old computer's row: it names the new computer (`target`). */
export const isOldComputerRow = (r: MoveWaitRow): boolean => typeof r.target === 'string';
/** The new computer's row: it names the old computer (`source`). In a key code row it has no answer to give. */
export const isNewComputerRow = (r: MoveWaitRow): boolean => !isOldComputerRow(r) && typeof r.source === 'string';

export const isPairRow = (r: MoveWaitRow): r is MovePairRow => 'pair' in r && r.pair === true;
export const isSendRow = (r: MoveWaitRow): r is MoveSendRow => 'sendSecrets' in r && r.sendSecrets === true;
export const isUncheckedRow = (r: MoveWaitRow): r is MoveUncheckedRow => 'unchecked' in r && r.unchecked === true;
export const isFailedRow = (r: MoveWaitRow): r is MoveFailedRow => 'failed' in r && typeof r.failed === 'string';
/** The key code of a move without a check. */
export const isKeyRow = (r: MoveWaitRow): r is MoveKeyRow => 'code' in r && typeof r.code === 'string' && !isPairRow(r);
/** A row with a code that is answered here: a comparison on either computer, a key code on the old one. */
export const isCodeRow = (r: MoveWaitRow): r is MovePairRow | MoveKeyRow => isPairRow(r) || (isKeyRow(r) && isOldComputerRow(r));
/** A row with a question and no code. */
export const isQuestionRow = (r: MoveWaitRow): r is MoveSendRow | MoveUncheckedRow => isSendRow(r) || isUncheckedRow(r);
/** A row this window knows how to show; a later core may send others. */
export const isKnownRow = (r: MoveWaitRow): boolean => isPairRow(r) || isQuestionRow(r) || isFailedRow(r) || isKeyRow(r);

/** One waiting thing: another code for the same move is another one. */
export const rowKey = (r: MoveWaitRow): string =>
  `${r.moveId}|${isPairRow(r) || isKeyRow(r) ? r.code : isSendRow(r) ? 'send' : isUncheckedRow(r) ? 'unchecked' : 'failed'}`;

/** The other computer of the move, by the name the person knows it by. */
export const otherName = (r: MoveWaitRow): string => r.target ?? r.source ?? '';
/** What follows that name once in a notice, when the cloud calls the computer something else. */
export const cloudNameText = (r: { cloudName?: string }): string => (r.cloudName ? ` (the cloud now calls it ${r.cloudName})` : '');
/** An archived team's move whose new computer confirmed the package. */
export const moveChecked = (t: TeamSummary): boolean => t.movedChecked === true;
/** The package code to show for an archived team's move; none when its package was confirmed. */
export const moveCodeOf = (t: TeamSummary): string => (moveChecked(t) ? '' : t.movedCode ?? '');
/** A checked move whose new computer sent no receipt: the code is shown, with what to do. */
export const moveUnconfirmed = (t: TeamSummary): boolean => t.movedUnconfirmed === true && !!moveCodeOf(t);
export const noReceiptText = (newComputer: string): string =>
  `${newComputer} sent no receipt. If ${newComputer} says Package checked, that is enough; otherwise compare the codes.`;
/** The day two computers were compared, in the person's own format. */
export const comparedDay = (iso: string): string => dueDateText(iso);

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
export function answerRefusalText(e: unknown, question = false): string {
  switch (errorCode(e)) {
    case 'key_changed':
    case 'pair_changed': return 'The code changed while you compared. Nothing was confirmed. Show the new code and compare it again before you answer.';
    case 'not_found': return `This ${question ? 'question' : 'comparison'} has ended, so nothing was answered. If the move is still wanted, start it again from the cloud.`;
    case 'not_legal': return 'The secrets may already be on their way. Cancel the move.';
    case 'too_many_peers': return 'This computer already remembers 32 computers. Forget one in Cloud Link, then answer again.';
    case 'bad_request': return 'The answer could not be read by this computer. Try again; if it happens again, update Yawble.';
    case 'forbidden': return 'Only the window on this computer itself can answer this.';
    default: return errorText(e);
  }
}

/** Whether a refusal means the row is over (no new comparison will come with the same move id). */
export const refusalEndsRow = (e: unknown): boolean => errorCode(e) === 'not_found';
/** Whether a refusal means the code changed and the person must compare again. */
export const refusalChangedCode = (e: unknown): boolean => errorCode(e) === 'key_changed' || errorCode(e) === 'pair_changed';

/** Whether it is not known if the answer arrived: the call failed without a code (the connection closed), so the core refused nothing. */
export const answerFateUnknown = (e: unknown): boolean => errorCode(e) === null;

/** What key_changed says after an earlier answer that may have arrived: nothing about what was confirmed. */
export const CHANGED_AFTER_UNKNOWN_TEXT = 'The code changed while you compared. Show the new code and compare it again before you answer.';

/** A code that was on screen and went without an answer. */
export const endedSentence = (team: string): string => `The comparison for the team ${team} ended and nothing was confirmed.`;
/** A question that was on screen and went without an answer. */
export const questionEndedSentence = (team: string): string => `The question about the move of the team ${team} ended without an answer.`;

/** A row that went after an answer that may or may not have arrived. `label`: the button the person chose. */
export const unknownAnswerSentence = (team: string, label: string): string =>
  `The connection to Yawble's core was lost while you answered ${label} for the team ${team}. `
  + 'This window does not know whether the answer arrived. Look at the move in Yawble Cloud.';

/** What the person answered; the row is gone from the core's list once answered. */
export function answeredSentence(r: MoveKeyRow | MovePairRow, same: boolean): string {
  if (isPairRow(r)) {
    return same
      ? `You answered Same. Answer on ${otherName(r)} too.`
      : `You answered Not the same for the team ${r.team}. If you already chose Same on ${otherName(r)}, choose Forget there.`;
  }
  return same
    ? `You answered Same for the team ${r.team}. If that was a mistake, cancel the move in Yawble Cloud.`
    : `You answered Not the same for the team ${r.team}.`;
}

/** What the person answered to the send question. */
export const sendAnsweredSentence = (r: MoveSendRow, send: boolean): string => (send
  ? `You chose Send the secrets for the team ${r.team}. If that was a mistake, cancel the move in Yawble Cloud.`
  : `You chose Don't send for the team ${r.team}. The move ends and nothing was paused.`);

/** What the person answered about a move without a package check. */
export const uncheckedAnsweredSentence = (r: MoveUncheckedRow, allow: boolean): string => (allow
  ? `You chose Take it without the check for the team ${r.team}. Compare the package codes after the move.`
  : `You chose Stop the move for the team ${r.team}. Nothing is unpacked and the team stays on ${otherName(r)}.`);
