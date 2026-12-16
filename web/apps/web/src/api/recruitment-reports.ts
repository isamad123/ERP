// Hand-written client of the recruitment analytics and the typed costs of hiring (slice S1.66d item 21; FR-HRM-REC-14): reports under /api/hrm/recruitment/reports/{code}, costs under a
// requisition. Every figure, rate and amount comes from the server as exact text; nothing here counts or divides.
import { requestJson } from './client';

const base = '/api/hrm/recruitment';
const enc = encodeURIComponent;
const q = (params: Record<string, string | number | null | undefined>) =>
  Object.entries(params).filter(([, v]) => v !== null && v !== undefined && v !== '').map(([k, v]) => `${k}=${enc(String(v))}`).join('&');

export const REPORT_CODES = ['time_to_fill', 'time_in_stage', 'sources', 'offer_acceptance', 'pipeline_conversion', 'cost_per_hire'] as const;
export type ReportCode = (typeof REPORT_CODES)[number];
export type Cell = string | number | boolean | null;
export interface ReportOut { code: string; columns: string[]; items: Record<string, Cell>[]; more: boolean; next: number | null; total: number; summary: Record<string, unknown> | null }
export interface CostRow { id: string; kind: string; amount: string; currencyCode: string; incurredOn: string; note: string | null; rowVersion: number }
export interface CostList { requisitionId: string; items: CostRow[]; totals: { currencyCode: string; amount: string }[] }

export const reportsApi = {
  run: (code: ReportCode, filter: { companyId?: string | null; from?: string | null; to?: string | null; offset?: number }, signal?: AbortSignal) =>
    requestJson<ReportOut>('GET', `${base}/reports/${code}?${q({ companyId: filter.companyId, from: filter.from, to: filter.to, offset: filter.offset ?? 0, limit: 100 })}`, { ...(signal ? { signal } : {}) }),
  costs: (requisitionId: string, signal?: AbortSignal) => requestJson<CostList>('GET', `${base}/requisitions/${enc(requisitionId)}/costs`, { ...(signal ? { signal } : {}) }),
  addCost: (requisitionId: string, body: { kind: string; amount: string; incurredOn: string; note: string | null }) => requestJson<CostRow>('POST', `${base}/requisitions/${enc(requisitionId)}/costs`, { body }),
  removeCost: (requisitionId: string, costId: string) => requestJson<unknown>('POST', `${base}/requisitions/${enc(requisitionId)}/costs/${enc(costId)}/remove`, { body: {} }),
};
