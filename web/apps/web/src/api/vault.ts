// Hand-written client of the employee document vault (slice S1.24a; FR-HRM-DOC-01 to DOC-03, GHR-02). The list of entries, the entry and every decision go through these endpoints, which
// check access again (data scope, the type's field class). Files are attached to an entry through the kernel file API under the owner type `hrm.employee_documents`, always marked as
// personal documents so every view and download is in the access log; the file is then handed in. Texts in answers are server keys, shown through `useText().server(key)`.
import { problemOf, requestJson, send } from './client';

export const VAULT_OWNER = 'hrm.employee_documents';
export const VAULT_ACCEPT = 'application/pdf,image/jpeg,image/png';

export interface VaultEntry {
  id: string; employmentId: string; employeeNo: string; employeeName: string | null; documentType: string; typeLabel: Record<string, string>; category: string; fieldClass: string;
  status: 'requested' | 'submitted' | 'verified' | 'rejected' | 'expired'; title: string | null; issueDate: string | null; expiryDate: string | null; requestedDueDate: string | null;
  requestNote: string | null; rejectedReason: string | null; fileId: string | null; submittedAt: string | null; verifiedAt: string | null; overdue: boolean; expiresInDays: number | null; rowVersion: number;
}
export interface VaultPage { items: VaultEntry[]; total: number }
export interface VaultFilter { employmentId?: string; status?: string; documentType?: string; overdue?: boolean; expiringSoon?: boolean; mine?: boolean; pageSize?: number }
export interface DocumentTypeRow {
  code: string; label: Record<string, string>; category: string; expires: boolean; reminderDays: number[] | null; fieldClass: 'personal' | 'restricted'; hrOnly: boolean; isActive: boolean; isSystem: boolean; itemId: string; rowVersion: number;
}
export interface TypeWrite {
  code?: string; labelEn?: string; labelUr?: string; category?: string; expires?: boolean; reminderDays?: number[]; fieldClass?: string; hrOnly?: boolean; isActive?: boolean; rowVersion?: number;
}
export interface VaultFile { id: string; fileName: string; status?: string; versionNo?: number }
export interface RequestResult { created: string[]; skipped: string[] }

const query = (values: Record<string, string | number | boolean | undefined>) => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== '' && v !== false).map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

export const vaultApi = {
  list: (filter: VaultFilter, signal?: AbortSignal) => requestJson<VaultPage>('GET', '/api/hrm/documents' + query({ ...filter, pageSize: filter.pageSize ?? 200 }), { signal }),
  create: (body: { employmentId?: string; documentType: string; title?: string; issueDate?: string; expiryDate?: string }) => requestJson<VaultEntry>('POST', '/api/hrm/documents', { body }),
  submit: (id: string, body: { rowVersion: number; title?: string; issueDate?: string; expiryDate?: string }) => requestJson<VaultEntry>('POST', `/api/hrm/documents/${id}/submit`, { body }),
  verify: (id: string, rowVersion: number) => requestJson<VaultEntry>('POST', `/api/hrm/documents/${id}/verify`, { body: { rowVersion } }),
  reject: (id: string, rowVersion: number, reason: string) => requestJson<VaultEntry>('POST', `/api/hrm/documents/${id}/reject`, { body: { rowVersion, reason } }),
  remove: (id: string) => requestJson<unknown>('DELETE', `/api/hrm/documents/${id}`),
  request: (body: { employmentIds: string[]; documentType: string; dueDate: string; note?: string }) => requestJson<RequestResult>('POST', '/api/hrm/document-requests', { body }),
  types: async (signal?: AbortSignal): Promise<DocumentTypeRow[]> => (await requestJson<{ items: DocumentTypeRow[] }>('GET', '/api/hrm/document-types', { signal })).items,
  addType: (body: TypeWrite) => requestJson<{ items: DocumentTypeRow[] }>('POST', '/api/hrm/document-types', { body }),
  changeType: (code: string, body: TypeWrite) => requestJson<{ items: DocumentTypeRow[] }>('PUT', `/api/hrm/document-types/${encodeURIComponent(code)}`, { body }),
};

export const vaultFilesApi = {
  list: async (entryId: string, signal?: AbortSignal): Promise<VaultFile[]> => {
    const answer = await requestJson<unknown>('GET', `/api/doc/attachments?ownerType=${VAULT_OWNER}&ownerId=${encodeURIComponent(entryId)}`, { signal });
    return Array.isArray(answer) ? (answer as VaultFile[]) : [];
  },
  /** Attaches the file to the entry as a personal document, as the next version of the one it replaces. */
  upload: async (entryId: string, file: File, replacesFileId?: string | null): Promise<VaultFile> => {
    const form = new FormData();
    form.set('OwnerType', VAULT_OWNER);
    form.set('OwnerId', entryId);
    form.set('IsSensitive', 'true');
    if (replacesFileId) form.set('ReplacesFileId', replacesFileId);
    form.set('File', file, file.name);
    const response = await send('POST', '/api/doc/attachments', { form });
    if (!response.ok) throw await problemOf(response);
    return (await response.json()) as VaultFile;
  },
  /** The file as a blob, fetched through the signed-in client (no token in an address). */
  content: async (id: string): Promise<Blob> => {
    const response = await send('GET', `/api/doc/attachments/${id}/content`);
    if (!response.ok) throw await problemOf(response);
    return await response.blob();
  },
};
