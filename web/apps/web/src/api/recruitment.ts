// Hand-written client of recruitment part a (slice S1.66a; FR-HRM-REC-01 to -04, FR-XM-32): requisitions with their vacancy check and approval, postings and their screening
// questions, candidates and applications. Every rule (the check, the route, the knockout) is the server's; these screens only send and show.
import { allNumbered } from './every-page';
import { requestJson } from './client';

const base = '/api/hrm/recruitment';
const enc = encodeURIComponent;
const q = (params: Record<string, string | number | boolean | null | undefined>) =>
  Object.entries(params).filter(([, v]) => v !== null && v !== undefined && v !== '').map(([k, v]) => `${k}=${enc(String(v))}`).join('&');

export type RequisitionStatus = 'draft' | 'pending' | 'approved' | 'rejected' | 'open' | 'filled' | 'closed' | 'cancelled';
export interface BudgetCheck { result: 'ok' | 'no_vacancy' | 'no_budget'; budget: number | null; filled: number; reserved: number; asked: number; exceptionNeeded: boolean }
export interface Requisition {
  id: string; companyId: string; requisitionNo: string; positionId: string | null; orgUnitId: string; gradeId: string | null; locationId: string | null; jobTitle: string; employmentType: string | null;
  headcount: number; neededBy: string | null; justification: string | null; budgetCheck: BudgetCheck | null; exceptionReason: string | null; hiringManagerEmploymentId: string | null;
  recruiterUserId: string | null; workflowInstanceId: string | null; submittedAt: string | null; decidedAt: string | null; endReason: string | null; status: RequisitionStatus; rowVersion: number;
}
export interface RequisitionWrite {
  companyId?: string; positionId?: string | null; orgUnitId?: string | null; jobTitle?: string; employmentType?: string | null; headcount?: number; neededBy?: string | null; justification?: string | null; rowVersion?: number;
}
export interface Page<T> { total: number; page: number; pageSize: number; items: T[] }
export interface QuestionOut { id: string; sortOrder: number; kind: string; required: boolean; text: Record<string, string>; options: { code: string; label: Record<string, string> }[] | null; knockout: { op: string; value: unknown } | null }
export interface Posting {
  id: string; companyId: string; requisitionId: string; publicId: string; title: string; description: string; orgUnitId: string; locationId: string | null; employmentType: string | null;
  templateCode: string | null; language: string; opensAt: string | null; closesAt: string | null; status: 'draft' | 'published' | 'closed'; rowVersion: number; applications: number; questions: QuestionOut[];
}
export interface PostingRow { id: string; companyId: string; requisitionId: string; publicId: string; title: string; status: string; language: string; opensAt: string | null; closesAt: string | null; publishedAt: string | null; rowVersion: number; applications: number; toReview: number }
export interface QuestionIn { kind: string; required: boolean; text: Record<string, string>; options?: { code: string; label: Record<string, string> }[]; knockout?: { op: string; value: unknown } | null }
export interface Candidate {
  id: string; firstName?: string; lastName?: string; email?: string; phone?: string | null; city?: string | null; nationalIdKind?: string | null; nationalIdLast4?: string | null;
  profile?: { education?: string[]; experience?: string[]; skills?: string[] } | null; source: string | null; lastAppliedAt: string | null; anonymisedAt?: string | null; applications?: number;
  applicationsInView?: { id: string; postingId: string; postingTitle: string; status: string; submittedAt: string; reviewNeeded: boolean }[];
  consents?: { kind: string; action: string; noticeVersion: string; givenAt: string; expiresAt: string | null; channel: string }[];
}
export interface ApplicationRow {
  id: string; companyId: string; candidateId: string; postingId: string; postingTitle: string | null; submittedAt: string; status: string; reviewNeeded: boolean;
  knockout: { questionId: string; reason: string }[] | null; dispositionReason: string | null; rowVersion: number; candidate?: { id: string; firstName?: string; lastName?: string };
}
export interface ApplicationDetail extends ApplicationRow {
  candidate?: Candidate & { id: string };
  answers?: { id: string; questionId: string; kind: string; question: Record<string, string>; value: unknown; fileId: string | null }[];
  files?: { id: string; kind: string | null; fileName: string; contentType: string; sizeBytes: number; status: string }[];
}

export const recruitmentApi = {
  /** Colleagues for a hiring manager or an interview panel: name and number of current employees, for whoever manages requisitions or interviews of the company (R-3266). */
  people: async (companyId: string, search: string, signal?: AbortSignal) =>
    (await requestJson<{ items: { employmentId: string; employeeNo: string; name: string }[] }>('GET', `${base}/people?${q({ companyId, search })}`, { ...(signal ? { signal } : {}) })).items
      .map((p) => ({ id: p.employmentId, label: p.name || p.employeeNo, detail: p.employeeNo })),
  requisitions: (companyId: string, status: string | null, signal?: AbortSignal) =>
    allNumbered<Requisition, Page<Requisition>>((ask) => requestJson('GET', `${base}/requisitions?${q({ companyId, status, ...ask })}`, { ...(signal ? { signal } : {}) })),
  requisition: (id: string, signal?: AbortSignal) => requestJson<Requisition>('GET', `${base}/requisitions/${enc(id)}`, { ...(signal ? { signal } : {}) }),
  createRequisition: (body: RequisitionWrite) => requestJson<Requisition>('POST', `${base}/requisitions`, { body }),
  updateRequisition: (id: string, body: RequisitionWrite) => requestJson<Requisition>('PUT', `${base}/requisitions/${enc(id)}`, { body }),
  check: (id: string) => requestJson<BudgetCheck>('GET', `${base}/requisitions/${enc(id)}/check`),
  submit: (id: string, rowVersion: number, exceptionReason: string | null) => requestJson<Requisition>('POST', `${base}/requisitions/${enc(id)}/submit`, { body: { rowVersion, exceptionReason } }),
  cancelRequisition: (id: string, rowVersion: number, reason: string) => requestJson<Requisition>('POST', `${base}/requisitions/${enc(id)}/cancel`, { body: { rowVersion, reason } }),
  closeRequisition: (id: string, rowVersion: number, reason: string) => requestJson<Requisition>('POST', `${base}/requisitions/${enc(id)}/close`, { body: { rowVersion, reason } }),

  postings: (companyId: string, signal?: AbortSignal) => allNumbered<PostingRow, Page<PostingRow>>((ask) => requestJson('GET', `${base}/postings?${q({ companyId, ...ask })}`, { ...(signal ? { signal } : {}) })),
  posting: (id: string, signal?: AbortSignal) => requestJson<Posting>('GET', `${base}/postings/${enc(id)}`, { ...(signal ? { signal } : {}) }),
  createPosting: (body: { requisitionId: string; title?: string; description?: string; templateCode?: string; language?: string; closesAt?: string | null }) => requestJson<Posting>('POST', `${base}/postings`, { body }),
  updatePosting: (id: string, body: { title?: string; description?: string; language?: string; closesAt?: string | null; rowVersion: number }) => requestJson<Posting>('PUT', `${base}/postings/${enc(id)}`, { body }),
  setQuestions: (id: string, rowVersion: number, questions: QuestionIn[]) => requestJson<Posting>('PUT', `${base}/postings/${enc(id)}/questions`, { body: { rowVersion, questions } }),
  publish: (id: string, rowVersion: number) => requestJson<Posting>('POST', `${base}/postings/${enc(id)}/publish`, { body: { rowVersion } }),
  unpublish: (id: string, rowVersion: number) => requestJson<Posting>('POST', `${base}/postings/${enc(id)}/unpublish`, { body: { rowVersion } }),
  closePosting: (id: string, rowVersion: number) => requestJson<Posting>('POST', `${base}/postings/${enc(id)}/close`, { body: { rowVersion } }),

  candidates: (companyId: string, search: string, signal?: AbortSignal) => requestJson<Page<Candidate>>('GET', `${base}/candidates?${q({ companyId, search, pageSize: 100 })}`, { ...(signal ? { signal } : {}) }),
  candidate: (id: string, signal?: AbortSignal) => requestJson<Candidate>('GET', `${base}/candidates/${enc(id)}`, { ...(signal ? { signal } : {}) }),
  revealId: (id: string) => requestJson<{ kind: string | null; value: string | null }>('POST', `${base}/candidates/${enc(id)}/national-id/reveal`, { body: {} }),
  applications: (companyId: string, reviewNeeded: boolean, signal?: AbortSignal) =>
    allNumbered<ApplicationRow, Page<ApplicationRow>>((ask) => requestJson('GET', `${base}/applications?${q({ companyId, reviewNeeded: reviewNeeded ? true : null, ...ask })}`, { ...(signal ? { signal } : {}) })),
  application: (id: string, signal?: AbortSignal) => requestJson<ApplicationDetail>('GET', `${base}/applications/${enc(id)}`, { ...(signal ? { signal } : {}) }),
  review: (id: string, decision: 'keep' | 'reject', reason: string, rowVersion: number) => requestJson<ApplicationRow>('POST', `${base}/applications/${enc(id)}/review`, { body: { decision, reason, rowVersion } }),
};

/** A resume or document of an application, as the kernel serves it once its scan passed (403/404 otherwise). */
export async function applicationFile(fileId: string): Promise<Blob> {
  const { send, problemOf } = await import('./client');
  const response = await send('GET', `/api/doc/attachments/${enc(fileId)}/content`);
  if (!response.ok) throw await problemOf(response);
  return await response.blob();
}
