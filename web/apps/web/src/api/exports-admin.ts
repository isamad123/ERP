// Scheduled reports (S1.74b2; FR-ADM-OPS-10, R-1523) and the portable export of the whole customer (FR-ADM-DAT-09, R-1518); screens S1.74d3.
import { requestJson } from './client';
import { saveFile } from './exports';

const enc = encodeURIComponent;

/** What each file is made from. The form shows the columns and the company; search, sort, other filters and the language stay as they are (R-3041). */
export interface ScheduleDefinition { query?: Record<string, unknown> | null; search?: string | null; sort?: string | null; language?: string | null; columns?: string[]; labels?: Record<string, string> }
export interface ScheduleWrite {
  name: string; source: string; format: string; query: Record<string, unknown>; search: string | null; sort: string | null; language: string; columns: string[]; labels: Record<string, string>; companyId: string; recipients: string[];
  frequency: 'daily' | 'weekly' | 'monthly'; runTime: string; timeZone: string; weekday: number | null; monthDay: number | null; rowVersion: number | null;
}
export interface ReportSchedule {
  id: string; name: string; source: string; format: string; status: 'active' | 'paused'; ownerName: string | null; recipients: { userId: string; name: string | null; active?: boolean }[]; frequency: 'daily' | 'weekly' | 'monthly'; runTime: string;
  timeZone: string; weekday: number | null; monthDay: number | null; nextRunAt: string; lastRunAt: string | null; consecutiveFailures: number; pausedReason: string | null; failedRunsLast30Days: number;
  companyId: string; definition: ScheduleDefinition | null; rowVersion: number;
}
export interface ScheduleRun { id: string; scheduleId: string; recipientName: string | null; dueAt: string; status: 'queued' | 'delivered' | 'failed'; errorKey: string | null }

const schedules = '/api/itg/scheduled-reports';
export const schedulesApi = {
  list: () => requestJson<ReportSchedule[]>('GET', schedules),
  one: (id: string) => requestJson<ReportSchedule>('GET', `${schedules}/${enc(id)}`),
  create: (body: ScheduleWrite) => requestJson<ReportSchedule>('POST', schedules, { body }),
  change: (id: string, body: ScheduleWrite) => requestJson<ReportSchedule>('PUT', `${schedules}/${enc(id)}`, { body }),
  failures: () => requestJson<ScheduleRun[]>('GET', `${schedules}/failures`),
  runs: (id: string) => requestJson<ScheduleRun[]>('GET', `${schedules}/${enc(id)}/runs`),
  act: (id: string, action: 'pause' | 'resume') => requestJson<ReportSchedule>('POST', `${schedules}/${enc(id)}/${action}`),
  end: (id: string) => requestJson<unknown>('DELETE', `${schedules}/${enc(id)}`),
};

export interface PortableExport {
  id: string; status: 'approved' | 'queued' | 'running' | 'done' | 'failed' | 'expired'; requestedBy: string; reason: string; createdAt: string; finishedAt: string | null; expiresAt: string | null;
  manifestSha256: string | null; errorKey: string | null; parts: { number: number; name: string; size: number; sha256: string }[];
  /** What a finished copy does not hold, by area (`hrm.pay`, `cfg`) and reason; `whole`: nothing of the area is in it. */
  leftOut: { area: string; reason: string; whole: boolean }[];
  /** The attached files of a finished copy (G19); null for a copy made before they were part of it. */
  files: { count: number; bytes: number; lost: number; leftOut: { ownerType: string; reason: string; whole: boolean }[] } | null;
}
/** The closing of a customer who leaves (G19): from when their data can be deleted, what was said about the copy, and the copies that count because every file was downloaded. */
export interface PortableClosing { closed: boolean; closedAt: string | null; notBefore: string | null; state: 'received' | 'declined' | null; statedBy: string | null; statedAt: string | null; receivable: string[]; canState: boolean }
/** A copy that waits for a second person, read at the copy's own address, which is open when the licence is locked. */
export interface PortableWaiting { requestId: string; requestedByName: string | null; reason: string | null; mine: boolean; canApprove: boolean; approveProblem: string | null }

/** For a closed customer (G19): which roles there are, and those that wait for a second person. */
export interface CopyRights {
  mayGive: boolean; roles: { id: string; name: Record<string, string> }[];
  waiting: { requestId: string; requestedByName: string | null; person: Record<string, string> | null; role: Record<string, string> | null; reason: string | null; mine: boolean; canApprove: boolean; approveProblem: string | null }[];
}

const portable = '/api/itg/portable-exports';
export const portableApi = {
  list: () => requestJson<PortableExport[]>('GET', portable),
  waiting: () => requestJson<PortableWaiting[]>('GET', `${portable}/waiting`),
  ask: (reason: string) => requestJson<{ requestId: string }>('POST', portable, { body: { reason } }),
  /** Its own approval: it stays open when the licence is read-only or locked, as an exit must. */
  approve: (requestId: string, reason: string) => requestJson<unknown>('POST', `${portable}/approvals/${enc(requestId)}/approve`, { body: { reason } }),
  closing: () => requestJson<PortableClosing>('GET', `${portable}/closing`),
  received: (id: string, leftOutRead: boolean) => requestJson<PortableClosing>('POST', `${portable}/${enc(id)}/received`, { body: { leftOutRead } }),
  declined: (reason: string) => requestJson<PortableClosing>('POST', `${portable}/declined`, { body: { reason } }),
  rights: () => requestJson<CopyRights>('GET', `${portable}/rights`),
  give: (user: string, roleId: string, reason: string) => requestJson<{ outcome: string }>('POST', `${portable}/rights`, { body: { user, roleId, reason } }),
  approveRight: (requestId: string, reason: string) => requestJson<unknown>('POST', `${portable}/rights/${enc(requestId)}/approve`, { body: { reason } }),
  start: (id: string) => requestJson<PortableExport>('POST', `${portable}/${enc(id)}/start`),
  download: (id: string, part: { number: number; name: string }) => saveFile(`${portable}/${enc(id)}/parts/${part.number}`, part.name),
};
