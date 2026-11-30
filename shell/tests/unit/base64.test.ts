import { afterEach, describe, expect, it } from 'vitest';
import { base64Bytes } from '../../src/renderer/src/base64';

describe('base64 to bytes', () => {
  const holder = Uint8Array as unknown as { fromBase64?: (text: string) => Uint8Array };
  const original = holder.fromBase64;
  afterEach(() => {
    if (original) holder.fromBase64 = original;
    else delete holder.fromBase64;
  });

  const all = new Uint8Array(256).map((_, i) => i);
  const text = btoa(String.fromCharCode(...all));

  it('decodes every byte value where the browser has no decoder of its own', () => {
    delete holder.fromBase64;
    expect([...base64Bytes(text)]).toEqual([...all]);
    expect(base64Bytes('')).toHaveLength(0);
  });

  it("uses the browser's own decoder where there is one", () => {
    const asked: string[] = [];
    holder.fromBase64 = (t: string) => { asked.push(t); return new Uint8Array([1, 2, 3]); };
    expect([...base64Bytes(text)]).toEqual([1, 2, 3]);
    expect(asked).toEqual([text]);
  });
});
