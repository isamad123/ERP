// Hand-written client of the work-time trails (slice S1.81d, CR-199 Part B; contract "HR work-time trails API" in docs/registers/contracts.md). A position is answered only to the person
// themselves, to HR's one-day look and to a supervisor as far as the company's rules show the role; this client keeps none anywhere but in the memory of the query that asked for it.
import { requestJson } from './client';
import type { RuleCondition } from './sites';

export interface TrailGap { from: string; to: string; kind?: string }
export interface TrailPoint { capturedAt: string; latitude: number; longitude: number; accuracyM: number; mock: boolean; deviceRisk: boolean }
/** A session of one's own day or HR's look: every fact. */
export interface TrailDaySession {
  sessionId: string; openedAt: string; closedAt: string | null; closeReason: string | null; forgotten: boolean; pointsCount: number; refusedCount: number; points: TrailPoint[]; gaps: TrailGap[];
}
export interface TrailMap { tileUrl: string | null; attribution: string | null }
export interface MyTrailDay { employmentId: string; date: string; sessions: TrailDaySession[]; map: TrailMap }
export interface PersonTrailDay { employmentId: string; employeeNo: string; date: string; sessions: TrailDaySession[]; map: TrailMap }
/** A session as a supervisor's role sees it: a part the rules do not show is not there. */
export interface TeamSession {
  date: string; sessionId?: string; openedAt?: string; closedAt?: string | null; gaps?: TrailGap[]; line?: [number, number][][]; places?: { at: string; place: [number, number] }[];
}
export interface TeamTrail {
  employmentId: string; employeeNo: string; from: string; to: string; shows: { periods: boolean; route: boolean; times: boolean }; map: TrailMap; sessions: TeamSession[];
}

export interface TrailPerson { employmentId: string; employeeNo: string; name: string | null; state?: string }
export interface TrailPeople { date: string; total: number; people: TrailPerson[] }

export interface TrailViewer { role: string; reach: 'direct' | 'below'; periods: boolean; route: boolean; times: boolean; text?: Record<string, string> }
export interface TrailRules {
  id: string; versionNo: number; sampleIntervalMinutes: number; minMovementM: number; accuracyCeilingM: number; maxPointsPerDay: number; maxMinutesPerDay: number; graceMinutes: number; retentionDays: number;
  displayDelayMinutes: number; batteryFloorPercent: number | null; pauseAllowed: boolean; pausesPerDay: number | null; pauseMaxMinutes: number | null; approvalAbove: number | null;
  viewers: TrailViewer[]; protectedEmploymentIds: string[];
}
/** The number of somebody an answer holds; people the viewer may not read are not named (R-2332). */
export interface TrailNumber { employmentId: string; employeeNo: string }
export interface TrailPolicy { companyId: string; enabled: boolean; missing: string | null; changeWaiting: boolean; rules: TrailRules | null; protectedPeople: TrailNumber[] }
export type TrailRulesWrite = Partial<Omit<TrailRules, 'id' | 'versionNo' | 'viewers'>> & { companyId: string; viewers: TrailViewer[]; reason: string | null; basedOn: number };

export interface TrailNoticeText { language: string; title: string; body: string }
export interface TrailNoticeVersion {
  versionNo: number; status: 'draft' | 'published' | 'superseded'; publishedAt: string | null; whoSees: Record<string, string> | null; accepted: number; declined: number; withdrawn: number; texts: TrailNoticeText[];
}

export type TrailTarget = 'employees' | 'rule' | 'unit';
export interface TrailAssignment {
  id: string; seriesId: string; targetKind: TrailTarget; employmentIds: string[]; rule: { conditions: RuleCondition[] } | null; orgUnitId: string | null; unitName: Record<string, string> | null;
  includeSubUnits: boolean; peopleCount: number; reason: string; validFrom: string; validTo: string; state: 'planned' | 'active' | 'ended' | 'withdrawn'; current: boolean; changeWaiting: boolean; waitingPeople?: number; rowVersion: number;
}
export interface TrailAssignments { today: string; earliest: string; approvalAbove: number | null; truncated: boolean; items: TrailAssignment[]; people: TrailPerson[]; numbers: TrailNumber[] }
export interface TrailAssignmentWrite {
  companyId: string; targetKind: TrailTarget; employmentIds?: string[]; rule?: { conditions: RuleCondition[] }; orgUnitId?: string; includeSubUnits?: boolean; validFrom: string | null; validTo: string | null; reason: string; rowVersion?: number;
}
export interface TrailPreview { total: number; inAll?: number; notShown: number; includesYou: boolean; includesProtected: boolean; needsSecondPerson: boolean; people: TrailPerson[] }

export interface MyTrail {
  employmentId: string; companyId: string; recorded: boolean; why: string | null; assigned: boolean; assignedUntil: string | null;
  notice: { versionNo: number; language: string; title: string; body: string; whoSees: Record<string, string> | null; publishedAt: string | null } | null;
  viewers: TrailViewer[]; decision: string | null; decidedAt: string | null;
  rules: { sampleIntervalMinutes: number; minMovementM: number; accuracyCeilingM: number; retentionDays: number; batteryFloorPercent: number | null; pauseAllowed: boolean; pausesPerDay: number | null; pauseMaxMinutes: number | null } | null;
  session: { sessionId: string; openedAt: string; mustCloseAt: string } | null;
}
export type TrailDecision = 'accepted' | 'declined' | 'withdrawn';
export interface TrailUse { version: number; acknowledged: boolean; acknowledgedAt: string | null }

const BASE = '/api/hrm/trails';
const query = (values: Record<string, string | undefined>) => Object.entries(values).flatMap(([k, v]) => (v ? [`${k}=${encodeURIComponent(v)}`] : [])).join('&');
const get = <T,>(path: string, values: Record<string, string | undefined>, signal?: AbortSignal) => requestJson<T>('GET', `${BASE}${path}?${query(values)}`, { signal });
const post = <T = { status?: string }>(path: string, body: unknown) => requestJson<T>('POST', `${BASE}${path}`, { body });

export const trailsApi = {
  mine: (companyId: string, language: string, signal?: AbortSignal) => get<MyTrail>('/my', { companyId, language }, signal),
  myDay: (companyId: string, date: string | undefined, signal?: AbortSignal) => get<MyTrailDay>('/my/day', { companyId, date }, signal),
  decide: (body: { companyId: string; versionNo: number; language: string; decision: TrailDecision }) => post('/my/decision', body),
  people: (companyId: string, date: string | undefined, signal?: AbortSignal) => get<TrailPeople>('/people', { companyId, date }, signal),
  team: (q: { employmentId: string; from: string; to: string; purpose?: string | undefined }, signal?: AbortSignal) => get<TeamTrail>('/team', q, signal),
  person: (q: { employmentId: string; date: string; purpose: string }, signal?: AbortSignal) => get<PersonTrailDay>('/person', q, signal),
  use: (signal?: AbortSignal) => get<TrailUse>('/use', {}, signal),
  acknowledgeUse: (version: number, language: string) => post('/use/acknowledge', { version, language }),
  policy: (companyId: string, signal?: AbortSignal) => get<TrailPolicy>('/policy', { companyId }, signal),
  savePolicy: (body: TrailRulesWrite) => post<{ status?: string }>('/policy', body),
  notices: (companyId: string, signal?: AbortSignal) => get<{ noticeAfter: string | null; versions: TrailNoticeVersion[] }>('/notices', { companyId }, signal),
  draftNotice: (companyId: string, texts: TrailNoticeText[]) => post('/notices', { companyId, texts }),
  publishNotice: (companyId: string, versionNo: number) => post('/notices/publish', { companyId, versionNo }),
  assignments: (companyId: string, includeEnded: boolean, signal?: AbortSignal) => get<TrailAssignments>('/assignments', { companyId, includeEnded: includeEnded ? 'true' : undefined }, signal),
  preview: (body: TrailAssignmentWrite) => post<TrailPreview>('/assignments/preview', body),
  save: (id: string | null, body: TrailAssignmentWrite) => post(`/assignments${id ? `/${encodeURIComponent(id)}/change` : ''}`, body),
  end: (id: string, rowVersion: number) => post(`/assignments/${encodeURIComponent(id)}/end`, { rowVersion }),
};
