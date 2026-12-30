// Hand-written client of calibration, the 9-box grid, feedback, one-on-ones, improvement plans, headcount plans and succession (slice S1.73e over the S1.73c and S1.73d endpoints; FR-HRM-PRF-05 to PRF-08,
// WFP-01, WFP-02). The server applies permissions, data scope and the rules that nobody decides about themself; the screens show what it answers. Amounts are exact decimal text. Texts in answers are server keys.
import { requestJson } from './client';

const enc = encodeURIComponent;
const q = (params: Record<string, string | undefined>): string => {
  const parts = Object.entries(params).filter(([, v]) => v !== undefined && v !== '').map(([k, v]) => `${k}=${enc(v as string)}`);
  return parts.length ? `?${parts.join('&')}` : '';
};

export type Counts = Record<string, number>;
export interface Guideline { enforce: boolean; ratings: { rating: string; maxPercent: number }[] }
export interface Breach { rating: string; count: number; total: number; percent: number; maxPercent: number }
export interface PendingAdjustment { adjustmentId: string; participantId: string; employmentId: string; employeeNo: string | null; name: string | null; original: string; proposed: string; reason: string; instanceId: string | null }
export interface Calibration {
  cycleId: string; cycleStatus: string; total: number; guideline: Guideline | null; counts: Counts; breaches: Breach[]; adjusted: number; pending: PendingAdjustment[];
  byUnit: { unitId: string | null; total: number; counts: Counts }[];
  byManager: { managerEmploymentId: string | null; employeeNo: string | null; name: string | null; total: number; counts: Counts }[];
}
export interface GridRules { performanceBands: { code: string; minScore: number }[]; potentialBands: string[] }
export interface GridMember { employmentId: string; employeeNo: string | null; name: string | null; performanceBand: string | null; performanceSource: 'review' | 'manual'; workedOutBand: string | null; potentialBand: string | null; reason: string | null }
export interface Grid { cycleId: string; performanceBands: string[]; potentialBands: string[]; members: GridMember[]; cells: { performanceBand: string; potentialBand: string; count: number }[]; unplaced: number }
/** The cycle as its generated read answers it: the guideline and the grid rules entered on it, with the version an edit names. */
export interface CycleRules { id: string; companyId: string; rowVersion: number; calibrationGuideline: Guideline | null; gridRules: GridRules | null }

export interface Who { employmentId: string; employeeNo: string | null; name: string | null }
export type FeedbackKind = 'feedback' | 'recognition';
export type Visibility = 'private' | 'manager' | 'shared';
export interface Feedback { id: string; kind: FeedbackKind; visibility: Visibility; body: string; givenAt: string; from: Who; to: Who }
export interface CheckIn {
  id: string; meetingDate: string; status: 'planned' | 'held' | 'cancelled'; agenda: { text: string; addedBy: 'manager' | 'employee' }[]; notes: string | null; rowVersion: number; iAmManager: boolean;
  manager: { employmentId: string; name: string | null }; employee: Who;
}
export type PlanStatus = 'draft' | 'active' | 'completed' | 'cancelled';
export type ItemKind = 'objective' | 'milestone' | 'review';
export interface PlanItem { id: string; kind: ItemKind; title: string; dueDate: string; status: 'open' | 'met' | 'missed'; note: string | null }
export interface Plan {
  id: string; status: PlanStatus; startDate: string; endDate: string; reason: string; outcome: 'successful' | 'unsuccessful' | null; outcomeNote: string | null; activatedAt: string | null;
  employee: Who; owner: Who | null; items: PlanItem[];
}

export type HeadcountStatus = 'draft' | 'approved' | 'superseded' | 'cancelled';
export interface HeadcountRow {
  id: string; orgUnitId: string; name: string; scenario: string; periodStart: string; periodEnd: string; status: HeadcountStatus; growthPercent: number | null; budgetAmount: string | null; currencyCode: string | null;
  plannedHeadcount: number; lines: number;
}
export interface HeadcountLine {
  id: string; positionId: string | null; positionCode: string | null; positionTitle: string | null; gradeId: string | null; plannedHeadcount: number; currentHeadcount: number | null; lineBudget: string | null;
  requisitionId: string | null; note: string | null;
}
export interface HeadcountPlan extends Omit<HeadcountRow, 'plannedHeadcount' | 'lines'> {
  assumptions: string | null; approvedAt: string | null; rowVersion: number; comparison: { asOf: string; currentHeadcount: number; plannedHeadcount: number; difference: number }; lines: HeadcountLine[];
}
export interface HeadcountDraft { orgUnitId: string; name: string; scenario: string; periodStart: string; periodEnd: string; growthPercent: number | null; budgetAmount: string | null; currencyCode: string | null; assumptions: string | null }
export interface HeadcountLineBody { positionId: string | null; gradeId: string | null; plannedHeadcount: number | null; lineBudget: string | null; requisitionId: string | null; note: string | null }

export interface Successor { id: string; employmentId: string; employeeNo: string | null; name: string | null; readiness: string; ready: boolean; note: string | null; reviewedOn: string }
/** A readiness rating of the customer's own list, with its label (R-3263). */
export interface Readiness { code: string; label: { en?: string | null; ur?: string | null }; isActive: boolean }
export interface CriticalRoleView {
  id: string; code: string; positionId: string; positionCode: string | null; positionTitle: string | null; rationale: string | null;
  holders: (Who & { onNotice: boolean })[]; successors: Successor[]; vacancyRisk: ('vacant' | 'holder_on_notice' | 'no_ready_successor')[];
}

export const talentApi = {
  /** A colleague to give feedback to: name, and number where the caller reads it (gap part G2; no directory licence needed). */
  colleagues: (search: string, signal?: AbortSignal) => requestJson<{ enabled: boolean; people: { employmentId: string; employeeNo: string | null; name: string | null }[] }>('GET', `/api/hrm/feedback/colleagues${q({ search })}`, { signal }),
  cycleRules: (cycleId: string, signal?: AbortSignal) => requestJson<CycleRules>('GET', `/api/hrm/review-cycles/${enc(cycleId)}`, { signal }),
  calibration: (cycleId: string, signal?: AbortSignal) => requestJson<Calibration>('GET', `/api/hrm/performance/cycles/${enc(cycleId)}/calibration`, { signal }),
  setGuideline: (cycleId: string, guideline: Guideline | null, rowVersion: number) => requestJson<unknown>('PUT', `/api/hrm/performance/cycles/${enc(cycleId)}/calibration/guideline`, { body: { guideline, rowVersion } }),
  propose: (cycleId: string, body: { participantId: string; newRating: string; reason: string }) => requestJson<{ adjustmentId: string; instanceId: string }>('POST', `/api/hrm/performance/cycles/${enc(cycleId)}/calibration/adjustments`, { body }),
  setGridRules: (cycleId: string, rules: GridRules | null, rowVersion: number) => requestJson<unknown>('PUT', `/api/hrm/performance/cycles/${enc(cycleId)}/talent-grid/rules`, { body: { rules, rowVersion } }),
  grid: (cycleId: string, signal?: AbortSignal) => requestJson<Grid>('GET', `/api/hrm/performance/cycles/${enc(cycleId)}/talent-grid`, { signal }),
  place: (cycleId: string, employmentId: string, body: { potentialBand: string; performanceBand: string | null; reason: string | null }) =>
    requestJson<unknown>('PUT', `/api/hrm/performance/cycles/${enc(cycleId)}/talent-grid/${enc(employmentId)}`, { body }),

  give: (body: { toEmploymentId: string; kind: FeedbackKind; body: string; visibility: Visibility }) => requestJson<{ feedbackId: string }>('POST', '/api/hrm/feedback', { body }),
  myFeedback: async (direction: 'received' | 'given', signal?: AbortSignal) => (await requestJson<{ items: Feedback[] }>('GET', `/api/hrm/my/feedback${q({ direction })}`, { signal })).items,
  feedbackOf: async (employmentId: string, signal?: AbortSignal) => (await requestJson<{ items: Feedback[] }>('GET', `/api/hrm/employments/${enc(employmentId)}/feedback`, { signal })).items,

  checkIns: async (signal?: AbortSignal) => (await requestJson<{ items: CheckIn[] }>('GET', '/api/hrm/my/check-ins', { signal })).items,
  planCheckIn: (body: { employeeEmploymentId: string; meetingDate: string; agenda: string[] }) => requestJson<{ checkInId: string }>('POST', '/api/hrm/check-ins', { body }),
  changeCheckIn: (id: string, body: { addAgenda?: string[]; notes?: string; status?: 'held' | 'cancelled' }) => requestJson<unknown>('POST', `/api/hrm/check-ins/${enc(id)}/change`, { body }),

  plans: async (signal?: AbortSignal) => (await requestJson<{ items: Plan[] }>('GET', '/api/hrm/improvement-plans', { signal })).items,
  myPlans: async (signal?: AbortSignal) => (await requestJson<{ items: Plan[] }>('GET', '/api/hrm/my/improvement-plans', { signal })).items,
  draftPlan: (body: { employmentId: string; ownerEmploymentId: string | null; reason: string; startDate: string; endDate: string }) => requestJson<{ planId: string }>('POST', '/api/hrm/improvement-plans', { body }),
  addItem: (planId: string, body: { kind: ItemKind; title: string; dueDate: string }) => requestJson<unknown>('POST', `/api/hrm/improvement-plans/${enc(planId)}/items`, { body }),
  itemResult: (itemId: string, body: { status: 'met' | 'missed'; note: string | null }) => requestJson<unknown>('POST', `/api/hrm/improvement-plans/items/${enc(itemId)}/result`, { body }),
  activatePlan: (planId: string) => requestJson<unknown>('POST', `/api/hrm/improvement-plans/${enc(planId)}/activate`),
  closePlan: (planId: string, body: { outcome: 'successful' | 'unsuccessful' | 'extended'; note: string | null; newEndDate: string | null }) => requestJson<unknown>('POST', `/api/hrm/improvement-plans/${enc(planId)}/close`, { body }),
  cancelPlan: (planId: string) => requestJson<unknown>('POST', `/api/hrm/improvement-plans/${enc(planId)}/cancel`),

  headcountPlans: async (signal?: AbortSignal) => (await requestJson<{ items: HeadcountRow[] }>('GET', '/api/hrm/planning/headcount-plans', { signal })).items,
  headcountPlan: (id: string, signal?: AbortSignal) => requestJson<HeadcountPlan>('GET', `/api/hrm/planning/headcount-plans/${enc(id)}`, { signal }),
  draftHeadcount: (body: HeadcountDraft) => requestJson<{ planId: string }>('POST', '/api/hrm/planning/headcount-plans', { body }),
  replaceLines: (id: string, lines: HeadcountLineBody[]) => requestJson<unknown>('PUT', `/api/hrm/planning/headcount-plans/${enc(id)}/lines`, { body: lines }),
  approveHeadcount: (id: string) => requestJson<unknown>('POST', `/api/hrm/planning/headcount-plans/${enc(id)}/approve`),
  cancelHeadcount: (id: string) => requestJson<unknown>('POST', `/api/hrm/planning/headcount-plans/${enc(id)}/cancel`),

  succession: (signal?: AbortSignal) => requestJson<{ asOf: string; readiness: Readiness[]; items: CriticalRoleView[] }>('GET', '/api/hrm/planning/succession', { signal }),
  nameSuccessor: (body: { criticalRoleId: string; employmentId: string; readiness: string; note: string | null; reviewedOn: string }) => requestJson<unknown>('POST', '/api/hrm/planning/succession/successors', { body }),
  withdrawSuccessor: (id: string) => requestJson<unknown>('POST', `/api/hrm/planning/succession/successors/${enc(id)}/withdraw`),
};

/** The staff directory (S1.71a): the colleagues an ordinary employee may name, by name, number or title. */
export interface DirectoryPerson { employmentId: string; employeeNo: string | null; name: string | null; title: string | null }
export const directoryApi = {
  search: async (search: string, signal?: AbortSignal) => (await requestJson<{ enabled: boolean; people: DirectoryPerson[] }>('GET', `/api/hrm/directory${q({ search, limit: '15' })}`, { signal })),
};
