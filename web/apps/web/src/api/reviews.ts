// Hand-written client of the review services (slice S1.49b; FR-HRM-PRF-04, FR-HRM-PRF-09, GHR-02, FR-XM-32): the reviews a person is asked to give, answering them, the team's reviews of a cycle, who
// reviews a person (named reviewers, only counts for anonymous ones), the released results, sign-off, acknowledgement and the outcome suggestions. Scores arrive as JSON numbers and are only shown,
// never calculated here. Texts in answers are server keys.
import { requestJson } from './client';
import type { Answers, FormView } from './forms';
import type { CycleStatus, CycleType, ParticipantStatus, ReviewType } from './performance';

const enc = encodeURIComponent;
const base = '/api/hrm/performance';

export type AssignmentStatus = 'proposed' | 'pending' | 'in_progress' | 'submitted' | 'declined' | 'cancelled' | 'expired';
export type Suggestion = 'increment' | 'bonus' | 'promotion' | 'none';
export interface Subject { employmentId?: string; employeeNo: string | null; name: string | null }

export interface InboxItem {
  assignmentId: string; reviewType: ReviewType; status: AssignmentStatus; dueDate: string | null; cycleId: string; cycleName: string; cycleStatus: CycleStatus; answerable: boolean; isAnonymous: boolean;
  subject: Subject;
}

export interface AssignmentForm {
  assignmentId: string; reviewType: ReviewType; status: AssignmentStatus; isAnonymous: boolean; dueDate: string | null; cycleName: string; subject: Subject; canEdit: boolean; rowVersion: number;
  responseStatus: string | null; answers: Answers; form: FormView;
}

export interface CycleReviewsHead { id: string; name: string; status: CycleStatus; cycleType: CycleType; periodStart: string; periodEnd: string; reviewTypes: ReviewType[] }
export interface CycleReviewRow {
  participantId: string; employmentId: string; employeeNo: string | null; name: string | null; managerName: string | null; status: ParticipantStatus; isMine: boolean; selfSubmitted: boolean;
  managerSubmitted: boolean; skipLevelSubmitted: boolean; peersInvited: number | null; proposals: number; signoffWaiting: boolean; signedOffAt: string | null; acknowledgedAt: string | null;
}
export interface CycleReviews { cycle: CycleReviewsHead; items: CycleReviewRow[] }
export interface GenerateReviewsAnswer { participants: number; created: { self: number; manager: number; skip_level: number } }

export interface Reviewer { assignmentId: string; reviewerEmploymentId: string; employeeNo: string | null; name: string | null; status: AssignmentStatus; dueDate: string | null }
export type ReviewerGroup =
  | { reviewType: ReviewType; anonymous: false; reviewers: Reviewer[] }
  | { reviewType: ReviewType; anonymous: true; waiting: boolean; invited: number | null; answered: number | null; minRespondents: number; complete: boolean };
export interface Proposal { assignmentId: string; reviewType: ReviewType; reviewerEmploymentId: string; employeeNo: string | null; name: string | null; source: string }
export interface ParticipantReviews {
  participantId: string; cycle: { id?: string; name?: string; status?: CycleStatus }; status: ParticipantStatus; subjectIsMe: boolean; canManage: boolean; canPropose: boolean; signedOffAt: string | null;
  groups: ReviewerGroup[]; proposals: Proposal[];
}
export interface AddReviewerBody { reviewType: ReviewType; reviewerEmploymentId: string; dueDate?: string }

export interface BlockStat { blockId: string; kind: string; count: number; average: number | null; counts: Record<string, number> | null }
export interface NamedResult { assignmentId: string; reviewerEmploymentId: string; name: string | null; submittedAt: string | null; score: number | null; answersHidden: boolean; answers: Answers | null }
export type ResultGroup =
  | { reviewType: ReviewType; anonymous: false; items: NamedResult[] }
  | { reviewType: ReviewType; anonymous: true; withheld: true; waiting: boolean; invited: number | null; minRespondents: number }
  | { reviewType: ReviewType; anonymous: true; withheld: false; invited: number; answered: number; minRespondents: number; answersHidden: boolean; averageScore: number | null;
      blocks: BlockStat[] | null; comments: { blockId: string; text: string }[] | null };
export interface Signoff { requestedAt: string | null; waiting: boolean; signedOffAt: string | null; acknowledgedAt: string | null; comment: string | null; rowVersion: number }
/** All that the person reviewed gets before the sign-off. */
export interface ResultsNotReleased { participantId: string; released: false; status: ParticipantStatus; cycle: { id?: string; name?: string }; subject: Subject; subjectIsMe: boolean }
/** The results with their answers: for the manager and HR also before the sign-off (`released` false, no final result yet). */
export interface ResultsShown {
  participantId: string; released: boolean; status: ParticipantStatus; cycle: { id?: string; name?: string }; subject: Subject; subjectIsMe: boolean; minRespondents: number; form: FormView | null;
  /** `inForce`: the rating after a calibration; the review's own never changes. */
  final: { rating: string | null; score: number | null; inForce: string | null } | null; managerScore: number | null; signoff: Signoff; groups: ResultGroup[];
}
export type Results = ResultsNotReleased | ResultsShown;

export interface Band { minScore: number; maxScore: number; suggestion: Suggestion }
export interface OutcomeRow { participantId: string; employmentId: string; finalRating: string | null; ratingInForce: string | null; finalScore: number | null; suggestion: Suggestion | null; eligible: boolean; notEligibleReason: string | null; signedOffAt: string | null }
export interface Outcomes { cycle: CycleReviewsHead; rulesSet: boolean; bands: Band[]; items: OutcomeRow[] }

export const reviewsApi = {
  inbox: async (signal?: AbortSignal) => (await requestJson<{ items: InboxItem[] }>('GET', `${base}/my-reviews`, { signal })).items,
  form: (assignmentId: string, signal?: AbortSignal) => requestJson<AssignmentForm>('GET', `${base}/assignments/${enc(assignmentId)}/form`, { signal }),
  saveAnswers: (assignmentId: string, answers: Answers, rowVersion: number) =>
    requestJson<{ assignmentId: string; status: string; rowVersion: number }>('PUT', `${base}/assignments/${enc(assignmentId)}/answers`, { body: { answers, rowVersion } }),
  submit: (assignmentId: string) => requestJson<unknown>('POST', `${base}/assignments/${enc(assignmentId)}/submit`, { body: {} }),
  decline: (assignmentId: string, reason: string) => requestJson<unknown>('POST', `${base}/assignments/${enc(assignmentId)}/decline`, { body: { reason } }),
  cycleReviews: (cycleId: string, signal?: AbortSignal) => requestJson<CycleReviews>('GET', `${base}/cycles/${enc(cycleId)}/reviews`, { signal }),
  generate: (cycleId: string) => requestJson<GenerateReviewsAnswer>('POST', `${base}/cycles/${enc(cycleId)}/assignments/generate`, { body: {} }),
  reviewers: (participantId: string, signal?: AbortSignal) => requestJson<ParticipantReviews>('GET', `${base}/participants/${enc(participantId)}/reviews`, { signal }),
  addReviewer: (participantId: string, body: AddReviewerBody) => requestJson<{ id: string; reviewType: ReviewType; status: AssignmentStatus }>('POST', `${base}/participants/${enc(participantId)}/assignments`, { body }),
  decide: (assignmentId: string, approve: boolean, reason?: string) =>
    requestJson<unknown>('POST', `${base}/assignments/${enc(assignmentId)}/decide`, { body: { approve, ...(reason ? { reason } : {}) } }),
  cancel: (assignmentId: string) => requestJson<unknown>('POST', `${base}/assignments/${enc(assignmentId)}/cancel`, { body: {} }),
  stopAsking: (participantId: string, reviewType: ReviewType) => requestJson<unknown>('POST', `${base}/participants/${enc(participantId)}/assignments/stop`, { body: { reviewType } }),
  results: (participantId: string, signal?: AbortSignal) => requestJson<Results>('GET', `${base}/participants/${enc(participantId)}/results`, { signal }),
  requestSignoff: (participantId: string) => requestJson<{ participantId: string; instanceId: string }>('POST', `${base}/participants/${enc(participantId)}/signoff-request`, { body: {} }),
  acknowledge: (participantId: string, comment: string) => requestJson<unknown>('POST', `${base}/participants/${enc(participantId)}/acknowledge`, { body: { comment } }),
  outcomes: (cycleId: string, signal?: AbortSignal) => requestJson<Outcomes>('GET', `${base}/cycles/${enc(cycleId)}/outcomes`, { signal }),
  saveRules: (cycleId: string, rules: Band[], rowVersion?: number) =>
    requestJson<unknown>('PUT', `${base}/cycles/${enc(cycleId)}/outcome-rules`, { body: { rules, ...(rowVersion !== undefined ? { rowVersion } : {}) } }),
};
