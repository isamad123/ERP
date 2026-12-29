// Hand-written client of the leave reports (slice S1.33b Build item 9; FR-HRM-LVE-10, FR-HRM-RPT-05, FR-HRM-GHR-06). The server limits every answer to the caller's data scope;
// ids of units and leave types are resolved by the screen. No answer carries pay or salary.
import { requestJson } from './client';

export interface LeaveReportInfo { code: string; exportType: string; columns: string[] }
export interface LeaveReportFilter {
  companyId?: string | undefined; unitId?: string | undefined; employmentId?: string | undefined; leaveTypeId?: string | undefined; leaveYear?: string | undefined;
  from?: string | undefined; to?: string | undefined; search?: string | undefined; status?: string | undefined;
}
export type LeaveReportRow = Record<string, string | number | boolean | null>;
export type LeaveReportGroup = Record<string, string | number | null>;
export interface LeaveReportPage {
  code: string; from: string | null; to: string | null; items: LeaveReportRow[]; more: boolean; next: number | null; total: number;
  summary: { groups: LeaveReportGroup[] };
}

export interface LeaveValueUnits { code: string; unit: string; balance: string; payable: string }
export interface LeaveValueItem {
  employmentId: string; employeeNo: string; name: string; status: 'valued' | 'not_payable' | 'cannot_value'; reasonKey: string | null; currencyCode: string | null;
  amount: string | null; units: LeaveValueUnits[];
}
export interface LeaveValueSummary {
  tooLarge: boolean; notAvailable?: boolean; mostPeople?: number; people?: number; valued?: number; notPayable?: number; cannotValue?: number; amountsShown?: boolean;
  totals?: { currencyCode: string; amount: string }[] | null;
}
export interface LeaveValuePage { code: string; items: LeaveValueItem[]; more: boolean; next: number | null; total: number | null; summary: LeaveValueSummary }

export const LEAVE_REPORT_CODES = ['balance_summary', 'leave_taken', 'pending_requests'] as const;
export type LeaveReportCode = (typeof LEAVE_REPORT_CODES)[number];

const query = (values: Record<string, string | number | undefined | null>) => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== null && v !== '').map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

const BASE = '/api/hrm/leave/reports';

export const leaveReportsApi = {
  reports: (signal?: AbortSignal) => requestJson<{ reports: LeaveReportInfo[] }>('GET', BASE, { signal }),
  report: (code: string, filter: LeaveReportFilter, paging: { limit: number; offset: number }, signal?: AbortSignal) =>
    requestJson<LeaveReportPage>('GET', `${BASE}/${encodeURIComponent(code)}${query({ ...filter, ...paging })}`, { signal }),
  /** The value of unused leave (R-199): the people of the balance summary under the same filters, each valued or listed with the reason. */
  liability: (filter: LeaveReportFilter, paging: { limit: number; offset: number }, signal?: AbortSignal) =>
    requestJson<LeaveValuePage>('GET', `/api/hrm/leave/liability${query({ ...filter, ...paging })}`, { signal }),
};
