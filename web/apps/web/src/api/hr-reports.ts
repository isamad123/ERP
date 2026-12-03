// Hand-written client of the HR dashboard and the standard HR reports (slice S1.51b; FR-HRM-RPT-01, RPT-02, RPT-04). The server limits every answer to the caller's data scope
// and field security; counts are exact numbers and rates are exact decimal strings (never floats). The unit, branch and location names arrive in each row.
import { requestJson } from './client';

/** The filters a report or the dashboard takes; a value that is empty is left out of the address. */
export interface HrFilter {
  companyId?: string | undefined; asOf?: string | undefined; from?: string | undefined; to?: string | undefined; days?: string | number | undefined;
  unitId?: string | undefined; branchId?: string | undefined; locationId?: string | undefined; gradeId?: string | undefined; search?: string | undefined;
  status?: string | undefined; kind?: string | undefined; groupBy?: string | undefined; gender?: string | undefined; ageFrom?: string | number | undefined; ageTo?: string | number | undefined;
}

/** What opens the list behind a count: a report code and the filters that reproduce it. */
export interface Drill { code: string; query: Record<string, string | number> }

export interface UnitGroup { id: string | null; name: string | null; count: number; drill: Drill | null }
export interface GradeGroup extends UnitGroup { code: string | null }
export interface MonthBucket { month: string; from: string; to: string; joiners: number; exits: number; joinersDrill: Drill; exitsDrill: Drill }
export interface AgeBand { from: number | null; to: number | null; count: number; drill: Drill }
export interface LeaveType { code: string; unit: 'day' | 'hour'; people: number; balance: string }
export interface NextExpiry { employmentId: string; employeeNo: string; firstName: string; lastName: string | null; kind: 'contract_end' | 'probation_end'; endDate: string; daysToEnd: number; unitName: string | null }

export interface HrDashboard {
  asOf: string; from: string; to: string; today: string; days: number;
  tiles: {
    headcount: { total: number; drill: Drill; byUnit: { groups: UnitGroup[]; total: number }; byGrade: { groups: GradeGroup[]; total: number } };
    movements: { months: MonthBucket[]; joiners: number; exits: number };
    demographics: {
      total: number; gender: { male: number; female: number; other: number; maleDrill: Drill; femaleDrill: Drill };
      ageAvailable: boolean; ageBands: AgeBand[] | null; unknownAge: number | null;
    };
    attrition: {
      leavers: number; opening: number; closing: number; average: string; ratePercent: string | null; formula: string; openingAsOf: string; closingAsOf: string;
      leaversDrill: Drill; openingDrill: Drill; closingDrill: Drill;
    };
    leaveLiability: { available: false; reason: string } | { available: true; leaveYear: number | string; byType: LeaveType[]; valuation: LeaveValuation | null; valuationDrill: Drill; drill: Drill | null };
    expiries: { days: number; contractEnd: number; probationEnd: number; total: number; drill: Drill; contractDrill: Drill; probationDrill: Drill; next: NextExpiry[] };
  };
}

/** R-199, R-502: the leave liability value of the tile; money only when `amountsShown`, never a partial total. */
export interface LeaveValuation {
  tooLarge: boolean; people?: number; valued?: number; notPayable?: number; cannotValue?: number; amountsShown?: boolean; totals?: { currencyCode: string; amount: string }[] | null;
}

export type ReportRow = Record<string, string | number | boolean | null>;
export interface ReportPage { code: string; asOf: string | null; from: string | null; to: string | null; items: ReportRow[]; more: boolean; next: number | null; total: number | null; summary: Record<string, number> | null }

export interface CatalogueEntry {
  code: string; module: string; kind: 'report' | 'tile'; nameKey: string; descriptionKey: string; permission: string; api: string; filters: string[]; exportType: string;
  columns: string[] | null; needs: string | null;
}

export const HR_REPORT_CODES = ['employee_master', 'strength', 'movements', 'celebrations', 'document_expiry', 'expiries'] as const;
export type HrReportCode = (typeof HR_REPORT_CODES)[number];

/** The address query of the filters: only the values that are set. */
export const hrQuery = (values: Record<string, string | number | undefined | null>): string => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== null && v !== '').map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

export const hrReportsApi = {
  dashboard: (filter: HrFilter, signal?: AbortSignal) => requestJson<HrDashboard>('GET', `/api/hrm/hr-dashboard${hrQuery({ ...filter })}`, { signal }),
  catalogue: (signal?: AbortSignal) => requestJson<{ entries: CatalogueEntry[] }>('GET', '/api/hrm/report-catalogue', { signal }),
  report: (code: string, filter: HrFilter, paging: { limit: number; offset: number }, signal?: AbortSignal) =>
    requestJson<ReportPage>('GET', `/api/hrm/hr-reports/${encodeURIComponent(code)}${hrQuery({ ...filter, ...paging })}`, { signal }),
};
