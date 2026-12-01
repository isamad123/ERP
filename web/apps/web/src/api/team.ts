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
  workspace: (workspace: WorkspaceCode, params: { source?: string; page?: number; pageSize?: number }, signal?: AbortSignal) =>
    requestJson<WorkspacePage>('GET', `/api/hrm/workspaces/${workspace}` + qs(params), { signal }),
  functions: async (signal?: AbortSignal) => (await requestJson<{ items: FunctionRow[] }>('GET', '/api/hrm/me/functions', { signal })).items,
};
