// Hand-written client of recruitment part b (slice S1.66b; FR-HRM-REC-04 to -09, BR-13): pipelines and the board, stage moves, interviews, scorecards, assessments, reference checks,
// resume suggestions, duplicates and merges. Every rule (required actions, blind scoring, consent first, the held merge) is the server's; these screens send and show.
import { requestJson } from './client';

const base = '/api/hrm/recruitment';
const enc = encodeURIComponent;
const q = (params: Record<string, string | number | boolean | null | undefined>) =>
  Object.entries(params).filter(([, v]) => v !== null && v !== undefined && v !== '').map(([k, v]) => `${k}=${enc(String(v))}`).join('&');

export type Names = { en?: string; ur?: string };
export const STAGE_ACTIONS = ['review_resolved', 'interview_completed', 'scorecards_submitted', 'assessment_received', 'reference_check_completed'] as const;
export interface AutoReject { metric: 'assessment_score' | 'scorecard_average'; op: 'lt' | 'lte'; value: number; reasonCode?: string }
export interface Stage {
  id: string; code: string; name: Names; sortOrder: number; ownerRole: string | null; requiredActions: string[]; autoReject: AutoReject | null; notifyCandidate: boolean; message: Names | null; active: boolean;
}
export interface Pipeline { id: string; companyId: string; code: string; name: Names; employmentType: string | null; isDefault: boolean; autoRejectEnabled: boolean; blindScoring: boolean; rowVersion: number; stages: Stage[] }
export interface StageIn { id?: string; code: string; name: Names; ownerRole?: string | null; requiredActions?: string[]; autoReject?: AutoReject | null; notifyCandidate?: boolean; message?: Names | null }
export interface PipelineIn { companyId?: string; code?: string; name?: Names; employmentType?: string | null; isDefault?: boolean; autoRejectEnabled?: boolean; blindScoring?: boolean; stages?: StageIn[]; rowVersion?: number }

export interface BoardCard { id: string; candidateId: string; submittedAt: string; reviewNeeded: boolean; rowVersion: number; score?: { count: number; average: string }; candidate?: { id: string; firstName?: string; lastName?: string } }
export interface BoardColumn { id: string; code: string; name: Names; ownerRole: string | null; notifyCandidate: boolean; count: number; cards: BoardCard[] }
export interface RejectReason { code: string; label: Names }
export interface Board { postingId: string; pipelineId: string; pipelineCode: string; blind: boolean; page: number; pageSize: number; rejectReasons: RejectReason[]; columns: BoardColumn[] }
export interface MoveResult { id: string; status: string; stageId: string | null; autoRejected: boolean; rowVersion: number }
export interface HistoryItem { id: string; kind: string; from: Names | null; to: Names | null; reasonCode: string | null; reason: string | null; rule: { metric: string; op: string; value: number; seen: number } | null; at: string }

export interface PanelMember { employmentId: string; employeeNo: string | null; response: string; respondedAt: string | null; mine: boolean }
export interface Interview {
  id: string; applicationId: string; postingTitle: string | null; round: number; startsAt: string; endsAt: string; mode: string; link: string | null; location: string | null; status: string;
  rescheduleCount: number; changeReason: string | null; rowVersion: number; panel: PanelMember[]; candidate?: { firstName: string; lastName: string; profile: { education?: string[]; experience?: string[]; skills?: string[] } | null };
  warnings?: { employeeNo: string | null; kind: string; date?: string }[];
}
export interface InterviewIn { round?: number; startsAt: string; endsAt: string; mode: string; link?: string | null; location?: string | null; panel: string[]; templateId?: string | null }

export interface Competency { code: string; weight: number; label: Names }
export interface Template { id: string; companyId: string; code: string; name: Names; competencies: Competency[]; scaleMin: number; scaleMax: number; rowVersion: number }
export interface Scorecard {
  id: string; applicationId: string; interviewId: string; status: 'draft' | 'submitted'; blind: boolean; recommendation: string | null; comment: string | null; overall: number | null; submittedAt: string | null; rowVersion: number;
  template: Template; ratings: { competency: string; rating: number; comment: string | null }[];
}
export interface MyCard { id: string; status: string; submittedAt: string | null; blind: boolean; round: number; startsAt: string; interviewStatus: string; postingTitle: string; interviewId: string }
export interface Aggregate { count: number; average: number | null; spread: number | null; byCompetency: Record<string, number>; recommendations: Record<string, number> }
export interface Summary { applicationId: string; aggregate: Aggregate; outstanding: number; items: { id: string; employeeNo: string | null; mine: boolean; recommendation: string; overall: number; comment: string | null; ratings: { competency: string; rating: number }[] }[] }
export interface CompareItem { applicationId: string; status: string; stageId: string | null; aggregate: Aggregate; candidate?: { firstName?: string; lastName?: string } }

export interface Assessment { id: string; stageId: string | null; kind: string; provider: string | null; score: number | null; maxScore: number | null; summary: string | null; source: string; receivedAt: string; files: { id: string; fileName: string; status: string }[] }
export interface CheckRow { id: string; kind: string; status: string; consentId: string; requestedAt: string; completedAt: string | null; resultSummary?: string | null; rowVersion: number }
export interface Checks { consent: { id: string; action: string; givenAt: string; channel: string; note: string | null } | null; items: CheckRow[] }
export interface ParsedField { field: string; status: string; values?: string[]; kind?: string; last4?: string }
export interface Parsed { applicationId: string; parser?: string; parsedAt?: string; textFound?: boolean; fields?: ParsedField[]; rowVersion: number }
export interface Duplicate { candidateId: string; reasons: string[]; candidate: { id: string; firstName?: string; lastName?: string; email?: string } | null; applications: number }
export interface MergePreview { sourceId: string; targetId: string; applicationsToMove: number; consentsKept: number }

export const flowApi = {
  pipelines: (companyId: string, signal?: AbortSignal) => requestJson<{ items: Pipeline[] }>('GET', `${base}/pipelines?${q({ companyId })}`, { ...(signal ? { signal } : {}) }),
  createPipeline: (body: PipelineIn) => requestJson<Pipeline>('POST', `${base}/pipelines`, { body }),
  updatePipeline: (id: string, body: PipelineIn) => requestJson<Pipeline>('PUT', `${base}/pipelines/${enc(id)}`, { body }),
  archivePipeline: (id: string, rowVersion: number) => requestJson<unknown>('POST', `${base}/pipelines/${enc(id)}/archive`, { body: { rowVersion } }),
  board: (postingId: string, pageSize: number, signal?: AbortSignal) => requestJson<Board>('GET', `${base}/postings/${enc(postingId)}/board?${q({ pageSize })}`, { ...(signal ? { signal } : {}) }),
  move: (id: string, stageId: string | null, rowVersion: number, reason?: string) => requestJson<MoveResult>('POST', `${base}/applications/${enc(id)}/move`, { body: { stageId, rowVersion, reason: reason ?? null } }),
  reject: (id: string, reasonCode: string, reason: string, rowVersion: number) => requestJson<MoveResult>('POST', `${base}/applications/${enc(id)}/reject`, { body: { reasonCode, reason, rowVersion } }),
  withdraw: (id: string, reason: string, rowVersion: number) => requestJson<MoveResult>('POST', `${base}/applications/${enc(id)}/withdraw`, { body: { reason, rowVersion } }),
  reopen: (id: string, reason: string, rowVersion: number) => requestJson<MoveResult>('POST', `${base}/applications/${enc(id)}/reopen`, { body: { reason, rowVersion } }),
  history: (id: string, signal?: AbortSignal) => requestJson<{ items: HistoryItem[] }>('GET', `${base}/applications/${enc(id)}/history`, { ...(signal ? { signal } : {}) }),

  interviews: (params: { applicationId?: string; mine?: boolean; from?: string; to?: string }, signal?: AbortSignal) =>
    requestJson<{ total: number; items: Interview[] }>('GET', `${base}/interviews?${q({ ...params, pageSize: 100 })}`, { ...(signal ? { signal } : {}) }),
  schedule: (applicationId: string, body: InterviewIn) => requestJson<Interview>('POST', `${base}/applications/${enc(applicationId)}/interviews`, { body }),
  reschedule: (id: string, body: { startsAt: string; endsAt: string; mode: string; link?: string | null; location?: string | null; reason: string; rowVersion: number }) =>
    requestJson<Interview>('POST', `${base}/interviews/${enc(id)}/reschedule`, { body }),
  cancelInterview: (id: string, reason: string, rowVersion: number) => requestJson<unknown>('POST', `${base}/interviews/${enc(id)}/cancel`, { body: { reason, rowVersion } }),
  completeInterview: (id: string, rowVersion: number) => requestJson<unknown>('POST', `${base}/interviews/${enc(id)}/complete`, { body: { rowVersion } }),
  respond: (id: string, response: 'accepted' | 'declined') => requestJson<unknown>('POST', `${base}/interviews/${enc(id)}/respond`, { body: { response } }),

  availability: (applicationId: string, employments: string[], from: string, to: string, signal?: AbortSignal) =>
    requestJson<{ items: { employmentId: string; employeeNo: string; conflicts: { kind: string; date?: string }[] }[] }>('GET', `${base}/interviews/availability?${q({ applicationId, from, to })}&${employments.map((e) => `employments=${enc(e)}`).join('&')}`, { ...(signal ? { signal } : {}) }),
  templates: (companyId: string, signal?: AbortSignal) => requestJson<{ items: Template[] }>('GET', `${base}/scorecard-templates?${q({ companyId })}`, { ...(signal ? { signal } : {}) }),
  createTemplate: (body: { companyId: string; code: string; name: Names; competencies: Competency[]; scaleMin: number; scaleMax: number }) => requestJson<Template>('POST', `${base}/scorecard-templates`, { body }),
  updateTemplate: (id: string, body: { name?: Names; competencies?: Competency[]; scaleMin?: number; scaleMax?: number; rowVersion: number }) => requestJson<Template>('PUT', `${base}/scorecard-templates/${enc(id)}`, { body }),
  myCards: (signal?: AbortSignal) => requestJson<{ items: MyCard[] }>('GET', `${base}/my/scorecards`, { ...(signal ? { signal } : {}) }),
  card: (id: string, signal?: AbortSignal) => requestJson<Scorecard>('GET', `${base}/scorecards/${enc(id)}`, { ...(signal ? { signal } : {}) }),
  saveCard: (id: string, body: { ratings: { competency: string; rating: number; comment?: string }[]; comment?: string; recommendation?: string | null; rowVersion: number }) => requestJson<unknown>('PUT', `${base}/scorecards/${enc(id)}`, { body }),
  submitCard: (id: string, body: { ratings: { competency: string; rating: number; comment?: string }[]; comment?: string; recommendation: string; rowVersion: number }) => requestJson<{ overall: number; autoRejected: boolean }>('POST', `${base}/scorecards/${enc(id)}/submit`, { body }),
  summary: (applicationId: string, signal?: AbortSignal) => requestJson<Summary>('GET', `${base}/applications/${enc(applicationId)}/scorecards`, { ...(signal ? { signal } : {}) }),
  compare: (postingId: string, signal?: AbortSignal) => requestJson<{ items: CompareItem[] }>('GET', `${base}/postings/${enc(postingId)}/compare`, { ...(signal ? { signal } : {}) }),

  assessments: (applicationId: string, signal?: AbortSignal) => requestJson<{ items: Assessment[] }>('GET', `${base}/applications/${enc(applicationId)}/assessments`, { ...(signal ? { signal } : {}) }),
  addAssessment: (applicationId: string, body: { kind: string; provider?: string; score?: number | null; maxScore?: number | null; summary?: string }) => requestJson<{ id: string; autoRejected: boolean }>('POST', `${base}/applications/${enc(applicationId)}/assessments`, { body }),

  checks: (applicationId: string, signal?: AbortSignal) => requestJson<Checks>('GET', `${base}/applications/${enc(applicationId)}/reference-checks`, { ...(signal ? { signal } : {}) }),
  recordConsent: (applicationId: string, action: 'given' | 'withdrawn', note: string) => requestJson<unknown>('POST', `${base}/applications/${enc(applicationId)}/reference-consents`, { body: { action, note } }),
  createCheck: (applicationId: string, body: { kind: string; contact: { name: string; relationship?: string; email?: string; phone?: string } }) => requestJson<unknown>('POST', `${base}/applications/${enc(applicationId)}/reference-checks`, { body }),
  updateCheck: (id: string, body: { status: string; result?: string; rowVersion: number }) => requestJson<unknown>('PUT', `${base}/reference-checks/${enc(id)}`, { body }),
  revealContact: (id: string) => requestJson<{ contact: { name: string; relationship?: string; email?: string; phone?: string } | null }>('POST', `${base}/reference-checks/${enc(id)}/contact/reveal`, { body: {} }),

  parse: (applicationId: string) => requestJson<Parsed>('POST', `${base}/applications/${enc(applicationId)}/parse`, { body: {} }),
  confirmParsed: (applicationId: string, fields: string[], rowVersion: number) => requestJson<Parsed>('POST', `${base}/applications/${enc(applicationId)}/parse/confirm`, { body: { fields, rowVersion } }),
  duplicates: (candidateId: string, signal?: AbortSignal) => requestJson<{ items: Duplicate[] }>('GET', `${base}/candidates/${enc(candidateId)}/duplicates`, { ...(signal ? { signal } : {}) }),
  mergePreview: (sourceId: string, targetId: string) => requestJson<MergePreview>('GET', `${base}/candidate-merges/preview?${q({ sourceId, targetId })}`),
  requestMerge: (sourceId: string, targetId: string, reason: string) => requestJson<{ requestId: string }>('POST', `${base}/candidate-merges`, { body: { sourceId, targetId, reason } }),
};

/** The calendar file of an interview, for saving (a panel member or a recruiter). */
export async function interviewCalendar(id: string): Promise<Blob> {
  const { send, problemOf } = await import('./client');
  const response = await send('GET', `${base}/interviews/${enc(id)}/calendar`);
  if (!response.ok) throw await problemOf(response);
  return await response.blob();
}
