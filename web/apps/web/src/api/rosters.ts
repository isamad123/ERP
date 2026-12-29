// Hand-written client of the roster, holiday and effective-shift services (slices S1.28a and S1.28b; contract "HR shift and roster API").
// Reads of rosters, roster days and shifts are the generated lists; everything that changes a roster goes through these routes. The server
// checks every request again; the screens show its answers as confirmed, never assumed.
import type { Roster } from '@erp/generated/api/hrm';
import { requestJson } from './client';

const enc = encodeURIComponent;

export interface RosterAssign { shiftId: string; employmentIds?: string[]; everyone?: boolean; from?: string; to?: string; replace?: boolean }
export interface DayChange { employmentId: string; workDate: string; dayType: 'working' | 'weekly_off' | 'holiday'; shiftId?: string; reason?: string; siteId?: string; clearSite?: boolean }
/** S1.100 (FR-HRM-ATT-07): what changes of a draft. A field that is not sent keeps its value; `wholeCompany` takes the unit away. */
export interface RosterChange { name?: string; orgUnitId?: string; wholeCompany?: boolean; periodStart?: string; periodEnd?: string }
/** The facts of a finding: the other roster of a double shift, or the rest found and the rest asked for (`RosterChecks.cs`; tests/WebAnswers/roster-checks.json is a real answer). */
export interface RosterFacts { otherRosterId?: string; restMinutes?: number; minimumMinutes?: number }
export interface RosterMessage { code: string; severity: 'error' | 'warning'; employmentId: string | null; date: string | null; detail: RosterFacts | null }
export interface RosterChecks { messages: RosterMessage[] }
export interface HijriDate { year: number; month: number; day: number }
export interface HolidayRow { id: string; calendarId: string; date: string; name: Record<string, string>; kind: string; isTentative: boolean; isOptional: boolean; hijri: HijriDate | null }
export interface HolidayList { companyId: string; calendarId: string | null; year: number; hijriOffsetDays: number; holidays: HolidayRow[] }
export interface ChoiceRow { holiday: HolidayRow; chosen: boolean; open: boolean }
export interface EmploymentHolidays { employmentId: string; calendarId: string | null; year: number; hijriOffsetDays: number; optionalLimit: number; optionalChosen: number; cutoffDays: number; mayChoose?: boolean; holidays: ChoiceRow[] }

export const rosterApi = {
  create: (body: { companyId: string; name: string; orgUnitId?: string | null; periodStart: string; periodEnd: string }) => requestJson<{ id: string; rowVersion: number }>('POST', '/api/hrm/rosters', { body }),
  read: (id: string) => requestJson<Roster>('GET', `/api/hrm/rosters/${enc(id)}`),
  change: (id: string, body: RosterChange & { rowVersion: number }) => requestJson<unknown>('PUT', `/api/hrm/rosters/${enc(id)}`, { body }),
  assign: (id: string, body: RosterAssign) => requestJson<{ people: number; created: number; kept: number; ownLeftOut?: boolean }>('POST', `/api/hrm/rosters/${id}/assign`, { body }),
  copyForward: (id: string, body: { name?: string; periodStart?: string }) => requestJson<{ id: string; ownLeftOut?: boolean }>('POST', `/api/hrm/rosters/${id}/copy-forward`, { body }),
  changeDays: (id: string, body: { changes: DayChange[]; reason?: string }) => requestJson<{ changed: number }>('PUT', `/api/hrm/rosters/${id}/days`, { body }),
  removeDay: (id: string, employmentId: string, workDate: string) => requestJson<unknown>('PUT', `/api/hrm/rosters/${id}/days`, { body: { changes: [{ employmentId, workDate, remove: true }] } }),
  checks: (id: string, signal?: AbortSignal) => requestJson<RosterChecks>('GET', `/api/hrm/rosters/${id}/checks`, { signal }),
  publish: (id: string, rowVersion: number) => requestJson<{ status: string; people: number }>('POST', `/api/hrm/rosters/${id}/publish`, { body: { rowVersion } }),
};

export const holidayApi = {
  list: (companyId: string, year: number, calendarId?: string, signal?: AbortSignal) =>
    requestJson<HolidayList>('GET', `/api/hrm/holidays?companyId=${enc(companyId)}&year=${year}${calendarId ? `&calendarId=${enc(calendarId)}` : ''}`, { signal }),
  forEmployment: (employmentId: string, year: number, signal?: AbortSignal) =>
    requestJson<EmploymentHolidays>('GET', `/api/hrm/employments/${employmentId}/holidays?year=${year}`, { signal }),
  choose: (employmentId: string, year: number, holidayIds: string[]) =>
    requestJson<EmploymentHolidays>('PUT', `/api/hrm/employments/${employmentId}/optional-holidays`, { body: { year, holidayIds } }),
};
