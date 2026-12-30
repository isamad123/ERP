// Hand-written client of the performance services (slice S1.49a; FR-HRM-PRF-01, FR-HRM-PRF-02, GHR-02, FR-XM-32): review cycles with their participants, goals with versions, cascade and
// progress. Weights and progress are fractions from 0 to 1 on the wire (the screens show percents); a change carries the row version it read. Texts in answers are server keys.
import { byOffset } from './every-page';
import { requestJson } from './client';

const enc = encodeURIComponent;
const q = (params: Record<string, string | undefined>): string => {
  const parts = Object.entries(params).filter(([, v]) => v !== undefined && v !== '').map(([k, v]) => `${k}=${enc(v as string)}`);
  return parts.length ? `?${parts.join('&')}` : '';
};

export type CycleType = 'annual' | 'half_yearly' | 'quarterly' | 'continuous';
export type CycleStatus = 'draft' | 'goal_setting' | 'in_progress' | 'reviewing' | 'closed';
export type ReviewType = 'self' | 'manager' | 'skip_level' | 'peer' | '360';
export type PhaseKey = 'goal_setting' | 'self_review' | 'manager_review' | 'calibration_input' | 'sign_off';
export type Phases = Record<PhaseKey, string>;
export type ParticipantStatus = 'not_started' | 'goals_set' | 'self_review' | 'manager_review' | 'signed_off' | 'excluded';
export type Framework = 'kpi' | 'okr' | 'scorecard';
export type Direction = 'higher' | 'lower' | 'none';
export type GoalStatus = 'draft' | 'agreed' | 'in_progress' | 'achieved' | 'partially_achieved' | 'missed' | 'cancelled';
export type GoalLevel = 'person' | 'unit' | 'company';
export type RuleAttribute = 'unit' | 'grade' | 'employee_type' | 'branch' | 'location';
export type RuleOperator = 'in' | 'not_in' | 'equals';

export interface RuleCondition { attribute: RuleAttribute; operator: RuleOperator; values: string[]; field?: string; subUnits?: boolean }
export interface EligibilityRule { conditions: RuleCondition[] }

export interface Cycle {
  id: string; companyId: string; name: string; cycleType: CycleType; periodStart: string; periodEnd: string; formId: string | null; eligibilityRule: EligibilityRule; phases: Phases;
  reviewTypes: ReviewType[]; status: CycleStatus; openedAt: string | null; closedAt: string | null; participants: number; rowVersion: number;
}
export interface CycleDetail { cycle: Cycle; participantsByStatus: Partial<Record<ParticipantStatus, number>>; minRespondents: number }
export interface CycleBody {
  companyId?: string; name?: string; cycleType?: CycleType; periodStart?: string; periodEnd?: string; formId?: string | null; eligibilityRule?: EligibilityRule; phases?: Phases; reviewTypes?: ReviewType[];
  rowVersion?: number;
}

export interface MyCycle {
  cycleId: string; companyId: string; /** For whom beyond single persons the caller may make goals. */ goalLevels: ('company' | 'unit')[];
  name: string; cycleType: CycleType; periodStart: string; periodEnd: string; status: CycleStatus; phases: Phases; participantId: string | null; employmentId: string | null;
  participantStatus: ParticipantStatus | null; goalsByStatus: Partial<Record<GoalStatus, number>>; teamSize: number;
}
export interface MyPerformance { employments: { id: string; employeeNo: string | null }[]; cycles: MyCycle[] }

export interface Participant {
  id: string; employmentId: string; employeeNo: string | null; name: string | null; managerEmploymentId: string | null; managerName: string | null; status: ParticipantStatus; source: string;
  reason: string | null; rowVersion: number;
}
export interface PersonRef { employmentId: string; employeeNo: string | null; name: string | null }
export interface GenerateAnswer { preview: boolean; eligible: number; added: number; alreadyIn: number; leftOut: number; people: PersonRef[] }

export interface GoalTarget { value: number | null; unit: string | null; direction: Direction; start?: number | null }
export interface Goal {
  id: string; cycleId: string; ownerEmploymentId: string | null; ownerNo: string | null; ownerName: string | null; orgUnitId: string | null; orgUnitName: Record<string, string> | null; level: GoalLevel; parentGoalId: string | null;
  framework: Framework; title: string; description: string | null; weight: number; target: GoalTarget; actual: { value: number | null } | null; dueDate: string | null; perspective: string | null;
  versionNo: number; previousGoalId: string | null; progress: number | null; status: GoalStatus; waiting: boolean; approvedAt: string | null; pendingVersionId: string | null; children: number; rowVersion: number;
}
export interface GoalDetail {
  goal: Goal; parent: { id: string; title: string; weight: number } | null; versions: { id: string; versionNo: number; status: GoalStatus; approvedAt: string | null; supersededAt: string | null }[]; canManage: boolean;
}
export interface GoalBody {
  cycleId?: string; ownerEmploymentId?: string; orgUnitId?: string; companyGoal?: boolean; framework?: Framework; title?: string; description?: string; weight?: number; target?: GoalTarget; dueDate?: string;
  perspective?: string; rowVersion?: number;
}
export interface CascadeChild { ownerEmploymentId?: string; orgUnitId?: string; title: string; description?: string; weight: number; target: GoalTarget; dueDate?: string }
export interface ProgressBody { progress?: number; actual?: number; comment?: string; fileIds?: string[] }
export interface ProgressUpdate { id: string; progress: number | null; actual: { value: number | null } | null; comment: string | null; fileIds: string[]; createdAt: string; createdBy: string | null }

const base = '/api/hrm/performance';

export const performanceApi = {
  my: (signal?: AbortSignal) => requestJson<MyPerformance>('GET', `${base}/my`, { signal }),
  cycles: async (status?: string, signal?: AbortSignal) => (await requestJson<{ items: Cycle[] }>('GET', `${base}/cycles${q({ status })}`, { signal })).items,
  cycle: (id: string, signal?: AbortSignal) => requestJson<CycleDetail>('GET', `${base}/cycles/${enc(id)}`, { signal }),
  createCycle: (body: CycleBody) => requestJson<Cycle>('POST', `${base}/cycles`, { body }),
  updateCycle: (id: string, body: CycleBody) => requestJson<Cycle>('PUT', `${base}/cycles/${enc(id)}`, { body }),
  cycleAction: (id: string, action: 'open' | 'advance' | 'close', rowVersion: number) => requestJson<Cycle>('POST', `${base}/cycles/${enc(id)}/${action}`, { body: { rowVersion } }),
  participants: (cycleId: string, signal?: AbortSignal) => byOffset<Participant>((offset) => requestJson('GET', `${base}/cycles/${enc(cycleId)}/participants?limit=500&offset=${offset}`, { signal }), 500),
  generate: (cycleId: string, preview: boolean) => requestJson<GenerateAnswer>('POST', `${base}/cycles/${enc(cycleId)}/participants/generate`, { body: { preview } }),
  addParticipant: (cycleId: string, employmentId: string, reason: string) => requestJson<Participant>('POST', `${base}/cycles/${enc(cycleId)}/participants`, { body: { employmentId, reason } }),
  setParticipant: (id: string, action: 'exclude' | 'include', reason: string, rowVersion: number) =>
    requestJson<Participant>('POST', `${base}/participants/${enc(id)}/${action}`, { body: { reason, rowVersion } }),
  goals: async (params: { cycleId: string; view?: 'mine' | 'team' | 'shared'; employmentId?: string; orgUnitId?: string }, signal?: AbortSignal) =>
    byOffset<Goal>((offset) => requestJson('GET', `${base}/goals${q({ ...params, limit: '500', offset: String(offset) })}`, { signal }), 500),
  goal: (id: string, signal?: AbortSignal) => requestJson<GoalDetail>('GET', `${base}/goals/${enc(id)}`, { signal }),
  tree: async (cycleId: string, signal?: AbortSignal) => (await requestJson<{ items: Goal[] }>('GET', `${base}/cycles/${enc(cycleId)}/goal-tree`, { signal })).items,
  createGoal: (body: GoalBody) => requestJson<Goal>('POST', `${base}/goals`, { body }),
  updateGoal: (id: string, body: GoalBody) => requestJson<Goal>('PUT', `${base}/goals/${enc(id)}`, { body }),
  cascade: (id: string, children: CascadeChild[]) => requestJson<unknown>('POST', `${base}/goals/${enc(id)}/cascade`, { body: { children } }),
  submit: (id: string, rowVersion: number) => requestJson<unknown>('POST', `${base}/goals/${enc(id)}/submit`, { body: { rowVersion } }),
  newVersion: (id: string, body: GoalBody) => requestJson<unknown>('POST', `${base}/goals/${enc(id)}/versions`, { body }),
  cancelGoal: (id: string, rowVersion: number) => requestJson<unknown>('POST', `${base}/goals/${enc(id)}/cancel`, { body: { rowVersion } }),
  recordProgress: (id: string, body: ProgressBody) => requestJson<unknown>('POST', `${base}/goals/${enc(id)}/progress`, { body }),
  progress: async (id: string, signal?: AbortSignal) => (await requestJson<{ items: ProgressUpdate[] }>('GET', `${base}/goals/${enc(id)}/progress`, { signal })).items,
};
