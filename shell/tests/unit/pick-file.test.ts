import { describe, expect, it } from 'vitest';
import { pickFileOptions } from '../../src/main/pick-file';

describe('the file window', () => {
  it('keeps a link as the link when the caller names no file types', () => {
    const program = { properties: ['openFile', 'noResolveAliases'], filters: [] };
    expect(pickFileOptions(undefined)).toEqual(program);
    expect(pickFileOptions([])).toEqual(program);
  });

  it('follows an alias when the caller names file types', () => {
    expect(pickFileOptions(['yawble-team'])).toEqual({
      properties: ['openFile'],
      filters: [{ name: 'yawble-team', extensions: ['yawble-team'] }],
    });
  });

  it('drops what is not a plain extension, and is a program pick when none is left', () => {
    expect(pickFileOptions(['zip', '*.exe', 7]).filters).toEqual([{ name: 'zip', extensions: ['zip'] }]);
    expect(pickFileOptions(['../x', null]).properties).toEqual(['openFile', 'noResolveAliases']);
  });
});
