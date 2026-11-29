type NativeBase64 = { fromBase64?: (text: string) => Uint8Array };

/**
 * The bytes of base64 text (a terminal's replay and each piece of its output). The browser's own decoder where it
 * has one (Uint8Array.fromBase64: one native call for the whole text); a loop over atob's result elsewhere.
 */
export function base64Bytes(b64: string): Uint8Array {
  const native = (Uint8Array as unknown as NativeBase64).fromBase64;
  if (typeof native === 'function') return native.call(Uint8Array, b64);
  const bin = atob(b64);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}
