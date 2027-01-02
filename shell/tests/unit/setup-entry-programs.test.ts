// @vitest-environment happy-dom
// "Set up" for a command-line tool and an MCP server: what step 2 shows of a program, and the steps that start it only
// after "Approve and run". A scripted fake core, in the Ready box.
import { describe, expect, it } from 'vitest';
import { asConfirmed, confirmable, serviceFields } from '../../src/renderer/src/setupEntry';
import type { ImportLink, LinkSetup } from '../../src/shared/coreTypes';
import { importLink } from './link-fixtures';

const setup = (over: Partial<LinkSetup>): LinkSetup => ({
  connectionKind: null, address: null, command: null, args: [], imap: null, smtp: null, provider: null,
  docsUrl: null, authType: null, authName: null, uses: null, hidden: [], blocked: null, ...over,
});
const missing = (over: Partial<ImportLink>): ImportLink => importLink({
  key: 'mcp:1', type: 'mcp', name: 'tickets', service: '', account: null, connection: null,
  fields: [], note: '', state: 'missing', candidates: [], suggestedId: null, ...over,
});

describe('step 2 of a program', () => {
  it('shows the program and each argument on its own line; one that takes none can be confirmed', () => {
    const fields = serviceFields(missing({ setup: setup({ command: 'npx', args: ['-y', 'a server'] }) }));
    expect(fields.map((f) => [f.key, f.value])).toEqual([['command', 'npx'], ['args', '-y\na server']]);
    expect(confirmable(fields)).toBe(true);
    expect(confirmable(serviceFields(missing({ setup: setup({ command: 'tickets-server' }) })))).toBe(true);
    expect(confirmable(serviceFields(missing({ setup: setup({}) })))).toBe(false);
    expect(asConfirmed('args', ' -y \n\n  two words ')).toBe('-y\ntwo words');
  });

  it('arguments the file left out are typed, or the person says there are none', () => {
    const fields = serviceFields(missing({ setup: setup({ command: 'npx', hidden: ['args'] }) }));
    expect(confirmable(fields)).toBe(false);
    fields[1]!.none = true;
    expect(confirmable(fields)).toBe(true);
    fields[1]!.none = false;
    fields[1]!.value = '-y';
    expect(confirmable(fields)).toBe(true);
  });

  it('a server at an address has only its address, a command-line tool only its name', () => {
    expect(serviceFields(missing({ setup: setup({ address: 'https://mcp.example.com/mcp', authType: 'none' }) })).map((f) => f.key)).toEqual(['address']);
    expect(serviceFields(missing({ setup: setup({ authType: 'oauth', hidden: ['address'] }) })).map((f) => [f.key, f.value])).toEqual([['address', '']]);
    expect(serviceFields(missing({ type: 'cli', setup: setup({ command: 'gh' }) })).map((f) => [f.key, f.value])).toEqual([['command', 'gh']]);
  });
});
