// The versions of an attached file (S1.11c; page S1.99): who may read and who may replace the file is decided by the record it belongs to, and asked again by the server for each version.
import { requestJson } from './client';
import { saveFile } from './exports';

export interface FileVersion { id: string; fileName: string; sizeBytes: number; versionNo: number; status: 'uploading' | 'clean' | 'infected' | 'quarantined'; uploadedAt: string; isSensitive: boolean }

const base = '/api/doc/attachments';
const enc = encodeURIComponent;

export const fileVersionsApi = {
  /** Every version of the file this one belongs to, newest first. */
  of: (fileId: string, signal?: AbortSignal) => requestJson<FileVersion[]>('GET', `${base}/${enc(fileId)}/versions`, { ...(signal ? { signal } : {}) }),
  save: (v: FileVersion) => saveFile(`${base}/${enc(v.id)}/content`, v.fileName),
  /** Makes an earlier version the newest one; nothing is lost. */
  bringBack: (versionId: string) => requestJson<FileVersion>('POST', `${base}/${enc(versionId)}/restore`),
};
