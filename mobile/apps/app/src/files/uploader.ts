// The upload helper of the app (slice S1.68c; R-1117; FR-KRN-SYN-07, FR-HRM-OFF-13): one resumable uploader per signed-in session, with the phone's SHA-256 and the server's own piece size
// from the policy answer (`sync.uploadChunkBytes`). Null while the shell is not running or the server did not say its piece size: an upload never guesses it.
import * as Crypto from 'expo-crypto';
import { Uploader } from '@erp/mobile-api-client';
import type { ApiClient, KeyValueStore } from '@erp/mobile-api-client';

export function chunkBytesOf(rawPolicy: unknown): number | null {
  const sync = typeof rawPolicy === 'object' && rawPolicy !== null ? (rawPolicy as { sync?: { uploadChunkBytes?: unknown } }).sync : undefined;
  const n = sync?.uploadChunkBytes;
  return typeof n === 'number' && Number.isInteger(n) && n > 0 ? n : null;
}

const hex = (buffer: ArrayBuffer): string => [...new Uint8Array(buffer)].map((b) => b.toString(16).padStart(2, '0')).join('');

export function makeUploader(api: ApiClient | null, store: KeyValueStore | null, rawPolicy: unknown): Uploader | null {
  const chunk = chunkBytesOf(rawPolicy);
  if (!api || !store || !chunk) return null;
  return new Uploader(api, store, async (bytes) => hex(await Crypto.digest(Crypto.CryptoDigestAlgorithm.SHA256, bytes as never)), chunk, () => Crypto.randomUUID());
}
