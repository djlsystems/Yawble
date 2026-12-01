import { describe, expect, it } from 'vitest';
import path from 'node:path';
import { appFolder, userDataFolder } from '../../src/main/app-folder';

describe('userDataFolder', () => {
  it('takes the folder given with --user-data-dir', () => {
    expect(userDataFolder('/tmp/yawble-smoke-1/userdata', 'darwin', {}, '/Users/a')).toBe(path.resolve('/tmp/yawble-smoke-1/userdata'));
  });

  it('is the app folder when no folder is given', () => {
    expect(userDataFolder('', 'darwin', {}, '/Users/a')).toBe('/Users/a/Library/Application Support/Yawble');
    expect(userDataFolder('  ', 'linux', {}, '/home/a')).toBe('/home/a/.local/share/yawble');
  });
});

describe('appFolder', () => {
  it('uses local app data on Windows', () => {
    expect(appFolder('win32', { LOCALAPPDATA: 'C:\\Users\\a\\AppData\\Local' }, 'C:\\Users\\a'))
      .toBe('C:\\Users\\a\\AppData\\Local\\Yawble');
  });

  it('falls back to the home folder on Windows without LOCALAPPDATA', () => {
    expect(appFolder('win32', {}, 'C:\\Users\\a')).toBe('C:\\Users\\a\\AppData\\Local\\Yawble');
  });

  it('uses Application Support on macOS', () => {
    expect(appFolder('darwin', {}, '/Users/a')).toBe('/Users/a/Library/Application Support/Yawble');
  });

  it('uses the XDG data folder on Linux', () => {
    expect(appFolder('linux', {}, '/home/a')).toBe('/home/a/.local/share/yawble');
    expect(appFolder('linux', { XDG_DATA_HOME: '/data' }, '/home/a')).toBe('/data/yawble');
  });
});
