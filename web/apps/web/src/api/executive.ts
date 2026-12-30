// Hand-written client of the executive workspace (slice S1.69c; FR-HRM-WSP-27 to -33). Every figure is the server's: aggregated over the caller's executive scope, with groups under the
// small-group floor already hidden (null), counts and amounts as exact decimal text and rates as decimal text with two places (never floats). Names and definitions are server text keys.
import { requestJson } from './client';
import { hrQuery } from './hr-reports';

export interface ExecDefinition {
  code: string; nameKey: string; definitionKey: string; source: string; measure: string; unit: string; values: string[]; rates: Record<string, [string, string]>;
  levels: string[]; individualReport: string | null; fieldClass: string | null; period: boolean; requirement: string;
}

/** The report and filters that list the people behind a figure (offered only to a caller who may open that report). */
export interface ExecIndividual { report: string; query: Record<string, string> }

/** The small groups of a figure taken together (the pool of groups under the floor, and groups beyond the listed ones): shown only whole, never split (R-1399). */
export interface ExecRest { people: number | null; suppressed: boolean; values: Record<string, string> | null; truncated: number }
export interface ExecGroup { key: string | null; name: Record<string, string> | null; people: number | null; suppressed: boolean; values: Record<string, string> | null; rates?: Record<string, string | null> | null }
export interface ExecCategory { key: string | null; people: number | null; suppressed: boolean }
export interface ExecLeaveType { leaveTypeCode: string; unit: string; people: number | null; suppressed: boolean; added: string | null; used: string | null; utilisation: string | null }
export interface ExecMonth { month: string; asOf: string; people: number | null; joiners: number | null; leavers: number | null; suppressed: boolean }

export interface ExecTile {
  code: string; nameKey: string; unit: string; definition: ExecDefinition; asOf: string; from: string | null; to: string | null; levels: string[]; individual: ExecIndividual | null;
  cacheable: boolean; available: boolean; reason?: string; people?: number | null; suppressed?: boolean; partial?: boolean; values?: Record<string, string> | null; rates?: Record<string, string | null> | null;
  breakdown?: { level: string; groups: ExecGroup[]; rest: ExecRest | null };
  categories?: { byGrade?: ExecCategory[]; byEmployeeType?: ExecCategory[]; byLeaveType?: ExecLeaveType[] };
  series?: ExecMonth[];
  /** What stands behind a pay figure: its pay periods, and the pay groups that have no finished payroll yet (a group under the floor is counted, not named). */
  about?: { currency: string | null; periods: { from: string; to: string }[]; periodEnds: string[]; notYetPaid: { companyId: string; code: string; name: Record<string, string> }[]; smallNotYetPaid: number } | null;
  /** One figure for each currency, when there is more than one: they are never added up. */
  byCurrency?: { currency: string; people: number; values: Record<string, string> }[];
}

export interface ExecMapTile { offered: boolean; reason?: string; companies?: string[]; eventLevelCompanies?: string[] }

export interface ExecDashboard { generatedAt: string; today: string; from: string; to: string; companyId: string | null; floor: number; tiles: ExecTile[]; map: ExecMapTile }

export interface ExecDrill {
  code: string; level: string; generatedAt: string; cacheable: false; available?: boolean; reason?: string; people?: number | null; floor?: number; unit?: string;
  suppressed?: boolean; partial?: boolean; groups?: ExecGroup[]; rest?: ExecRest | null; drill?: ExecIndividual;
}

export interface ExecMapAnswer {
  level: 'aggregated' | 'event'; generatedAt: string; floor: number;
  summary: { companyId: string; date: string; sites: { siteId: string; code: string | null; name: Record<string, string> | null }[]; bySite: { siteId: string | null; suppressed: boolean; punches?: number; people?: number; inside?: number; outside?: number; atFieldDuty?: number; exceptions?: number; sentLater?: number }[] };
}

export interface ExecFilter { companyId?: string | undefined; from?: string | undefined; to?: string | undefined; unitId?: string | undefined; locationId?: string | undefined; region?: string | undefined; codes?: string | undefined }

export const executiveApi = {
  dashboard: (filter: ExecFilter, signal?: AbortSignal) => requestJson<ExecDashboard>('GET', `/api/hrm/executive/dashboard${hrQuery({ ...filter })}`, { signal }),
  indicator: (code: string, level: string, filter: ExecFilter, signal?: AbortSignal) =>
    requestJson<ExecDrill>('GET', `/api/hrm/executive/indicators/${encodeURIComponent(code)}${hrQuery({ ...filter, level })}`, { signal }),
  definitions: (signal?: AbortSignal) => requestJson<{ definitions: ExecDefinition[] }>('GET', '/api/hrm/executive/definitions', { signal }),
  map: (companyId: string, purpose: string | undefined, signal?: AbortSignal) =>
    requestJson<ExecMapAnswer>('GET', `/api/hrm/executive/map${hrQuery({ companyId, purpose })}`, { signal }),
};
