// Hand-written client of the S1.73a instalment 2 services: job catalogue, restructure plans, bulk updates, ID cards and the main employment.
// The server checks every request again (permissions, data scope, approvals); the screens show what it answered.
import { requestJson } from './client';
import { everyRow } from './every-page';

export interface Row { id: string; rowVersion: number; status?: string; [key: string]: unknown }
export interface Page { items: Row[]; total?: number }
export interface RestructureImpact { impact: Record<string, unknown> }

export const posTools = {
  /** The generated lists answer 50 rows unless asked: these are read to their end (gap part G2). */
  list: async (path: string, signal?: AbortSignal): Promise<Page> => ({ items: await everyRow<Row>(path, signal) }),
  createJob: (body: { companyId: string; jobCode: string; title: string; description?: string }) => requestJson<Row>('POST', '/api/hrm/jobs', { body }),
  jobStatus: (id: string, status: string, rowVersion: number) => requestJson<Row>('POST', `/api/hrm/jobs/${id}/status`, { body: { status, rowVersion } }),
  createRestructure: (body: { companyId: string; name: string; effectiveDate: string; reasonCode: string; reason?: string }) => requestJson<Row>('POST', '/api/hrm/restructures', { body }),
  setSteps: (id: string, steps: { kind: string; plan: unknown }[]) => requestJson<Row>('PUT', `/api/hrm/restructures/${id}/steps`, { body: { steps } }),
  impact: (id: string, signal?: AbortSignal) => requestJson<RestructureImpact>('GET', `/api/hrm/restructures/${id}/impact`, { signal }),
  restructureAction: (id: string, action: 'submit' | 'cancel' | 'publish') => requestJson<unknown>('POST', `/api/hrm/restructures/${id}/${action}`, { body: {} }),
  createBulk: (body: { companyId: string; field: string; value?: string; clear?: boolean; kind: string; reasonCode: string; effectiveDate: string; reason?: string; selection: { mode: string; ids: string[] } }) =>
    requestJson<Row>('POST', '/api/hrm/bulk-updates', { body }),
  bulkAction: (id: string, action: 'submit' | 'cancel' | 'apply' | 'rollback', body: object = {}) => requestJson<unknown>('POST', `/api/hrm/bulk-updates/${id}/${action}`, { body }),
  /** The card in force of an employment, or none: at most one is `issued` (a database rule). */
  card: async (employmentId: string, signal?: AbortSignal) => (await requestJson<Page>('GET', `/api/hrm/id-cards?employmentId=${employmentId}&status=issued`, { signal })).items[0] ?? null,
  issueCard: (employmentId: string, language: string) => requestJson<Row>('POST', `/api/hrm/employments/${employmentId}/id-cards`, { body: { language } }),
  replaceCard: (id: string, language: string, reason: string) => requestJson<Row>('POST', `/api/hrm/id-cards/${id}/replace`, { body: { language, reason } }),
  endCard: (id: string, status: string, reason: string) => requestJson<Row>('POST', `/api/hrm/id-cards/${id}/end`, { body: { status, reason } }),
  makeMain: (employmentId: string, reason: string, rowVersion?: number) => requestJson<unknown>('POST', `/api/hrm/employments/${employmentId}/primary`, { body: { reason, rowVersion } }),
};
