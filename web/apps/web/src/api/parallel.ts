// Hand-written client of the parallel-run comparison tool (slice S1.62a; FR-HRM-PAY-35, GHR-06, FR-XM-32): comparisons of a locked pay run with the legacy payroll's figures, the legacy-file import,
// the differences with their hints, the report and the mappings. Every figure is the server's: amounts arrive as exact decimals and are shown as text through the money formatter, never worked out
// here; a person without the salary class gets no amount fields at all (and this client never fills them in).
import { requestJson, send, problemOf } from './client';
import { everyRow } from './every-page';

const base = '/api/hrm';
const enc = encodeURIComponent;

export const RUN_STATUSES = ['draft', 'imported', 'compared', 'signed_off', 'superseded'] as const;
export type RunStatus = (typeof RUN_STATUSES)[number];
export const DIFFERENCE_CLASSES = ['match', 'within_tolerance', 'amount_difference', 'rounding', 'only_legacy', 'only_ours', 'unmapped', 'unmatched_employee'] as const;
export type DifferenceClass = (typeof DIFFERENCE_CLASSES)[number];
export const HINT_CODES = ['employee_not_in_legacy', 'employee_not_in_run', 'component_one_side', 'joined_in_period', 'left_in_period', 'unpaid_leave', 'attendance_exceptions', 'arrears_line', 'loan_installment', 'no_mapping'] as const;
export type Amount = string | number;

export interface ParallelRun {
  id: string; companyId: string; payRunId: string; runNo: string | null; legacyLabel: string; periodStart: string; periodEnd: string; currencyCode: string; versionNo: number; compareNo: number;
  status: RunStatus; current: boolean; rowCount: number; fileId: string | null; importedBy: string | null; importedAt: string | null; comparedBy: string | null; comparedAt: string | null;
  signedOffBy: string | null; signedOffAt: string | null; supersededAt: string | null; tolerancePercent: Amount | null; toleranceSet: boolean; tolerance?: { amount?: Amount | null; percent?: Amount | null } | null;
  summary?: Record<string, unknown> | null; rowVersion: number;
}
export interface ImportMapping { employeeKey: string; componentCode: string; amount: string; currency?: string; delimiter?: string; sheet?: string }
export interface ImportReport {
  rows: number; errors: number; errorRows: { rowNo: number; field: string; key: string }[]; employees: number; unmatchedEmployees: number; unmatchedKeys: string[]; codes: number; unmappedCodes: number;
  unmappedCodeList: string[]; preview?: boolean; id?: string; versionNo?: number; status?: RunStatus;
}
export interface Hint { code: string; evidence: Record<string, unknown> }
export interface Difference {
  id: string; employmentId: string | null; employeeNo: string | null; employeeKey: string | null; componentId: string | null; componentCode: string | null; isNet: boolean; class: DifferenceClass;
  accepted: boolean; acceptedReason: string | null; acceptedBy: string | null; acceptedAt: string | null; assignedTo: string | null; comment: string | null; currencyCode: string; rowVersion: number;
  legacyAmount?: Amount | null; ourAmount?: Amount | null; difference?: Amount | null; hints?: Hint[];
}
export interface DifferencePage { id: string; compareNo: number; total: number; offset: number; limit: number; items: Difference[] }
export interface DifferenceFilter { class?: string | null; accepted?: boolean | null; unexplained?: boolean; offset?: number; limit?: number }
export interface Head {
  /** accepted: people whose differences outside the tolerance were accepted with a reason; never part of the matching share (G23). */
  employees: number; matching: number; withinTolerance: number; accepted: number; differing: number; matchingFraction: number | null; totalNetDifference: Amount | null;
  acceptedRows: number; acceptedNetDifference: Amount | null; unexplained: number; byClass: Record<string, number>;
}
export interface Report {
  run: ParallelRun; tolerance: { tolerancePercent: Amount | null; toleranceAmount?: Amount | null }; head: Head;
  byComponent: { componentId: string; code: string; rows: number; needAttention: number; unexplained: number; totalDifference: Amount | null }[];
  byUnit: { unitId: string; code: string; name: Record<string, string> | null; employees: number; unexplained: number }[];
  unexplained: Difference[]; unexplainedShown: number;
}
export interface Mapping {
  id: string; kind: 'component' | 'employee'; legacyCode: string; componentId: string | null; componentCode: string | null; employmentId: string | null; employeeNo: string | null; isNet: boolean;
  validFrom: string; validTo: string | null; rowVersion: number;
}
export interface MappingImportReport { rows: number; errors: number; errorRows: { rowNo: number; field: string; error: string }[]; created?: number }
export interface NewRun { payRunId: string; legacyLabel: string; toleranceAmount?: string; tolerancePercent?: string }
export interface RunChoice { id: string; runNo: string; companyId: string; status: string }

const q = (params: Record<string, string | number | boolean | null | undefined>) => {
  const parts = Object.entries(params).filter(([, v]) => v !== undefined && v !== null && v !== '').map(([k, v]) => `${k}=${enc(String(v))}`);
  return parts.length ? `?${parts.join('&')}` : '';
};
const post = <T,>(path: string, body?: unknown) => requestJson<T>('POST', path, body === undefined ? {} : { body });

async function upload<T>(path: string, form: FormData): Promise<T> {
  const response = await send('POST', path, { form });
  if (!response.ok) throw await problemOf(response);
  return (await response.json()) as T;
}

export const parallelApi = {
  runs: (companyId: string, signal?: AbortSignal) => requestJson<{ companyId: string; runs: ParallelRun[] }>('GET', `${base}/parallel-runs${q({ companyId })}`, { signal }),
  payRuns: async (companyId: string, signal?: AbortSignal): Promise<RunChoice[]> =>
    (await everyRow<RunChoice>('/api/hrm/pay-runs?sort=-runNo', signal)).filter((r) => r.companyId === companyId && ['locked', 'paid', 'posted', 'closed'].includes(r.status)),
  create: (input: NewRun) => post<ParallelRun>(`${base}/parallel-runs`, input),
  setTolerance: (id: string, amount: string | null, percent: string | null) => requestJson<ParallelRun>('PUT', `${base}/parallel-runs/${enc(id)}/tolerance`, { body: { amount, percent } }),
  importFile: (id: string, file: File, mapping: ImportMapping, preview: boolean) => {
    const form = new FormData();
    form.append('file', file);
    form.append('mapping', JSON.stringify(mapping));
    form.append('preview', preview ? 'true' : 'false');
    return upload<ImportReport>(`${base}/parallel-runs/${enc(id)}/import`, form);
  },
  compare: (id: string) => post<{ id: string; status: RunStatus; compareNo: number; differences: number; head: Head }>(`${base}/parallel-runs/${enc(id)}/compare`),
  differences: (id: string, f: DifferenceFilter, signal?: AbortSignal) =>
    requestJson<DifferencePage>('GET', `${base}/parallel-runs/${enc(id)}/differences${q({ class: f.class, accepted: f.accepted ?? undefined, unexplained: f.unexplained ? true : undefined, offset: f.offset, limit: f.limit })}`, { signal }),
  accept: (id: string, differenceIds: string[], reason: string, accepted: boolean) => post<unknown>(`${base}/parallel-runs/${enc(id)}/accept`, { differenceIds, reason, accepted }),
  assign: (id: string, differenceIds: string[], assignedTo: string | null, comment: string | null) => post<unknown>(`${base}/parallel-runs/${enc(id)}/assign`, { differenceIds, assignedTo, comment }),
  report: (id: string, signal?: AbortSignal) => requestJson<Report>('GET', `${base}/parallel-runs/${enc(id)}/report`, { signal }),
  signoffRequest: (id: string) => post<{ id: string; status: RunStatus; instanceId: string | null; openTaskIds: string[] }>(`${base}/parallel-runs/${enc(id)}/signoff-request`),
  mappings: (companyId: string, kind: string | null, signal?: AbortSignal) => requestJson<{ companyId: string; mappings: Mapping[] }>('GET', `${base}/parallel-mappings${q({ companyId, kind })}`, { signal }),
  addMapping: (input: { companyId: string; kind: string; legacyCode: string; target: string; validFrom: string }) => post<Mapping>(`${base}/parallel-mappings`, input),
  endMapping: (id: string, validTo: string | null) => post<Mapping>(`${base}/parallel-mappings/${enc(id)}/end`, validTo ? { validTo } : {}),
  importMappings: (companyId: string, file: File, preview: boolean) => {
    const form = new FormData();
    form.append('companyId', companyId);
    form.append('file', file);
    form.append('preview', preview ? 'true' : 'false');
    return upload<MappingImportReport>(`${base}/parallel-mappings/import`, form);
  },
};
