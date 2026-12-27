// Client of the privacy tools (slice S1.89 part b; FR-ADM-SEC-06, FR-HRM-PRV-04, FR-HRM-EMP-19; server S1.53a and S1.73a). The answers say what the product keeps about a person: counts, reasons and days,
// never the kept values. The pages read them into memory only while they are on show.
import { requestJson, send, problemOf } from './client';

const enc = encodeURIComponent;
const ROOT = '/api/hrm/privacy-requests';
const get = <T>(path: string, signal?: AbortSignal) => requestJson<T>('GET', path, signal ? { signal } : {});

export type RequestKind = 'access' | 'erasure' | 'retention';
export const REQUEST_STATUSES = ['submitted', 'approved', 'rejected', 'completed', 'cancelled', 'expired'] as const;
export type RequestStatus = (typeof REQUEST_STATUSES)[number];

export interface Category { module: string; code: string; action: string; keepReason: string | null; retentionOf: string; tables: string[]; retentionMonths: number | null; warnings: string[] }
/** What an erasure does with one kind of data: `allowed` (it goes), `refused` (it stays for now, with the reason), `kept` (it always stays) or `nothing` (nothing is held). */
export interface PlanItem { category: string; action: string; outcome: string; records: number | null; reason: string | null; retainUntil: string | null; warnings: string[]; until?: string | null }
export interface Preview {
  personId: string; personNo: string; companyId: string; today: string; employments: number; hasUser: boolean; items: PlanItem[]; withIdentity: string[];
  waiting: { id: string; kind: RequestKind; requestNo: string; status: string }[];
}
export interface PlannedSubject { personId: string; personNo: string; items?: PlanItem[]; holdings?: { category: string; records: number | null }[] }
export interface Erased { category: string; deleted: number; anonymised: number }
/** What a request that is not finished did for one person: `running` was announced and not reported back, `interrupted` was cut off in an earlier run. */
export interface ErasureEntry { done: Erased[]; interrupted: string[]; running: string[] }
export interface Outcome { subjects?: { personId: string; done?: Erased[]; interrupted?: string[]; refused?: PlanItem[] }[]; progress?: Record<string, ErasureEntry>; files?: string[]; tables?: number; rows?: number }
export interface PrivacyRequest {
  id: string; companyId: string; requestNo: string; kind: RequestKind; personId: string | null; employmentId: string | null; receivedOn: string; reason: string; categories: string[]; plan: { subjects?: PlannedSubject[] } | null;
  outcome: Outcome | null; workflowInstanceId: string | null; documentId: string | null; expiresOn: string | null; completedAt: string | null; status: RequestStatus; createdAt: string; createdBy: string;
}
export interface OwnRequest { id: string; requestNo: string; receivedOn: string; status: RequestStatus; completedAt: string | null; expiresOn: string | null; files: { id: string; kind: 'summary' | 'data' }[] }
export interface HistoryEntry { id: string; occurredAt: string; actorKind: string; actorName: string | null; action: string; changes: { field: string; before?: unknown; after?: unknown }[] }
export interface ApprovalTrail { request: { status: string }; history: { id: string; event: string; details: Record<string, unknown> }[] }

export const privacyApi = {
  categories: (companyId: string, signal?: AbortSignal) => get<Category[]>(`/api/hrm/privacy/categories?companyId=${enc(companyId)}`, signal),
  preview: (personId: string, categories: string[] = [], signal?: AbortSignal) => requestJson<Preview>('POST', '/api/hrm/privacy/preview', { body: { personId, categories }, ...(signal ? { signal } : {}) }),
  list: (q: { companyId?: string; status?: string; after?: string }, signal?: AbortSignal) =>
    get<{ items: PrivacyRequest[]; next: string | null }>(`${ROOT}?limit=50&sort=-requestNo${Object.entries(q).filter(([, v]) => v).map(([k, v]) => `&${k}=${enc(String(v))}`).join('')}`, signal),
  one: (id: string, signal?: AbortSignal) => get<PrivacyRequest>(`${ROOT}/${enc(id)}`, signal),
  create: (body: { kind: 'access' | 'erasure'; personId: string; receivedOn: string; reason: string; categories: string[]; language?: string }) => requestJson<{ id: string }>('POST', ROOT, { body }),
  complete: (id: string) => requestJson<unknown>('POST', `${ROOT}/${enc(id)}/complete`, { body: {} }),
  withdraw: (instanceId: string, reason: string) => requestJson<unknown>('POST', `/api/wf/instances/${enc(instanceId)}/withdraw`, { body: { reason } }),
  trail: (instanceId: string, signal?: AbortSignal) => get<ApprovalTrail>(`/api/wf/instances/${enc(instanceId)}`, signal),
  history: (id: string, signal?: AbortSignal) => get<HistoryEntry[]>(`/api/aud/history/hrm.privacy_requests/${enc(id)}`, signal),
  mine: (signal?: AbortSignal) => get<{ items: OwnRequest[] }>('/api/hrm/me/data-export', signal),
  askMine: (reason: string, language: string) => requestJson<{ id: string }>('POST', '/api/hrm/me/data-export', { body: { reason, language } }),
  file: async (id: string): Promise<Blob> => {
    const response = await send('GET', `/api/doc/attachments/${enc(id)}/content`);
    if (!response.ok) throw await problemOf(response);
    return response.blob();
  },
};
