// Hand-written client of recruitment part c (slice S1.66c; FR-HRM-REC-10 to -12, BR-12): offers with their approval, the secure link, the company's countersignature and the hire, talent
// pools and their search, and the erasure of a candidate on request. Every rule (the route, who may countersign, the finance step, the consent in force) is the server's.
import { allNumbered } from './every-page';
import { requestJson } from './client';

const base = '/api/hrm/recruitment';
const enc = encodeURIComponent;
const q = (params: Record<string, string | number | boolean | null | undefined>) =>
  Object.entries(params).filter(([, v]) => v !== null && v !== undefined && v !== '').map(([k, v]) => `${k}=${enc(String(v))}`).join('&');

export type OfferStatus = 'draft' | 'pending' | 'approved' | 'rejected' | 'sent' | 'accepted' | 'declined' | 'expired' | 'withdrawn' | 'superseded';
export interface OfferLine { id: string; componentCode: string; amount: string | null; currencyCode: string; note: string | null }
export interface OfferRow {
  id: string; applicationId: string; candidateId: string; candidateName: string | null; version: number; status: OfferStatus; jobTitle: string; startDate: string; expiresAt: string;
  sentAt: string | null; respondedAt: string | null; countersignedAt: string | null; hiredAt: string | null; rowVersion: number;
}
export interface Offer {
  id: string; applicationId: string; candidateId: string; version: number; previousOfferId: string | null; status: OfferStatus; jobTitle: string; startDate: string; expiresAt: string; language: string;
  termsTemplateCode: string | null; termsText: string | null; documentSha256: string | null; workflowInstanceId: string | null; sentAt: string | null; respondedAt: string | null; declineReason: string | null;
  endReason: string | null; countersignedAt: string | null; employmentId: string | null; hiredAt: string | null; compensationAssigned: boolean; compensationState: 'none' | 'assigned' | 'waiting_for_approval' | 'failed' | null; amountsShown: boolean; lines: OfferLine[]; rowVersion: number;
}
export interface OfferWrite {
  applicationId?: string; jobTitle: string; startDate: string; expiresAt: string; language: string; termsTemplateCode: string | null;
  lines: { componentCode: string; amount: number; currencyCode: string; note?: string | null }[]; rowVersion?: number;
}
export interface HirePrefill {
  offerId: string; ready: boolean;
  hire: { person: { firstName: string; lastName: string }; contacts: { kind: string; value: string }[]; companyId: string; joiningDate: string; employeeType: string | null; assignment: { orgUnitId: string; positionId: string | null; gradeId: string | null; locationId: string | null; title: string } };
  profile: { education?: string[]; experience?: string[]; skills?: string[] } | null;
}
export interface HireOut { offerId: string; applicationId: string; employmentId: string; compensation: 'none' | 'assigned' | 'waiting_for_approval' | 'failed'; compensationError: string | null }
export interface Pool { id: string; companyId: string; code: string; name: Record<string, string>; members: number; rowVersion: number }
export interface PoolMember { memberId: string; poolId: string; poolCode: string; candidateId: string; name: string; city: string | null; skills: string[]; experience: string[]; reviewAt: string | null; addedAt: string }
export interface Page<T> { total: number; page: number; pageSize: number; items: T[] }

export const offersApi = {
  list: (applicationId: string | null, signal?: AbortSignal) => allNumbered<OfferRow, Page<OfferRow>>((ask) => requestJson('GET', `${base}/offers?${q({ applicationId, ...ask })}`, { ...(signal ? { signal } : {}) })),
  get: (id: string, signal?: AbortSignal) => requestJson<Offer>('GET', `${base}/offers/${enc(id)}`, { ...(signal ? { signal } : {}) }),
  create: (body: OfferWrite) => requestJson<Offer>('POST', `${base}/offers`, { body }),
  update: (id: string, body: OfferWrite) => requestJson<Offer>('PUT', `${base}/offers/${enc(id)}`, { body }),
  submit: (id: string, rowVersion: number) => requestJson<Offer>('POST', `${base}/offers/${enc(id)}/submit`, { body: { rowVersion } }),
  send: (id: string, rowVersion: number) => requestJson<Offer>('POST', `${base}/offers/${enc(id)}/send`, { body: { rowVersion } }),
  withdraw: (id: string, reason: string, rowVersion: number) => requestJson<Offer>('POST', `${base}/offers/${enc(id)}/withdraw`, { body: { reason, rowVersion } }),
  newVersion: (id: string, reason: string, rowVersion: number) => requestJson<Offer>('POST', `${base}/offers/${enc(id)}/new-version`, { body: { reason, rowVersion } }),
  countersign: (id: string, rowVersion: number) => requestJson<Offer>('POST', `${base}/offers/${enc(id)}/countersign`, { body: { rowVersion } }),
  prefill: (id: string, signal?: AbortSignal) => requestJson<HirePrefill>('GET', `${base}/offers/${enc(id)}/hire`, { ...(signal ? { signal } : {}) }),
  hire: (id: string, body: { hire: unknown; structureId: string | null; reasonCode: string | null; rowVersion: number }) => requestJson<HireOut>('POST', `${base}/offers/${enc(id)}/hire`, { body }),

  /** Tries the pay step of a hire again after it failed (the hire itself stands). */
  retryPay: (id: string, body: { hire: unknown; structureId: string | null; reasonCode: string | null; rowVersion: number }) => requestJson<{ compensation?: string }>('POST', `${base}/offers/${enc(id)}/compensation`, { body }),
  resend: (id: string, rowVersion: number) => requestJson<Offer>('POST', `${base}/offers/${enc(id)}/resend`, { body: { rowVersion } }),

  pools: (signal?: AbortSignal) => requestJson<{ items: Pool[] }>('GET', `${base}/talent-pools`, { ...(signal ? { signal } : {}) }),
  createPool: (body: { companyId: string; code: string; name: string }) => requestJson<Pool>('POST', `${base}/talent-pools`, { body }),
  members: (poolId: string, search: { skill?: string; role?: string; location?: string }, signal?: AbortSignal) =>
    requestJson<Page<PoolMember>>('GET', `${base}/talent-pools/${enc(poolId)}/members?${q(search)}`, { ...(signal ? { signal } : {}) }),
  addMember: (poolId: string, candidateId: string, reviewAt: string | null, note: string) => requestJson<unknown>('POST', `${base}/talent-pools/${enc(poolId)}/members`, { body: { candidateId, reviewAt, note } }),
  removeMember: (poolId: string, candidateId: string, reason: string) => requestJson<unknown>('POST', `${base}/talent-pools/${enc(poolId)}/members/${enc(candidateId)}/remove`, { body: { reason } }),
  search: (search: { skill?: string; role?: string; location?: string }, signal?: AbortSignal) => requestJson<Page<PoolMember>>('GET', `${base}/talent-search?${q(search)}`, { ...(signal ? { signal } : {}) }),
  erase: (candidateId: string, reason: string) => requestJson<{ erased: boolean }>('POST', `${base}/candidates/${enc(candidateId)}/erase`, { body: { reason } }),
};
