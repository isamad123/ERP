// Proof files on a record (slice S1.68c; R-1020 attendance corrections, R-1072 leave supporting documents, R-1117; FR-HRM-MOB-42, -51, -71, FR-HRM-OFF-13): a picture from the camera or a file from
// the phone is checked for size on the device, sent in resumable pieces to the record's own files, and listed. The record's owner on the server decides who may add a file (the person while
// the request waits for a decision), what kinds it accepts and whether the scanner keeps it; the app only shows the answer in plain words. Adding needs a connection (the upload is the
// server's), but an interrupted one resumes with the same name.
import { OfflineError, listFiles, uploadProof } from '@erp/mobile-api-client';
import type { ApiClient, FileInfo, Uploader } from '@erp/mobile-api-client';
import type { FilePort } from './port';
import { refusalCode } from '../leave/controller';
import type { Loaded } from '../leave/controller';

/** The most one proof file may weigh on the phone: a recommendation (R-913, R-1117); the server's own limit (`errors.sync.upload.too_large`) always applies as well. */
export const PROOF_MAX_BYTES = 5_000_000;
export const PROOF_TYPES = ['application/pdf', 'image/jpeg', 'image/png'];

export type ProofOutcome =
  | { kind: 'added'; name: string }
  | { kind: 'cancelled' }
  | { kind: 'denied' }
  | { kind: 'too_large' }
  | { kind: 'failed' }
  | { kind: 'offline' }
  | { kind: 'busy' }
  | { kind: 'unavailable' }
  | { kind: 'refused'; code: string };

export interface ProofDeps {
  api(): ApiClient | null;
  files: FilePort;
  uploader(): Uploader | null;
}

export class ProofController {
  private busy = false;

  constructor(private readonly d: ProofDeps) {}

  async list(ownerType: string, ownerId: string): Promise<Loaded<FileInfo[]>> {
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'server', value: await listFiles(api, ownerType, ownerId) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'error', code: refusalCode(error) };
    }
  }

  /** Takes or picks one file and adds it to the record. `sensitive` marks it so every view of it is in the access log (a document of the vault always is). */
  async add(source: 'camera' | 'file', ownerType: string, ownerId: string, sensitive: boolean): Promise<ProofOutcome> {
    if (this.busy) return { kind: 'busy' };
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    const uploader = this.d.uploader();
    if (!uploader) return { kind: 'unavailable' };
    this.busy = true;
    try {
      const picked = source === 'camera' ? await this.d.files.capture(PROOF_MAX_BYTES) : await this.d.files.pick(PROOF_TYPES, PROOF_MAX_BYTES);
      if (picked.kind !== 'file') return picked;
      await uploadProof(uploader, ownerType, ownerId, { name: picked.file.name, bytes: picked.file.bytes }, sensitive);
      return { kind: 'added', name: picked.file.name };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'refused', code: refusalCode(error) };
    } finally {
      this.busy = false;
    }
  }
}
