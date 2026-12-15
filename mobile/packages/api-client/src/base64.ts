// Base64 of bytes, without a platform function (slice S1.68c): the phone's JavaScript engine and the contract tests' Node run the same code. Used to keep a small file in the encrypted
// store ("keep on this device") and to read what the camera hands over.
const ALPHABET = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
const LOOKUP: Record<string, number> = Object.fromEntries([...ALPHABET].map((c, i) => [c, i]));

export function toBase64(bytes: Uint8Array): string {
  let out = '';
  for (let i = 0; i < bytes.length; i += 3) {
    const a = bytes[i] as number;
    const b = bytes[i + 1];
    const c = bytes[i + 2];
    const n = (a << 16) | ((b ?? 0) << 8) | (c ?? 0);
    out += `${ALPHABET[(n >> 18) & 63]}${ALPHABET[(n >> 12) & 63]}${b === undefined ? '=' : ALPHABET[(n >> 6) & 63]}${c === undefined ? '=' : ALPHABET[n & 63]}`;
  }
  return out;
}

/** Reads base64 (padding optional, line breaks ignored); anything else in the text is refused (null). */
export function fromBase64(text: string): Uint8Array | null {
  const clean = text.replace(/[\r\n\s]/g, '').replace(/=+$/, '');
  if (/[^A-Za-z0-9+/]/.test(clean) || clean.length % 4 === 1) return null;
  const out = new Uint8Array(Math.floor((clean.length * 3) / 4));
  let o = 0;
  for (let i = 0; i < clean.length; i += 4) {
    const n = ((LOOKUP[clean[i] as string] as number) << 18) | ((LOOKUP[clean[i + 1] as string] as number) << 12) | ((LOOKUP[clean[i + 2] ?? 'A'] as number) << 6) | (LOOKUP[clean[i + 3] ?? 'A'] as number);
    out[o++] = (n >> 16) & 255;
    if (i + 2 < clean.length) out[o++] = (n >> 8) & 255;
    if (i + 3 < clean.length) out[o++] = n & 255;
  }
  return out;
}
