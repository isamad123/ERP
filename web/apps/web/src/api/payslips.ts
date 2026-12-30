// Hand-written client of payslips and the payroll reports (slice S1.40b; FR-HRM-PAY-28, FR-HRM-PAY-29, GHR-06). Every decision is the server's. Amounts arrive as JSON numbers of at most four
// decimals and are shown through the money formatter; a PDF is fetched as bytes and saved by the browser. A slip password is sent once and never read back; nothing here is kept in browser storage.
import type { ExceptionFilters, ExceptionPage } from './access';
import { problemOf, requestJson, send } from './client';
import { everyRow } from './every-page';

const enc = encodeURIComponent;
const qs = (params: Record<string, string | number | null | undefined>) => {
  const parts = Object.entries(params).filter(([, v]) => v !== null && v !== undefined && v !== '').map(([k, v]) => `${k}=${enc(String(v))}`);
  return parts.length > 0 ? `?${parts.join('&')}` : '';
};

export interface MySlip {
  id: string; employmentId: string; version: number; runNo: string; taxYear: number; periodNo: number; startDate: string; endDate: string; paymentDate: string; currencyCode: string;
  generatedAt: string; readAt: string | null; net?: number | null; provisional?: boolean;
}
export interface SlipDetail extends MySlip {
  status: string; language: string; gross: number; deductions: number;
  yearToDate: { gross: number; deductions: number; net: number; taxableIncome: number; tax: number; periods: number };
  deliveries: { attempt: number; channel: string; status: 'queued' | 'failed' | 'skipped' | string; reason: string | null; requestedBy: string | null; at: string }[];
}
export interface PasswordStatus { hasEmployment: boolean; rule: 'user_set' | 'id_digits_birth_year' | string; isSet: boolean; setAt: string | null; minLength: number; maxLength: number; protectorAvailable: boolean }
export interface RunSlipRow {
  resultId: string; employmentId: string; employeeNo: string;
  payslip: { id: string; version: number; generatedAt: string; readAt: string | null } | null;
  notice: { status: 'queued' | 'failed' | 'skipped' | string; reason: string | null; attempt: number; at: string } | null;
}
export interface RunSlips {
  runId: string; runStatus: string; canGenerate: boolean;
  summary: { results: number; generated: number; missing: number; noticesQueued: number; noticesSkipped: number };
  items: RunSlipRow[];
}
export interface ReportColumn { jsonName: string; fieldClass: string | null }
export interface ReportInfo { code: string; exportType: string; columns: ReportColumn[] }
export interface ReportAnswer {
  code: string; runId: string; runNo: string; runStatus: string; currencyCode: string; columns: ReportColumn[]; rows: Record<string, string | number | boolean | null>[];
  total: number; totals: Record<string, string | number | boolean | null>; hiddenRows: number;
}

export interface RunChoice { id: string; runNo: string; status: string; currencyCode: string }

export const payslipsApi = {
  /** The runs the person may read (the generated list of pay runs), to choose one for a report. */
  runs: async (signal?: AbortSignal) => ({ items: await everyRow<RunChoice>('/api/hrm/pay-runs?sort=-runNo', signal) }),
  mine: (signal?: AbortSignal) => requestJson<{ items: MySlip[] }>('GET', '/api/hrm/my/payslips', { signal }),
  detail: (id: string, signal?: AbortSignal) => requestJson<SlipDetail>('GET', `/api/hrm/payslips/${enc(id)}`, { signal }),
  /** The PDF as stored, or the password-protected copy, for the browser to save. */
  file: async (id: string, protectedCopy: boolean): Promise<Blob> => {
    const response = await send('GET', `/api/hrm/payslips/${enc(id)}/file${protectedCopy ? '?protected=true' : ''}`);
    if (!response.ok) throw await problemOf(response);
    return response.blob();
  },
  password: (signal?: AbortSignal) => requestJson<PasswordStatus>('GET', '/api/hrm/my/payslip-password', { signal }),
  setPassword: (password: string) => requestJson<{ isSet: boolean; setAt: string }>('PUT', '/api/hrm/my/payslip-password', { body: { password } }),
  runStatus: (runId: string, limit: number, offset: number, signal?: AbortSignal) => requestJson<RunSlips>('GET', `/api/hrm/pay-runs/${enc(runId)}/payslips${qs({ limit, offset })}`, { signal }),
  generate: (runId: string, regenerate: boolean) => requestJson<{ runId: string; jobRunId: string; regenerate: boolean }>('POST', `/api/hrm/pay-runs/${enc(runId)}/payslips`, { body: { regenerate } }),
  resend: (id: string) => requestJson<{ payslipId: string; attempt: number; status: string; reason: string | null }>('POST', `/api/hrm/payslips/${enc(id)}/resend`),
  reports: (signal?: AbortSignal) => requestJson<{ reports: ReportInfo[] }>('GET', '/api/hrm/payroll-reports', { signal }),
  report: (code: string, runId: string, limit: number, offset: number, signal?: AbortSignal) =>
    requestJson<ReportAnswer>('GET', `/api/hrm/payroll-reports/${enc(code)}${qs({ runId, limit, offset })}`, { signal }),
  exceptions: (filters: ExceptionFilters, signal?: AbortSignal) => requestJson<ExceptionPage>('GET', `/api/hrm/pay/exceptions${qs({ ...filters })}`, { signal }),
};
