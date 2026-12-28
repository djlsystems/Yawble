import type { OpenDialogOptions } from 'electron';

/**
 * The file window's options, from the file types the page names (anything that is not a plain extension is dropped).
 * With no types the pick is a program: the path chosen is the one to store, so a link stays the link. macOS otherwise
 * answers the link's target, and a package manager's target is a versioned folder that its next upgrade removes.
 * With types (Import team) the file itself is read, so an alias to one is followed as usual.
 */
export function pickFileOptions(extensions: unknown): OpenDialogOptions {
  const types = Array.isArray(extensions) ? extensions.filter((x): x is string => typeof x === 'string' && /^[a-z0-9-]{1,20}$/i.test(x)) : [];
  return types.length
    ? { properties: ['openFile'], filters: [{ name: types.join(', '), extensions: types }] }
    : { properties: ['openFile', 'noResolveAliases'], filters: [] };
}
