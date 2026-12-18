import { describe, expect, it } from 'vitest';
import { openPathErrorText, tellErrorText } from '../../src/renderer/src/tellErrors';

const coded = (code: string, message = 'refused') => Object.assign(new Error(message), { code });

describe('tell and open-path refusal texts', () => {
  it('names each refusal of a tell into a deliverable', () => {
    expect(tellErrorText(coded('deliverable_not_open'), 'ENG-D7')).toContain('#ENG-D7 has ended');
    expect(tellErrorText(coded('no_such_deliverable'), 7)).toContain('not one of this team');
    expect(tellErrorText(coded('other', 'boom'), 7)).toBe('boom');
  });

  it('names each refusal of opening a path, and reads the code from the desktop error text', () => {
    expect(openPathErrorText(coded('bad_path'), 'x.md')).toContain('not a path inside');
    expect(openPathErrorText(coded('not_found'), 'x.md')).toContain('x.md was not found');
    expect(openPathErrorText(coded('not_allowed'), 'x.exe')).toContain('would run it');
    expect(openPathErrorText(new Error("Error invoking remote method 'core': CoreRpcError[not_found]: gone"), 'x.md')).toContain('was not found');
    expect(openPathErrorText(coded('x', 'plain'), 'x.md')).toBe('plain');
  });
});
