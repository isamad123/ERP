// The attendance engine's reads and requests for the web (slice S1.89a over S1.29a and S1.29b; FR-HRM-ATT-10, -12, -13). The lists of overtime entries and
// penalties are the generated reads; a request is decided in the shared approval inbox.
import { requestJson } from './client';

export interface ExplanationLine { key: string; params?: Record<string, unknown> }
export interface Explanation extends ExplanationLine { steps?: ExplanationLine[] }
export interface DayRow {
  id: string; workDate: string; result: string; dayType: string; firstIn: string | null; lastOut: string | null; workedMinutes: number; lateMinutes: number; earlyMinutes: number; overtimeMinutes: number;
  explanation: Explanation | null;
}
export interface Days { employmentId: string; from: string; to: string; days: DayRow[] }
export interface DayWhy { current: DayRow | null; preview: { status: string; reason: string | null; result: string | null; explanation: Explanation | null } | null }
/** A request the signed-in person made: `running`, `returned`, or (asked for by status) `rejected`. */
export interface MyRequest { id: string; status: string }

/** What later corrections and waivers left of the deductions of closed months (G7, R-3760, R-3761): their own rows do not change any more. */
export interface PenaltiesLeft { items: { penaltyId: string; workDate: string; kind: string; minutesLeft: number }[]; waiting: { workDate: string; kind: string }[] }

/** What became of each day: a new result, the same as before, or left as it is with the reason. */
export interface WorkedDay { date: string; status: 'written' | 'unchanged' | 'skipped'; reason: string | null }

export const attendanceDaysApi = {
  days: (employmentId: string, from: string, to: string, signal?: AbortSignal) => requestJson<Days>('GET', `/api/hrm/employments/${employmentId}/attendance-days?from=${from}&to=${to}`, { signal }),
  explain: (employmentId: string, date: string, signal?: AbortSignal) => requestJson<DayWhy>('GET', `/api/hrm/employments/${employmentId}/attendance-days/${date}/explain`, { signal }),
  again: (employmentId: string, from: string, to: string) => requestJson<{ days: WorkedDay[] }>('POST', `/api/hrm/employments/${employmentId}/attendance-days/process`, { body: { from, to } }),
  claim: (entryId: string, reason: string) => requestJson<unknown>('POST', `/api/hrm/attendance/overtime-entries/${entryId}/claim`, { body: { reason } }),
  allowOvertime: (entryId: string, minutes: number | null) => requestJson<unknown>('POST', `/api/hrm/attendance/overtime-entries/${entryId}/allow`, { body: { minutes } }),
  requestOvertime: (body: { employmentId: string; workDate: string; minutes: number; reason: string }) => requestJson<unknown>('POST', '/api/hrm/attendance/overtime-requests', { body }),
  waive: (penaltyId: string, reason: string) => requestJson<unknown>('POST', `/api/hrm/attendance/penalties/${penaltyId}/waiver`, { body: { reason } }),
  penaltiesLeft: (employmentId: string, from: string, to: string, signal?: AbortSignal) =>
    requestJson<PenaltiesLeft>('GET', `/api/hrm/employments/${employmentId}/attendance-penalties/left?from=${from}&to=${to}`, { signal }),
  myRequests: async (signal?: AbortSignal): Promise<MyRequest[]> =>
    (await Promise.all(['', '?status=rejected'].map((q) => requestJson<MyRequest[]>('GET', `/api/wf/my-requests${q}`, { signal })))).flat(),
  withdraw: (instanceId: string, reason: string) => requestJson<unknown>('POST', `/api/wf/instances/${instanceId}/withdraw`, { body: { reason } }),
};
