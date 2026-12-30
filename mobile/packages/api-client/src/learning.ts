// The learning functions of the app's client layer (slice S1.71b Build item 7; FR-HRM-MOB-120, LND-10, OFF-01; R-1490 to R-1493).
// It holds NO business rule (MOB-02, GHR-12): it reads the person's own learning (`GET /api/hrm/learning/my`, `/my/requirements`, `/my/certifications`), the catalogue and a session's
// enrolment check, and sends an enrolment request or a withdrawal to the S1.50a endpoints. Whether a person may enrol (prerequisites, seats, budget, the approval route) is the server's
// answer; a full session puts the person on the waitlist and the server says so. Reading is cached for offline use as the shell's sync allows; enrolling needs a connection.
import type { ApiClient } from './client.ts';
import type { KeyValueStore } from './types.ts';
import type { Tone } from './attendance.ts';

const ROOT = '/api/hrm/learning';
const enc = encodeURIComponent;

const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const obj = (v: unknown): Record<string, unknown> => (typeof v === 'object' && v !== null && !Array.isArray(v) ? (v as Record<string, unknown>) : {});
const list = (v: unknown): Record<string, unknown>[] => (Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => typeof x === 'object' && x !== null) : []);
const i18n = (v: unknown): Record<string, string> => (typeof v === 'string' ? { en: v } : Object.fromEntries(Object.entries(obj(v)).filter((e): e is [string, string] => typeof e[1] === 'string')));
const strings = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : []);

// ------------------------------------------------------------------ the person's own learning
export interface MyEnrolment {
  id: string;
  sessionId: string;
  courseCode: string;
  courseName: Record<string, string>;
  /** `nominated`, `enrolled`, `waitlisted`, `withdrawn`, `attended`, `no_show`, `completed`, `failed` or `cancelled`. */
  status: string;
  startAt: string;
  endAt: string;
  venue: string | null;
  /** The course's own link (a place to learn online), opened by the phone's browser; the app never fetches it. */
  url: string | null;
  sessionStatus: string;
  overBudget: boolean;
  endReason: string | null;
  canWithdraw: boolean;
  /** The session is over and the person may say what they thought of it (B164); the rating they gave, if any. */
  canGiveFeedback: boolean;
  rating: number | null;
}

export interface LearningRecord {
  id: string;
  title: string;
  completedOn: string;
  hours: number | null;
  /** `passed`, `failed`, `completed`, `attended` or `no_show`. */
  outcome: string;
  expiresOn: string | null;
  certificateFileId: string | null;
}

export interface MyLearning {
  employmentId: string;
  enrolments: MyEnrolment[];
  records: LearningRecord[];
}

export function readMyLearning(raw: unknown): MyLearning {
  const p = obj(raw);
  return {
    employmentId: str(p.employmentId) ?? '',
    enrolments: list(p.enrolments).map((e) => ({
      id: str(e.id) ?? '', sessionId: str(e.sessionId) ?? '', courseCode: str(e.courseCode) ?? '', courseName: i18n(e.courseName), status: str(e.status) ?? '', startAt: str(e.startAt) ?? '', endAt: str(e.endAt) ?? '',
      venue: str(e.venue), url: str(e.url), sessionStatus: str(e.sessionStatus) ?? '', overBudget: e.overBudget === true, endReason: str(e.endReason), canWithdraw: e.canWithdraw === true, canGiveFeedback: e.canGiveFeedback === true, rating: num(obj(e.feedback).rating),
    })),
    records: list(p.records).map((r) => ({
      id: str(r.id) ?? '', title: str(r.title) ?? '', completedOn: str(r.completedOn) ?? '', hours: num(r.hours) ?? (typeof r.hours === 'string' && r.hours !== '' ? Number(r.hours) : null),
      outcome: str(r.outcome) ?? '', expiresOn: str(r.expiresOn), certificateFileId: str(r.certificateFileId),
    })),
  };
}

export async function fetchMyLearning(api: ApiClient): Promise<MyLearning> {
  return readMyLearning((await api.json('GET', `${ROOT}/my`)).body);
}

// ------------------------------------------------------------------ required training and certifications
export interface Requirement {
  id: string;
  courseId: string;
  courseCode: string;
  courseName: Record<string, string>;
  dueDate: string;
  /** `due`, `overdue`, `completed` or `waived`. */
  status: string;
  daysOverdue: number;
  completedOn: string | null;
  certificateExpiresOn: string | null;
}

export interface Certification {
  recordId: string;
  title: string;
  completedOn: string;
  expiresOn: string | null;
  daysLeft: number | null;
  /** `valid`, `expiring` or `expired`. */
  state: string;
  certificateFileId: string | null;
}

export function readRequirements(raw: unknown): Requirement[] {
  return list(obj(raw).requirements).map((r) => ({
    id: str(r.id) ?? '', courseId: str(r.courseId) ?? '', courseCode: str(r.courseCode) ?? '', courseName: i18n(r.courseName), dueDate: str(r.dueDate) ?? '', status: str(r.status) ?? '',
    daysOverdue: num(r.daysOverdue) ?? 0, completedOn: str(r.completedOn), certificateExpiresOn: str(r.certificateExpiresOn),
  }));
}

export function readCertifications(raw: unknown): Certification[] {
  return list(obj(raw).certifications).map((c) => ({
    recordId: str(c.recordId) ?? '', title: str(c.title) ?? '', completedOn: str(c.completedOn) ?? '', expiresOn: str(c.expiresOn), daysLeft: num(c.daysLeft), state: str(c.state) ?? '',
    certificateFileId: str(c.certificateFileId),
  }));
}

export async function fetchMyRequirements(api: ApiClient): Promise<Requirement[]> {
  return readRequirements((await api.json('GET', `${ROOT}/my/requirements`)).body);
}

export async function fetchMyCertifications(api: ApiClient): Promise<Certification[]> {
  return readCertifications((await api.json('GET', `${ROOT}/my/certifications`)).body);
}

// ------------------------------------------------------------------ the catalogue and enrolling
export interface SessionSummary {
  id: string;
  status: string;
  startAt: string;
  endAt: string;
  venue: string | null;
  trainer: string | null;
  seatsLeft: number | null;
}

export interface CatalogueCourse {
  id: string;
  code: string;
  name: Record<string, string>;
  delivery: string;
  durationHours: number | null;
  description: Record<string, string>;
  url: string | null;
  sessions: SessionSummary[];
}

export function readCatalogue(raw: unknown): CatalogueCourse[] {
  return list(obj(raw).items).map((c) => ({
    id: str(c.id) ?? '', code: str(c.code) ?? '', name: i18n(c.name), delivery: str(c.delivery) ?? '',
    durationHours: num(c.durationHours) ?? (typeof c.durationHours === 'string' && c.durationHours !== '' ? Number(c.durationHours) : null), description: i18n(c.description), url: str(c.url),
    sessions: list(c.sessions).map((s) => ({
      id: str(s.id) ?? '', status: str(s.status) ?? '', startAt: str(s.startAt) ?? '', endAt: str(s.endAt) ?? '', venue: str(s.venue), trainer: str(s.trainer), seatsLeft: num(s.seatsLeft),
    })),
  }));
}

export async function fetchCatalogue(api: ApiClient, search = ''): Promise<CatalogueCourse[]> {
  const q = search.trim();
  return readCatalogue((await api.json('GET', `${ROOT}/catalogue${q ? `?search=${enc(q)}` : ''}`)).body);
}

export interface EnrolmentCheck {
  allowed: boolean;
  /** Server reason keys (prerequisites missing, already enrolled, over budget, ...). */
  reasons: string[];
  missingPrerequisites: string[];
  seatsLeft: number | null;
  willWaitlist: boolean;
  overBudget: boolean;
  existingStatus: string | null;
}

export function readEnrolmentCheck(raw: unknown): EnrolmentCheck {
  const p = obj(raw);
  return {
    allowed: p.allowed === true, reasons: strings(p.reasons), missingPrerequisites: strings(p.missingPrerequisites), seatsLeft: num(p.seatsLeft), willWaitlist: p.willWaitlist === true,
    overBudget: p.overBudget === true, existingStatus: str(p.existingStatus),
  };
}

export async function checkEnrolment(api: ApiClient, sessionId: string): Promise<EnrolmentCheck> {
  return readEnrolmentCheck((await api.json('GET', `${ROOT}/sessions/${enc(sessionId)}/enrolment-check`)).body);
}

export interface Enrolled {
  id: string;
  status: string;
  /** The approval request behind a nomination, when the route asks for one. */
  waitingForApproval: boolean;
}

/** Asks to be enrolled: the server applies prerequisites, seats, budget and the approval route (S1.50a). The employment is the signed-in person's own, never sent. */
export async function requestEnrolment(api: ApiClient, sessionId: string): Promise<Enrolled> {
  const p = obj((await api.json('POST', `${ROOT}/enrolments`, { sessionId })).body);
  const status = str(p.status) ?? '';
  return { id: str(p.id) ?? '', status, waitingForApproval: status === 'nominated' };
}

/** What the person thought of a session that is over: 1 to 5 and a text (HR reads it with the name). */
export async function sendFeedback(api: ApiClient, enrolmentId: string, rating: number, comment: string): Promise<void> {
  await api.json('POST', `${ROOT}/enrolments/${enc(enrolmentId)}/feedback`, { rating, comment });
}

export async function withdrawEnrolment(api: ApiClient, enrolmentId: string): Promise<void> {
  await api.json('POST', `${ROOT}/enrolments/${enc(enrolmentId)}/withdraw`, {});
}

// ------------------------------------------------------------------ words for the screens
/** The chip of an enrolment, requirement or certification status: a word code and a tone (text and a mark, never colour alone, MUX-05). */
export function learningChip(status: string): { code: string; tone: Tone } {
  const tone = (Object.keys(TONES) as Tone[]).find((k) => TONES[k]?.includes(status));
  return tone ? { code: status, tone } : { code: 'other', tone: 'info' };
}

const TONES: Partial<Record<Tone, string[]>> = {
  ok: ['enrolled', 'completed', 'attended', 'valid'],
  wait: ['nominated', 'waitlisted', 'due', 'expiring'],
  bad: ['overdue', 'expired', 'failed', 'no_show'],
  info: ['withdrawn', 'cancelled', 'waived'],
};

/** A server refusal key as the part of a text key the app owns (`errors.hrm.learning.x` -> `x`); anything unknown is `generic`. */
export function learningReasonCode(code: string | null): string {
  if (!code) return 'generic';
  const known = ['prerequisites', 'duplicate', 'full', 'closed', 'cancelled', 'over_budget', 'not_open', 'not_found', 'forbidden', 'changed'];
  const last = code.split('.').pop() ?? '';
  return known.includes(last) ? last : 'generic';
}

// ------------------------------------------------------------------ the phone's copy (OFF-01): the last list read, for reading without a connection
const KEEP_KEY = 'erp.learning.lastRead';

export interface LearningKept {
  savedAt: string;
  mine: MyLearning;
  requirements: Requirement[];
  certifications: Certification[];
}

/** Learning is read from the server; the last answer is kept in the encrypted store for reading offline. It holds course names, dates and outcomes only, never a file. */
export class LearningCache {
  constructor(private readonly store: KeyValueStore) {}

  async save(kept: LearningKept): Promise<void> {
    await this.store.set(KEEP_KEY, JSON.stringify(kept));
  }

  async read(): Promise<LearningKept | null> {
    const text = await this.store.get(KEEP_KEY);
    if (!text) return null;
    try {
      const p = obj(JSON.parse(text));
      return { savedAt: str(p.savedAt) ?? '', mine: readMyLearning(p.mine), requirements: readRequirements({ requirements: p.requirements }), certifications: readCertifications({ certifications: p.certifications }) };
    } catch {
      return null;
    }
  }

  async clear(): Promise<void> {
    await this.store.remove(KEEP_KEY);
  }
}
