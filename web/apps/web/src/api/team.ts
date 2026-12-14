// Hand-written client of the manager portal, the workspaces and client availability (slice S1.26b; FR-HRM-SSP-02, -03, -10, GHR-09, GHR-12). The same endpoints serve every client; nothing here
// names the client. A request made for a team member is recorded with the signed-in manager as the acting user, and it always waits for a decision. Texts in answers are server keys.
import { requestJson } from './client';
import type { ChangeKind, ChangeMode, CodeName, ServiceKind } from './me';

export interface TeamMember {
  employmentId: string; employeeNo: string; name: string | null; nameLocal: string | null; companyId: string; status: string; employeeType: string; joiningDate: string;
  expectedEndDate: string | null; probationEnd: string | null;
}
export interface TeamPage { page: number; pageSize: number; total: number; items: TeamMember[] }
export type CalendarKind = 'holiday' | 'leave' | 'contract_end' | 'probation_end';
export interface CalendarEvent { kind: CalendarKind; date: string; employmentId?: string; employeeNo?: string; name?: string | null; tentative?: boolean; holidayName?: Record<string, string> }
export interface TeamCalendar { from: string; to: string; people: number; events: CalendarEvent[] }
export interface TeamRules { employmentId: string; employeeNo: string; kinds: { kind: ChangeKind; mode: ChangeMode }[]; contactKinds: string[]; addressKinds: string[]; relations: CodeName[]; maritalStatuses: CodeName[] }
export interface TeamRequestRow { id: string; type: 'change' | 'service'; kind: string; status: string; employmentId: string; employeeNo: string; createdAt: string; actedBy: string | null; requestNo: string | null }

export type WorkspaceCode = 'hr' | 'payroll';
export interface WorkspaceItemRow {
  source: string; kind: string; id: string; employeeNo: string | null; subject: string | null; owner: string; ownerUserId: string | null; mine: boolean; due: string | null; status: string; link: string; action: string | null;
  /** The company date the item began waiting (its age is worked out by the screen) and a short code with a text, such as the proof state of a change (slice S1.69b). */
  since?: string | null; detail?: string | null; ageDays?: number | null;
}

/** The manager's day view (slice S1.69a): the dashboard's one classification of the team, so a count equals its list. A contact is present only where field security shows it. */
export type DayStatus = 'present' | 'late' | 'absent' | 'on_leave' | 'on_duty' | 'not_yet_punched' | 'not_due' | 'not_scheduled' | 'no_policy';
export interface TeamDayItem {
  employmentId: string; employeeNo: string; name: string | null; status: DayStatus; shiftStart: string | null; firstPunch: string | null; contractEnd: string | null; probationEnd: string | null;
  contact?: { phone: string | null; email: string | null } | null;
}
export interface TeamDayTotals { headcount: number; scheduled: number; present: number; late: number; absent: number; onLeave: number; onDuty: number; notYetPunched: number; notDue: number; notScheduled: number; noPolicy: number }
export interface TeamDay { asOf: string; totals: TeamDayTotals; contractEndsSoon: number; probationEndsSoon: number; status: string | null; page: number; pageSize: number; total: number; items: TeamDayItem[] }

/** The HR workspace's workforce tiles (slice S1.69b): a tile the person has no right to is null, never zero. */
export interface WorkforceTiles {
  headcount: { total: number; link: string } | null;
  attendance: { asOf: string; headcount: number; present: number; late: number; absent: number; onLeave: number; onDuty: number; notYetPunched: number; link: string } | null;
  leave: { waiting: number; link: string } | null;
  exceptions: { open: number; link: string } | null;
  requests: { service: number; change: number } | null;
}
export interface WorkspacePage { workspace: WorkspaceCode; page: number; pageSize: number; total: number; sources: { code: string; total: number }[]; items: WorkspaceItemRow[] }
export interface FunctionRow { code: string; web: boolean }

const qs = (params: Record<string, string | number | undefined>) => {
  const q = Object.entries(params).filter(([, v]) => v !== undefined && v !== '').map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

export const teamApi = {
  members: (params: { search?: string; page?: number; pageSize?: number }, signal?: AbortSignal) => requestJson<TeamPage>('GET', '/api/hrm/team/members' + qs(params), { signal }),
  calendar: (params: { from?: string; to?: string }, signal?: AbortSignal) => requestJson<TeamCalendar>('GET', '/api/hrm/team/calendar' + qs(params), { signal }),
  requests: async (signal?: AbortSignal) => (await requestJson<{ items: TeamRequestRow[] }>('GET', '/api/hrm/team/requests', { signal })).items,
  serviceKinds: async (signal?: AbortSignal) => (await requestJson<{ items: ServiceKind[] }>('GET', '/api/hrm/team/service-kinds', { signal })).items,
  rules: (employmentId: string, signal?: AbortSignal) => requestJson<TeamRules>('GET', `/api/hrm/team/${employmentId}/change-rules`, { signal }),
  requestChange: (employmentId: string, body: { kind: ChangeKind; entityId?: string; proposed: Record<string, unknown> }) =>
    requestJson<{ id: string; status: string; instanceId: string | null }>('POST', `/api/hrm/team/${employmentId}/change-requests`, { body }),
  requestService: (employmentId: string, body: { kind: string; note?: string; language?: string }) =>
    requestJson<{ id: string; requestNo: string; status: string; actedBy: string }>('POST', `/api/hrm/team/${employmentId}/service-requests`, { body }),
  today: (params: { status?: string; page?: number; pageSize?: number }, signal?: AbortSignal) => requestJson<TeamDay>('GET', '/api/hrm/team/today' + qs(params), { signal }),
  workforce: (signal?: AbortSignal) => requestJson<WorkforceTiles>('GET', '/api/hrm/workspaces/hr/workforce', { signal }),
  workspace: (workspace: WorkspaceCode, params: { source?: string; page?: number; pageSize?: number }, signal?: AbortSignal) =>
    requestJson<WorkspacePage>('GET', `/api/hrm/workspaces/${workspace}` + qs(params), { signal }),
  functions: async (signal?: AbortSignal) => (await requestJson<{ items: FunctionRow[] }>('GET', '/api/hrm/me/functions', { signal })).items,
};
