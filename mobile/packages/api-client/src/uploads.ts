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
  uploadId: string;
  key: string;
}

/**
 * Chunked, resumable upload (S1.65a; FR-KRN-SYN-07, FR-HRM-OFF-13, OFF-16, runbook section 6). The idempotency key and upload id are saved before the
 * first piece, so an app killed halfway resumes the same upload: it asks which pieces are missing and sends only those.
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
    const saved = await this.store.get(`upload.${name}`);
    let state: UploadState | null = saved ? (JSON.parse(saved) as UploadState) : null;
    if (!state) {
      const key = this.newKey();
      const digest = await this.sha256(request.bytes);
      const open = await this.api.command(
        'POST',
        '/api/sync/uploads',
        { ownerType: request.ownerType, ownerId: request.ownerId, fileName: request.fileName, documentType: request.documentType, isSensitive: request.isSensitive, size: request.bytes.length, sha256: digest },
        { idempotencyKey: key },
      );
      state = { uploadId: (open.body as Receipt).resultRef as string, key };
      await this.store.set(`upload.${name}`, JSON.stringify(state));
    }

    const missing = await this.missing(state.uploadId, request.bytes.length);
    let sent = 0;
    const total = Math.max(1, Math.ceil(request.bytes.length / this.chunkBytes));
    onProgress?.(total - missing.length, total);
    for (const index of missing) {
      const piece = request.bytes.subarray(index * this.chunkBytes, Math.min((index + 1) * this.chunkBytes, request.bytes.length));
      await this.api.bytes('PUT', `/api/sync/uploads/${state.uploadId}/chunks/${index}`, piece, { 'x-chunk-sha256': await this.sha256(piece) });
      sent += 1;
      onProgress?.(total - missing.length + sent, total);
    }
    try {
      const done = await this.api.json<{ fileId?: string }>('POST', `/api/sync/uploads/${state.uploadId}/complete`);
      // The caller records the file first (S1.70b review L3): an app killed between the two completes the same upload again (the same file), never a second one.
      await onComplete?.(done.body?.fileId ?? null);
      await this.store.remove(`upload.${name}`);
      return { uploadId: state.uploadId, fileId: done.body?.fileId ?? null, sent };
    } catch (error) {
      if (error instanceof ApiError && error.code === 'errors.sync.upload.checksum_mismatch') {
        await this.store.remove(`upload.${name}`); // the server ended the upload: the next run starts a new one
      }
      throw error;
    }
  }

  private async missing(uploadId: string, size: number): Promise<number[]> {
    const status = await this.api.json<{ missing?: number[] }>('GET', `/api/sync/uploads/${uploadId}`);
    if (Array.isArray(status.body?.missing)) {
      return status.body.missing;
    }
    return Array.from({ length: Math.max(1, Math.ceil(size / this.chunkBytes)) }, (_, i) => i);
  }
}
