// Hand-written client of the learning services (slice S1.50a; FR-HRM-LND-01 to LND-03, GHR-09, FR-XM-32). Courses are the generated master data; sessions, enrolments and learning records go
// through these endpoints, which check the rules again. Costs, hours, scores and attendance are exact decimals: read as strings (the digits the server wrote) and written as JSON numbers
// from validated decimal strings, never through a floating-point number. Texts in answers are server keys.
import { sendText } from './client';
import { everyRow } from './every-page';

const enc = encodeURIComponent;

export type SessionStatus = 'planned' | 'open' | 'completed' | 'cancelled';
export type EnrolmentStatus = 'nominated' | 'enrolled' | 'waitlisted' | 'withdrawn' | 'attended' | 'no_show' | 'completed' | 'failed' | 'cancelled';
export type Outcome = 'passed' | 'failed' | 'completed' | 'attended' | 'no_show';
export type Names = Record<string, string>;

/** What a participant thought of a session (1 to 5 and a text); read by the person and by who runs the courses. */
export interface Feedback { rating: number; comment: string | null }

export interface LearningSession {
  id: string; courseId: string; status: SessionStatus; startAt: string; endAt: string; venue: string | null; locationId: string | null; trainer: string | null; capacity: number | null;
  seatsTaken: number; seatsLeft: number | null; waitlisted: number; pending: number; cancelReason: string | null; rowVersion: number;
}
export interface CatalogueCourse {
  id: string; code: string; name: Names; delivery: string; provider: string | null; durationHours: string | null; description: Names | null; costPerParticipant: string | null; currencyCode: string | null;
  awardsCertification: string | null; certificationValidMonths: number | null; url: string | null; prerequisites: string[]; competencies: string[]; sessions: LearningSession[];
}
export interface SessionRow { session: LearningSession; courseCode: string; courseName: Names }
export interface RosterRow {
  id: string; employmentId: string; employeeNo: string | null; name: string | null; status: EnrolmentStatus; waitlistPosition: number | null; nominated: boolean; overBudget: boolean;
  attendancePct: string | null; assessmentScore: string | null; endReason: string | null; feedback: Feedback | null; instanceId: string | null; rowVersion: number;
}
export interface SessionView {
  session: LearningSession; course: { id: string; code: string; name: Names | string; durationHours: string | null; delivery: string; url: string | null }; canManage: boolean; roster: RosterRow[];
}
export interface SessionBody { courseId?: string; startAt: string; endAt: string; venue: string; locationId?: string; trainer: string; capacity: number | null; rowVersion?: number }
export interface EnrolmentCheck {
  allowed: boolean; reasons: string[]; missingPrerequisites: string[]; seatsLeft: number | null; willWaitlist: boolean; cost: string | null; currencyCode: string | null; overBudget: boolean;
  budget: string | null; committed: string | null; existingStatus: string | null; employmentId: string; employeeNo: string | null;
}
export interface Enrolled { id: string; sessionId: string; employmentId: string; status: EnrolmentStatus; instanceId: string | null; overBudget: boolean; onBehalf: boolean }
export interface MyEnrolment {
  id: string; sessionId: string; courseId: string; courseCode: string; courseName: Names; status: EnrolmentStatus; startAt: string; endAt: string; venue: string | null; url: string | null;
  sessionStatus: SessionStatus; overBudget: boolean; endReason: string | null; instanceId: string | null; canWithdraw: boolean; feedback: Feedback | null; canGiveFeedback: boolean;
}
export interface LearningRecord {
  id: string; courseId: string | null; courseCode: string | null; title: string; completedOn: string; hours: string | null; outcome: Outcome; score: string | null; attendancePct: string | null;
  result: string | null; certificateFileId: string | null; expiresOn: string | null; source: string; correctsRecordId: string | null; replaced: boolean; enrolmentId: string | null;
}
export interface MyLearning { employmentId: string; employeeNo: string | null; name: string | null; canRecord: boolean; enrolments: MyEnrolment[]; records: LearningRecord[] }
export interface TeamEnrolment {
  id: string; employmentId: string; employeeNo: string | null; name: string | null; status: EnrolmentStatus; overBudget: boolean; sessionId: string; courseCode: string; courseName: Names | string;
  startAt: string; instanceId: string | null;
}
export interface TeamRecord { id: string; employmentId: string; employeeNo: string | null; name: string | null; title: string; completedOn: string; outcome: Outcome; expiresOn: string | null }
export interface TeamView { enrolments: TeamEnrolment[]; recentRecords: TeamRecord[] }
export interface RecordBody {
  employmentId?: string; courseId?: string; title?: string; completedOn?: string; hours?: string; outcome?: Outcome; score?: string; attendancePct?: string; result?: string; certificateFileId?: string; expiresOn?: string;
}
export interface ResultLine { enrolmentId: string; outcome: Outcome; attendancePct?: string; score?: string; result?: string; certificateFileId?: string }

export interface CourseRow {
  id: string; companyId: string; code: string; nameI18n: Names; delivery: string; provider: string | null; durationHours: string | null; descriptionI18n: Names | null; costPerParticipant: string | null;
  currencyCode: string | null; awardsCertification: string | null; certificationValidMonths: number | null; url: string | null; prerequisiteCodes: string[] | null; competencies: string[] | null;
  isActive: boolean; rowVersion: number;
}
export interface CourseBody {
  companyId: string; code: string; nameI18n: Names; delivery: string; provider: string | null; durationHours: string | null; descriptionI18n: Names | null; costPerParticipant: string | null;
  currencyCode: string | null; awardsCertification: string | null; certificationValidMonths: number | null; url: string | null; prerequisiteCodes: string[]; competencies: string[]; isActive: boolean; rowVersion?: number;
}

// Every number of these members is a decimal that must stay exact.
const DECIMAL_MEMBERS = ['costPerParticipant', 'cost', 'budget', 'committed', 'hours', 'durationHours', 'score', 'attendancePct', 'assessmentScore'];
const READ = new RegExp(`"(${DECIMAL_MEMBERS.join('|')})"\\s*:\\s*(-?\\d+(?:\\.\\d+)?(?:[eE][+-]?\\d+)?)`, 'g');
const WRITE_MARK = /\{"__dec":"(-?\d+(?:\.\d+)?)"\}/g;

/** Reads an answer's text with its decimal members as strings (exact digits). */
export function exactJson<T>(text: string): T {
  return JSON.parse(text.replace(READ, (_m, key: string, number: string) => `"${key}":"${number}"`)) as T;
}

/** Writes a body with its decimal members as JSON numbers with the digits typed (validated before: digits and one point). */
export function decimalJson(body: unknown): string {
  return JSON.stringify(body, (key, value: unknown) => (DECIMAL_MEMBERS.includes(key) && typeof value === 'string' && /^-?\d+(\.\d+)?$/.test(value) ? { __dec: value } : value)).replace(WRITE_MARK, '$1');
}

const get = async <T>(path: string, signal?: AbortSignal): Promise<T> => exactJson<T>(await sendText('GET', path, undefined, signal));
const post = async <T>(method: string, path: string, body: unknown): Promise<T> => exactJson<T>((await sendText(method, path, decimalJson(body))) || '{}');
const base = '/api/hrm/learning';

export const learningApi = {
  catalogue: async (search: string, signal?: AbortSignal) => (await get<{ items: CatalogueCourse[] }>(`${base}/catalogue${search.trim() ? `?search=${enc(search.trim())}` : ''}`, signal)).items,
  sessions: (status: string, signal?: AbortSignal) => get<{ canManage: boolean; items: SessionRow[] }>(`${base}/sessions${status ? `?status=${enc(status)}` : ''}`, signal),
  session: (id: string, signal?: AbortSignal) => get<SessionView>(`${base}/sessions/${enc(id)}`, signal),
  createSession: (body: SessionBody) => post<LearningSession>('POST', `${base}/sessions`, body),
  updateSession: (id: string, body: SessionBody) => post<LearningSession>('PUT', `${base}/sessions/${enc(id)}`, body),
  openSession: (id: string, rowVersion: number) => post<LearningSession>('POST', `${base}/sessions/${enc(id)}/open`, { rowVersion }),
  cancelSession: (id: string, reason: string, rowVersion: number) => post<{ session: LearningSession; notified: number }>('POST', `${base}/sessions/${enc(id)}/cancel`, { reason, rowVersion }),
  saveResults: (id: string, results: ResultLine[], rowVersion: number) => post<unknown>('POST', `${base}/sessions/${enc(id)}/results`, { results, rowVersion }),
  check: (sessionId: string, employmentId?: string, signal?: AbortSignal) =>
    get<EnrolmentCheck>(`${base}/sessions/${enc(sessionId)}/enrolment-check${employmentId ? `?employmentId=${enc(employmentId)}` : ''}`, signal),
  enrol: (sessionId: string, employmentId?: string) => post<Enrolled>('POST', `${base}/enrolments`, { sessionId, ...(employmentId ? { employmentId } : {}) }),
  withdraw: (id: string) => post<unknown>('POST', `${base}/enrolments/${enc(id)}/withdraw`, {}),
  feedback: (id: string, rating: number, comment: string) => post<unknown>('POST', `${base}/enrolments/${enc(id)}/feedback`, { rating, ...(comment ? { comment } : {}) }),
  my: (employmentId?: string, signal?: AbortSignal) => get<MyLearning>(`${base}/my${employmentId ? `?employmentId=${enc(employmentId)}` : ''}`, signal),
  team: (signal?: AbortSignal) => get<TeamView>(`${base}/team?limit=100`, signal),
  addRecord: (body: RecordBody) => post<LearningRecord>('POST', `${base}/records`, body),
  correctRecord: (id: string, body: RecordBody) => post<LearningRecord>('POST', `${base}/records/${enc(id)}/correct`, body),
  courses: (signal?: AbortSignal) => everyRow<CourseRow>('/api/hrm/courses?sort=code', signal, exactJson),
  course: (id: string, signal?: AbortSignal) => get<CourseRow>(`/api/hrm/courses/${enc(id)}`, signal),
  createCourse: (body: CourseBody) => post<CourseRow>('POST', '/api/hrm/courses', body),
  updateCourse: (id: string, body: CourseBody) => post<CourseRow>('PUT', `/api/hrm/courses/${enc(id)}`, body),
};
