// Client of project timesheets (slice S1.90; FR-HRM-ATT-22, FR-XM-05): the person's own weeks, the weeks sent, the reports and the lists of clients, projects and tasks. Hours are whole minutes.
import { requestJson } from './client';
import type { Names } from './workflow';

const enc = encodeURIComponent;
export type SheetStatus = 'draft' | 'submitted' | 'approved' | 'superseded' | 'cancelled';
export interface SheetEntry { date: string; projectId: string; taskId: string | null; billable: boolean; minutes: number; note: string | null }
export interface SheetTask { id: string; code: string; name: Names; open: boolean }
export interface SheetProject { id: string; code: string; name: Names; clientName: Names | null; firstDay: string | null; lastDay: string | null; billable: boolean; bookable: boolean; tasks: SheetTask[] }
export interface SheetDay { date: string; open: boolean; attendanceMinutes: number | null }
export interface Sheet { id: string; versionNo: number; status: SheetStatus; correctionReason: string | null; submittedAt: string | null; approvedAt: string | null; entries: SheetEntry[] }
export interface OwnSheet extends Sheet { rowVersion: number; returnNote: string | null; instanceId: string | null }
interface WeekBase { employmentId: string; weekStart: string; weekEnd: string; days: SheetDay[]; attendanceShown: boolean; before: SheetEntry[] | null; projects: SheetProject[] }
export interface MyWeekView extends WeekBase {
  enabled: boolean; companyId: string; employments: { id: string; employeeNo: string; companyId: string }[]; today: string; limits: { dayMinutes: number | null; weekMinutes: number | null };
  sheet: OwnSheet | null; versions: { id: string; versionNo: number; status: SheetStatus }[];
}
export interface SentWeekView extends WeekBase { employeeNo: string; name: string | null; sheet: Sheet }
export interface SentWeek { id: string; employmentId: string; employeeNo: string; name: string | null; weekStart: string; weekEnd: string; versionNo: number; status: SheetStatus; submittedAt: string | null; minutes: number; billableMinutes: number }
export interface Page<T> { total: number; offset: number; items: T[] }
export interface HoursLine { id: string | null; code: string | null; name: Names | string | null; period: string | null; periodEnd: string | null; minutes: number; billableMinutes: number; billableShare: number | null }
export interface Label { code: string; name: Names }
export interface EntryLine { id: string; timesheetId: string; date: string; employeeNo: string; name: string | null; project: Label; client: Label | null; task: Label | null; billable: boolean; minutes: number; note: string | null; approved: boolean }
export interface Report<T> extends Page<T> { minutes: number; billableMinutes: number; billableShare: number | null }

export interface ListRow { id: string; companyId: string; code: string; nameI18n: Names; isActive: boolean; rowVersion: number }
export interface ProjectRow extends ListRow { clientId: string | null; firstDay: string | null; lastDay: string | null; openTo: 'everyone' | 'members'; billableDefault: boolean }
export interface TaskRow extends ListRow { projectId: string }
export type ListKind = 'clients' | 'projects' | 'project-tasks';
export interface Member { employmentId: string; employeeNo: string; name: string | null }
export interface Members { projectId: string; rowVersion: number; people: Member[] }

export type Filter = Record<string, string | number | boolean | null | undefined>;
const query = (filter: Filter) => Object.entries(filter).filter(([, v]) => v !== undefined && v !== null && v !== '' && v !== false).map(([k, v]) => `${k}=${enc(String(v))}`).join('&');

const MY = '/api/hrm/my/timesheets/';
const SENT = '/api/hrm/timesheets';
export const timesheetsApi = {
  mine: (day: string, employmentId: string | undefined, signal?: AbortSignal) => requestJson<MyWeekView>('GET', `${MY}${enc(day)}?${query({ employmentId })}`, { signal }),
  save: (day: string, body: { employmentId: string; rowVersion: number | null; entries: SheetEntry[]; submit: boolean }) => requestJson<MyWeekView>('PUT', MY + enc(day), { body }),
  correct: (day: string, employmentId: string, reason: string) => requestJson<MyWeekView>('POST', `${MY}${enc(day)}/correction`, { body: { employmentId, reason } }),
  giveUp: (day: string, employmentId: string) => requestJson<MyWeekView>('POST', `${MY}${enc(day)}/give-up`, { body: { employmentId } }),
  withdraw: (instanceId: string) => requestJson<unknown>('POST', `/api/wf/instances/${enc(instanceId)}/withdraw`, { body: {} }),
  sent: (filter: Filter, signal?: AbortSignal) => requestJson<Page<SentWeek>>('GET', `${SENT}?${query(filter)}`, { signal }),
  week: (id: string, signal?: AbortSignal) => requestJson<SentWeekView>('GET', `${SENT}/${enc(id)}`, { signal }),
  hours: (filter: Filter, signal?: AbortSignal) => requestJson<Report<HoursLine>>('GET', `/api/hrm/timesheet-reports/hours?${query(filter)}`, { signal }),
  entries: (filter: Filter, signal?: AbortSignal) => requestJson<Report<EntryLine>>('GET', `/api/hrm/timesheet-reports/entries?${query(filter)}`, { signal }),
  /** Every row of a list of the company, page after page. */
  list: async <T extends ListRow>(kind: ListKind, companyId: string, signal?: AbortSignal): Promise<T[]> => {
    const rows: T[] = [];
    let after: string | null = null;
    do {
      const page: { items: T[]; next: string | null } = await requestJson('GET', `/api/hrm/timesheet-${kind}?${query({ companyId, limit: 200, after })}`, { signal });
      rows.push(...page.items);
      after = page.next;
    } while (after);
    return rows.sort((a, b) => a.code.localeCompare(b.code, 'en', { numeric: true }));
  },
  keep: (kind: ListKind, row: Partial<ProjectRow & TaskRow>) => requestJson<ListRow>(row.id ? 'PUT' : 'POST', `/api/hrm/timesheet-${kind}${row.id ? `/${enc(row.id)}` : ''}`, { body: row }),
  members: (projectId: string, signal?: AbortSignal) => requestJson<Members>('GET', `/api/hrm/timesheet-projects/${enc(projectId)}/members`, { signal }),
  setMembers: (projectId: string, employmentIds: string[], rowVersion: number) => requestJson<Members>('PUT', `/api/hrm/timesheet-projects/${enc(projectId)}/members`, { body: { employmentIds, rowVersion } }),
};
