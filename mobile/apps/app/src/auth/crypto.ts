// AES-256-GCM sealing of the refresh token under the biometric wrapping key (slice S1.65b item 9). `@noble/ciphers` (MIT, audited, pure TypeScript, no
// native code) does the cipher; the nonce is 12 fresh random bytes from the platform's generator for every seal and is stored before the ciphertext.
import { gcm } from '@noble/ciphers/aes';
import type { SecretCipher } from './ports';

const encoder = new TextEncoder();
const decoder = new TextDecoder();
const toBase64 = (bytes: Uint8Array) => btoa(String.fromCharCode(...bytes));
const fromBase64 = (text: string) => Uint8Array.from(atob(text), (c) => c.charCodeAt(0));

export function gcmCipher(randomBytes: (count: number) => Uint8Array): SecretCipher {
  return {
    seal(key, plaintext) {
      const nonce = randomBytes(12);
      const sealed = gcm(key, nonce).encrypt(encoder.encode(plaintext));
      const out = new Uint8Array(nonce.length + sealed.length);
      out.set(nonce, 0);
      out.set(sealed, nonce.length);
      return `v1.${toBase64(out)}`;
    },
    open(key, sealed) {
      try {
        if (!sealed.startsWith('v1.')) return null;
        const bytes = fromBase64(sealed.slice(3));
        return decoder.decode(gcm(key, bytes.subarray(0, 12)).decrypt(bytes.subarray(12)));
      } catch {
        return null; // changed text or wrong key: never opened
      }
    },
  };
}
