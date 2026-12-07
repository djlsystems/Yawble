import { describe, expect, it } from 'vitest';
import { parseTranscript, toolName, toolSummary } from '../../src/renderer/src/transcriptFormat';

const lines = (...events: unknown[]) => events.map((e) => (typeof e === 'string' ? e : JSON.stringify(e))).join('\n');

describe('a run\'s output, for a person to read', () => {
  it('turns Claude Code stream-json into what was said, each tool call and result, and how it ended', () => {
    const out = parseTranscript(lines(
      { type: 'system', subtype: 'init', model: 'claude-sonnet-5-5', cwd: 'C:\\repo', tools: ['Bash'] },
      { type: 'assistant', message: { content: [{ type: 'thinking', thinking: 'Plan the baseline.' }] } },
      { type: 'assistant', message: { content: [{ type: 'text', text: 'Running the **baseline** now.' }] } },
      { type: 'assistant', message: { content: [{ type: 'tool_use', name: 'PowerShell', input: { command: 'dotnet test core' } }] } },
      { type: 'user', message: { content: [{ type: 'tool_result', content: 'Passed: 30', is_error: false }] } },
      { type: 'assistant', message: { content: [{ type: 'tool_use', name: 'mcp__bus__tell', input: { member: 'Wren', instruction: 'Run card 16' } }] } },
      { type: 'user', message: { content: [{ type: 'tool_result', content: [{ type: 'text', text: 'denied' }], is_error: true }] } },
      { type: 'tool_progress', elapsed: 3 },
      { type: 'result', duration_ms: 61234, num_turns: 7, total_cost_usd: 0.4321, is_error: false },
    ));
    expect(out.map((e) => e.kind)).toEqual(['start', 'thinking', 'text', 'tool', 'result', 'tool', 'result', 'end']);
    expect(out[0].body).toBe('model claude-sonnet-5-5 · in C:\\repo');
    expect(out[2].body).toBe('Running the **baseline** now.');
    expect(out[3]).toMatchObject({ title: 'PowerShell', body: 'dotnet test core' });
    expect(out[5]).toMatchObject({ title: 'bus: tell', body: 'Run card 16 → Wren' });
    expect(out[6]).toMatchObject({ body: 'denied', error: true });
    expect(out[7]).toMatchObject({ title: 'Run finished', body: '61 s · 7 turns · $0.43' });
  });

  it('keeps lines that are not JSON as text, and shortens a long result', () => {
    const long = Array.from({ length: 40 }, (_, i) => `line ${i}`).join('\n');
    const out = parseTranscript(lines('starting the CLI…', { type: 'user', message: { content: [{ type: 'tool_result', content: long }] } }));
    expect(out[0]).toMatchObject({ kind: 'plain', body: 'starting the CLI…' });
    expect(out[1].body).toContain('line 13');
    expect(out[1].body).not.toContain('line 14');
    expect(out[1].body).toContain('switch to Raw for all of it');
  });

  it('reads another CLI\'s JSON events by their text', () => {
    const out = parseTranscript(lines({ type: 'item.completed', item: { type: 'agent_message', text: 'Done.' } }));
    expect(out).toEqual([{ kind: 'note', title: 'item.completed · agent_message', body: 'Done.' }]);
  });

  it('names tools as a person would', () => {
    expect(toolName('mcp__bus__needs_decision')).toBe('bus: needs_decision');
    expect(toolName('Read')).toBe('Read');
    expect(toolSummary('Read', { file_path: 'C:\\a.txt' })).toBe('C:\\a.txt');
  });
  it('turns Antigravity stream-json into its answer (pieces joined per step), each finished tool and how it ended', () => {
    const step = (s: object) => ({ event: 'step_update', step_update: s });
    const out = parseTranscript(lines(
      { event: 'init', init: { cwd: 'C:/repo', tools: ['read_file'] } },
      step({ step_index: 0, state: 'DONE', step_type: 'user_input' }),
      step({ step_index: 1, state: 'ACTIVE', step_type: 'tool', tool_name: 'read_file', tool_info: { parameters: { Path: 'C:/repo/note.txt' } } }),
      step({ step_index: 1, state: 'DONE', step_type: 'tool', tool_name: 'read_file', tool_info: { parameters: { Path: 'C:/repo/note.txt' }, output: '1 lines, 20 bytes' } }),
      step({ step_index: 2, state: 'ACTIVE', step_type: 'agent_response', text_delta: 'The file ' }),
      step({ step_index: 2, state: 'ACTIVE', step_type: 'agent_response', text_delta: 'says **hello**.' }),
      step({ step_index: 2, state: 'DONE', step_type: 'agent_response', text_delta: '\n' }),
      step({ step_index: 3, state: 'DONE', step_type: 'tool', tool_name: 'call_mcp_tool', tool_info: { parameters: { ServerName: 'yawble-bus', ToolName: 'progress' } } }),
      { event: 'result', result: { status: 'SUCCESS', response: 'The file says **hello**.', duration_seconds: 5.7, num_turns: 2 } },
    ));
    expect(out.map((e) => [e.kind, e.title, e.body])).toEqual([
      ['start', 'Session started', 'in C:/repo'],
      ['tool', 'read_file', 'C:/repo/note.txt'],
      ['result', 'Result', '1 lines, 20 bytes'],
      ['text', '', 'The file says **hello**.'],
      ['tool', 'yawble-bus: progress', 'progress'],
      ['end', 'Run finished', '6 s · 2 turns'],
    ]);
  });

  it('turns Yawble Agent stream-json (Claude Code shape, lower-case tools) into its tools named like the others', () => {
    // As yawble-agent's internal/headless/stream.go writes it: init, assistant text + tool_use, user tool_result, result.
    const out = parseTranscript(lines(
      { type: 'system', subtype: 'init', session_id: 's1', model: 'gpt-5.2', cwd: '/work/repo', tools: ['read', 'shell'], version: '2026.12.01.1' },
      { type: 'assistant', message: { content: [{ type: 'text', text: 'Reading it.' }, { type: 'tool_use', id: 'c1', name: 'read', input: { path: 'go.mod' } }] }, session_id: 's1' },
      { type: 'user', message: { content: [{ type: 'tool_result', tool_use_id: 'c1', content: 'module x', is_error: false }] }, session_id: 's1' },
      { type: 'assistant', message: { content: [{ type: 'tool_use', id: 'c2', name: 'shell', input: { command: 'go test ./...' } }] }, session_id: 's1' },
      { type: 'user', message: { content: [{ type: 'tool_result', tool_use_id: 'c2', content: 'exit 1', is_error: true }] }, session_id: 's1' },
      { type: 'assistant', message: { content: [{ type: 'tool_use', id: 'c3', name: 'web_fetch', input: { url: 'https://example.com' } }] } },
      { type: 'assistant', message: { content: [{ type: 'tool_use', id: 'c4', name: 'todo', input: { items: [{ text: 'Read', status: 'done' }, { text: 'Fix', status: 'in_progress' }, { text: 'Test', status: 'pending' }] } }] } },
      { type: 'assistant', message: { content: [{ type: 'tool_use', id: 'c5', name: 'mcp__yawble_bridge__progress', input: { status: 'testing' } }] } },
      { type: 'result', subtype: 'error_max_turns', is_error: true, result: 'stopped', num_turns: 3, duration_ms: 4200, usage: { input_tokens: 1 }, model: 'gpt-5.2' },
    ));
    expect(out.map((e) => [e.kind, e.title, e.body])).toEqual([
      ['start', 'Session started', 'model gpt-5.2 · in /work/repo'],
      ['text', '', 'Reading it.'],
      ['tool', 'Read', 'go.mod'],
      ['result', 'Result', 'module x'],
      ['tool', 'Shell', 'go test ./...'],
      ['result', 'Error', 'exit 1'],
      ['tool', 'Web fetch', 'https://example.com'],
      ['tool', 'Todo', '✓ Read\n▶ Fix\n· Test'],
      ['tool', 'yawble_bridge: progress', 'testing'],
      ['end', 'Run ended with an error', '4 s · 3 turns'],
    ]);
  });

  it("names every Yawble Agent tool, and leaves other CLIs' names and an inherited property name alone", () => {
    expect(['shell', 'read', 'write', 'edit', 'glob', 'grep', 'list', 'todo', 'web_fetch', 'web_search'].map(toolName))
      .toEqual(['Shell', 'Read', 'Write', 'Edit', 'Glob', 'Grep', 'List', 'Todo', 'Web fetch', 'Web search']);
    expect(toolName('Bash')).toBe('Bash');
    expect(toolName('read_file')).toBe('read_file');
    expect(toolName('constructor')).toBe('constructor');
    expect(toolSummary('todo', { items: [] })).toBe('');
    expect(toolSummary('TodoWrite', { todos: [{ content: 'x' }] })).toBe('{"todos":[{"content":"x"}]}');
  });
});
