import type { ApiClient } from './client.ts';
import { ApiError } from './errors.ts';
import type { Receipt } from './errors.ts';
import type { KeyValueStore, Sha256 } from './types.ts';

export interface UploadRequest {
  ownerType: string;
  ownerId: string;
  fileName: string;
  documentType?: string;
  isSensitive: boolean;
  bytes: Uint8Array;
}

export interface UploadOutcome {
  uploadId: string;
  fileId: string | null;
  /** Pieces sent in this call (a resumed upload sends only what was missing). */
  sent: number;
}

interface UploadState {
  /** Null until the server's answer to the open is known: a lost answer is asked for again with the same key, so the server never opens a second upload (S1.76a, R-1791). */
  uploadId: string | null;
  key: string;
  /** The file's own checksum: another file under the same name is another upload. Absent on uploads an older app left behind. */
  sha256?: string;
}

/** The server ended this upload (it ran out while the phone was away, or was cancelled): its pieces are gone, only a new upload can bring the file. */
const CLOSED = 'errors.sync.upload.closed';
/** The saved key was used for another request (a photo picked again under another file name): refused without a receipt at every try, so only a new key helps (review L2). */
const REUSED = 'errors.sync.idempotency_key_reused';

/**
 * Chunked, resumable upload (S1.65a; FR-KRN-SYN-07, FR-HRM-OFF-13, OFF-16, runbook section 6). The idempotency key is saved before the upload is opened and the upload id before the
 * first piece, so an app killed or cut off anywhere resumes the same upload: it asks which pieces are missing and sends only those. An upload the server has ended meanwhile is started
 * again from the beginning, once per run (S1.76a, R-1790: before, the phone kept asking for the ended one and the action behind it never went).
 */
export class Uploader {
  constructor(
    private readonly api: ApiClient,
    private readonly store: KeyValueStore,
    private readonly sha256: Sha256,
    /** The policy answer's `sync.uploadChunkBytes`. */
    private readonly chunkBytes: number,
    private readonly newKey: () => string,
  ) {}

  /** `onProgress(sentPieces, totalPieces)` is called after each piece (OFF-13: progress and retry controls); an upload that fails is run again with the same name and resumes. */
  async run(name: string, request: UploadRequest, onProgress?: (sent: number, total: number) => void, onComplete?: (fileId: string | null) => Promise<void>): Promise<UploadOutcome> {
    try {
      const resumed = await this.once(name, request, onProgress, onComplete);
      if (resumed) return resumed;
    } catch (error) {
      if (!(error instanceof ApiError && (error.code === CLOSED || error.code === REUSED))) throw error;
    }
    await this.store.remove(`upload.${name}`);
    const again = await this.once(name, request, onProgress, onComplete);
    if (!again) throw new ApiError(409, CLOSED);
    return again;
  }

  /** One pass over the upload; null when the server has ended it. */
  private async once(name: string, request: UploadRequest, onProgress?: (sent: number, total: number) => void, onComplete?: (fileId: string | null) => Promise<void>): Promise<UploadOutcome | null> {
    const uploadId = await this.open(name, request);
    const missing = await this.missing(uploadId, request.bytes.length);
    if (missing === null) return null;
    let sent = 0;
    const total = Math.max(1, Math.ceil(request.bytes.length / this.chunkBytes));
    onProgress?.(total - missing.length, total);
    for (const index of missing) {
      const piece = request.bytes.subarray(index * this.chunkBytes, Math.min((index + 1) * this.chunkBytes, request.bytes.length));
      await this.api.bytes('PUT', `/api/sync/uploads/${uploadId}/chunks/${index}`, piece, { 'x-chunk-sha256': await this.sha256(piece) });
      sent += 1;
      onProgress?.(total - missing.length + sent, total);
    }
    try {
      const done = await this.api.json<{ fileId?: string }>('POST', `/api/sync/uploads/${uploadId}/complete`);
      // The caller records the file first (S1.70b review L3): an app killed between the two completes the same upload again (the same file), never a second one.
      await onComplete?.(done.body?.fileId ?? null);
      await this.store.remove(`upload.${name}`);
      return { uploadId, fileId: done.body?.fileId ?? null, sent };
    } catch (error) {
      if (error instanceof ApiError && error.code === 'errors.sync.upload.checksum_mismatch') {
        await this.store.remove(`upload.${name}`); // the server ended the upload: the next run starts a new one
      }
      throw error;
    }
  }

  /** The id of the upload to continue, or of a new one. */
  private async open(name: string, request: UploadRequest): Promise<string> {
    const digest = await this.sha256(request.bytes);
    const saved = await this.store.get(`upload.${name}`);
    let state: UploadState | null = saved ? (JSON.parse(saved) as UploadState) : null;
    if (state?.sha256 !== undefined && state.sha256 !== digest) state = null;
    if (state?.uploadId) return state.uploadId;
    if (!state) {
      state = { uploadId: null, key: this.newKey(), sha256: digest };
      await this.store.set(`upload.${name}`, JSON.stringify(state));
    }
    try {
      const open = await this.api.command(
        'POST',
        '/api/sync/uploads',
        { ownerType: request.ownerType, ownerId: request.ownerId, fileName: request.fileName, documentType: request.documentType, isSensitive: request.isSensitive, size: request.bytes.length, sha256: digest },
        { idempotencyKey: state.key },
      );
      const uploadId = (open.body as Receipt).resultRef as string;
      await this.store.set(`upload.${name}`, JSON.stringify({ ...state, uploadId }));
      return uploadId;
    } catch (error) {
      // The server's own refusal is the answer of this key for good; the next run asks with a new one.
      if (error instanceof ApiError && error.receipt) await this.store.remove(`upload.${name}`);
      throw error;
    }
  }

  /** The pieces the server still wants; null when it ended the upload or no longer knows it. */
  private async missing(uploadId: string, size: number): Promise<number[] | null> {
    let status: { missing?: number[]; status?: string };
    try {
      status = (await this.api.json<{ missing?: number[]; status?: string }>('GET', `/api/sync/uploads/${uploadId}`)).body ?? {};
    } catch (error) {
      if (error instanceof ApiError && error.status === 404) return null;
      throw error;
    }
    if (status.status !== undefined && status.status !== 'open' && status.status !== 'complete') return null;
    if (Array.isArray(status.missing)) {
      return status.missing;
    }
    return Array.from({ length: Math.max(1, Math.ceil(size / this.chunkBytes)) }, (_, i) => i);
  }
}
