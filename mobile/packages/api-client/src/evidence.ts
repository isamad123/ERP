// Evidence photos (S1.65c item 17; FR-HRM-OFF-13): a photo is compressed on the phone to a target size before it is queued, and a chunked upload that fails is resumed by the
// same name. The size the server accepts is the server's decision (`errors.sync.upload.too_large`); the target here only keeps phone photos small.

/** Proposed target size of one evidence photo (a recommendation, R-913; a customer-wide limit is the server's attachment limit). */
export const PHOTO_TARGET_BYTES = 2_000_000;

export interface Capture {
  uri: string;
  bytes: Uint8Array;
}

export type CaptureResult = { ok: true; capture: Capture; quality: number } | { ok: false; reason: 'too_large' };

/**
 * Takes a picture and, while it is larger than the target, takes it again at a lower JPEG quality (0.8, 0.6, 0.4, 0.25). When even the lowest quality is over the
 * limit the person is told the photo is too large (never a silent failure). `limitBytes` also stops anything over the server's attachment limit being queued.
 */
export async function captureWithinLimit(take: (quality: number) => Promise<Capture>, limitBytes: number = PHOTO_TARGET_BYTES): Promise<CaptureResult> {
  for (const quality of [0.8, 0.6, 0.4, 0.25]) {
    const capture = await take(quality);
    if (capture.bytes.length <= limitBytes) return { ok: true, capture, quality };
  }
  return { ok: false, reason: 'too_large' };
}

/** Upload state shown on the Sync status screen: pieces sent of the total, and the failures so far. */
export interface UploadProgress {
  name: string;
  sent: number;
  total: number;
  failures: number;
  lastError: string | null;
}

export class UploadTracker {
  private readonly items = new Map<string, UploadProgress>();

  progress(name: string, sent: number, total: number): void {
    const before = this.items.get(name);
    this.items.set(name, { name, sent, total, failures: before?.failures ?? 0, lastError: before?.lastError ?? null });
  }

  failed(name: string, error: string): void {
    const before = this.items.get(name) ?? { name, sent: 0, total: 0, failures: 0, lastError: null };
    this.items.set(name, { ...before, failures: before.failures + 1, lastError: error });
  }

  done(name: string): void {
    this.items.delete(name);
  }

  /** The person's data was erased from the phone: their file names go too (R-1802). */
  clear(): void {
    this.items.clear();
  }

  list(): UploadProgress[] {
    return [...this.items.values()];
  }
}
