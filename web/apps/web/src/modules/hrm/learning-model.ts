// The pure rules of the learning screens (slice S1.50a; FR-HRM-LND-01 to LND-03): clock times of a session turned into instants of the company's time zone and back, the checks each form makes
// before it asks the server (the server checks again), the bodies that are sent, attendance as a percent on screen and a fraction on the wire, and the server's refusal keys that have words
// of their own. Decimals stay strings, never numbers.
import type { CourseBody, CourseRow, LearningSession, Names, Outcome, ResultLine, RecordBody, RosterRow, SessionBody } from '../../api/learning';

export const OUTCOMES: Outcome[] = ['passed', 'failed', 'completed', 'attended', 'no_show'];
export const SESSION_FILTERS = ['', 'planned', 'open', 'completed', 'cancelled'] as const;
export const DELIVERIES = ['classroom', 'online', 'external', 'on_the_job', 'blended'] as const;
export const TIME = /^([01]\d|2[0-3]):[0-5]\d$/;
export const DATE = /^\d{4}-\d{2}-\d{2}$/;
export const DECIMAL = /^\d{1,13}(\.\d{1,4})?$/;

/** The refusal keys of the learning service that have words of their own in the lazy catalogue (`lrn.err.<last part>`). */
export const KNOWN_ERRORS = [
  'required', 'prerequisites_missing', 'already_enrolled', 'not_open', 'already_started', 'use_withdraw', 'capacity_below_seats', 'participants_missing', 'participant_unknown',
  'already_corrected', 'file_unknown', 'session_not_held', 'not_planned', 'period_invalid', 'capacity_invalid', 'outcome_invalid', 'percent_invalid', 'score_invalid', 'hours_invalid',
  'expiry_invalid', 'course_unknown', 'session_unknown', 'course_locked', 'employment_closed', 'not_withdrawable', 'session_ended', 'no_participants', 'too_many',
] as const;
const PREFIX = 'errors.hrm.learning.';

/** The part after `errors.hrm.learning.` when the catalogue has words for it. */
export function knownError(key: string): string | null {
  if (!key.startsWith(PREFIX)) return null;
  const last = key.slice(PREFIX.length);
  return (KNOWN_ERRORS as readonly string[]).includes(last) ? last : null;
}

// ------------------------------------------------------------------------------------------------------------------ times

function offsetMinutes(at: Date, timeZone: string): number {
  const parts = new Intl.DateTimeFormat('en-CA', { timeZone, hourCycle: 'h23', year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit' }).formatToParts(at);
  const n = (type: string) => Number(parts.find((p) => p.type === type)?.value ?? '0');
  return (Date.UTC(n('year'), n('month') - 1, n('day'), n('hour'), n('minute'), n('second')) - Math.floor(at.getTime() / 1000) * 1000) / 60000;
}

/** A clock time of a day in the company's time zone as an instant (ISO, UTC); null when the date or time is not valid. */
export function instantOf(date: string, time: string, timeZone: string): string | null {
  if (!DATE.test(date) || !TIME.test(time)) return null;
  const [y, m, d] = date.split('-').map(Number) as [number, number, number];
  const [h, min] = time.split(':').map(Number) as [number, number];
  const wall = Date.UTC(y, m - 1, d, h, min);
  let guess = wall - offsetMinutes(new Date(wall), timeZone) * 60000;
  guess = wall - offsetMinutes(new Date(guess), timeZone) * 60000;
  return new Date(guess).toISOString().replace('.000Z', 'Z');
}

/** The date (yyyy-MM-dd) and time (HH:mm) of an instant in the company's time zone. */
export function partsOf(iso: string, timeZone: string): { date: string; time: string } {
  const parts = new Intl.DateTimeFormat('en-CA', { timeZone, hourCycle: 'h23', year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' }).formatToParts(new Date(iso));
  const p = (type: string) => parts.find((x) => x.type === type)?.value ?? '';
  return { date: `${p('year')}-${p('month')}-${p('day')}`, time: `${p('hour')}:${p('minute')}` };
}

// ------------------------------------------------------------------------------------------------------------------ sessions

export interface SessionDraft { courseId: string; startDate: string; startTime: string; endDate: string; endTime: string; venue: string; trainer: string; capacity: string }
export type SessionField = 'course' | 'start' | 'end' | 'capacity';
export type SessionErrors = Partial<Record<SessionField, string>>;

export const emptySession = (today = ''): SessionDraft => ({ courseId: '', startDate: today, startTime: '09:00', endDate: today, endTime: '17:00', venue: '', trainer: '', capacity: '' });

export function sessionDraftOf(s: LearningSession, timeZone: string): SessionDraft {
  const a = partsOf(s.startAt, timeZone);
  const b = partsOf(s.endAt, timeZone);
  return { courseId: s.courseId, startDate: a.date, startTime: a.time, endDate: b.date, endTime: b.time, venue: s.venue ?? '', trainer: s.trainer ?? '', capacity: s.capacity === null ? '' : String(s.capacity) };
}

export function checkSession(d: SessionDraft, timeZone: string): SessionErrors {
  const errors: SessionErrors = {};
  if (!d.courseId) errors.course = 'lrn.err.course';
  const start = instantOf(d.startDate, d.startTime, timeZone);
  const end = instantOf(d.endDate, d.endTime, timeZone);
  if (!start) errors.start = 'lrn.err.start';
  if (!end) errors.end = 'lrn.err.end';
  else if (start && end <= start) errors.end = 'lrn.err.endBefore';
  if (d.capacity.trim() !== '' && !/^[1-9]\d{0,5}$/.test(d.capacity.trim())) errors.capacity = 'lrn.err.capacity';
  return errors;
}

export function sessionBody(d: SessionDraft, timeZone: string, rowVersion?: number): SessionBody {
  return {
    ...(d.courseId ? { courseId: d.courseId } : {}), startAt: instantOf(d.startDate, d.startTime, timeZone) ?? '', endAt: instantOf(d.endDate, d.endTime, timeZone) ?? '',
    venue: d.venue.trim(), trainer: d.trainer.trim(), capacity: d.capacity.trim() === '' ? null : Number(d.capacity.trim()), ...(rowVersion === undefined ? {} : { rowVersion }),
  };
}

export type SeatsState = { kind: 'unlimited' } | { kind: 'left'; count: number } | { kind: 'full' };
export function seatsOf(s: Pick<LearningSession, 'seatsLeft'>): SeatsState {
  if (s.seatsLeft === null) return { kind: 'unlimited' };
  return s.seatsLeft > 0 ? { kind: 'left', count: s.seatsLeft } : { kind: 'full' };
}

/** A session a person can still ask a seat in: open and not yet begun. */
export const isBookable = (s: Pick<LearningSession, 'status' | 'startAt'>, now: number): boolean => s.status === 'open' && new Date(s.startAt).getTime() > now;

/** The name of an i18n object in the language (falls back to English, then any). */
export function nameIn(names: Names | string | null | undefined, locale: string): string {
  if (!names) return '';
  if (typeof names === 'string') return names;
  return names[locale] ?? names.en ?? Object.values(names)[0] ?? '';
}

// ------------------------------------------------------------------------------------------------------------------ percent and decimals

/** "90" or "87.5" (percent) as the fraction the server keeps ("0.9", "0.875"), without a floating-point number; null when it is not a percent from 0 to 100. */
export function pctToFraction(text: string): string | null {
  const t = text.trim();
  if (!/^\d{1,3}(\.\d{1,2})?$/.test(t)) return null;
  const [i = '0', f = ''] = t.split('.');
  if (Number(i) > 100 || (Number(i) === 100 && Number(f || '0') > 0)) return null;
  const digits = `${i.padStart(3, '0')}${f.padEnd(2, '0')}`; // hundreds, tens, units, then two places
  const whole = digits.slice(0, 1);
  const frac = digits.slice(1).replace(/0+$/, '');
  return frac ? `${whole}.${frac}` : whole;
}

/** "0.9000" (a fraction) as the percent typed on screen ("90"). */
export function fractionToPct(fraction: string | null | undefined): string {
  if (fraction === null || fraction === undefined || fraction === '') return '';
  const [i = '0', f = ''] = fraction.split('.');
  const frac = f.padEnd(2, '0');
  const whole = `${i}${frac.slice(0, 2)}`.replace(/^0+(?=\d)/, '');
  const rest = frac.slice(2).replace(/0+$/, '');
  return rest ? `${whole}.${rest}` : whole;
}

/** "12.5000" -> "12.5"; "10.0000" -> "10". */
export function trimZeros(value: string | null | undefined): string {
  if (value === null || value === undefined) return '';
  return value.includes('.') ? value.replace(/0+$/, '').replace(/\.$/, '') : value;
}

export const isDecimal = (text: string): boolean => DECIMAL.test(text.trim());

/** Codes typed as "A, B  C" are a list of unique codes. */
export const parseCodes = (text: string): string[] => [...new Set(text.split(/[\s,;]+/).map((c) => c.trim()).filter(Boolean))];
export const codesText = (codes: string[] | null | undefined): string => (codes ?? []).join(', ');

// ------------------------------------------------------------------------------------------------------------------ records

export interface RecordDraft {
  courseId: string; title: string; completedOn: string; hours: string; outcome: Outcome | ''; score: string; attendance: string; result: string; certificateFileId: string; expiresOn: string;
}
export type RecordField = 'title' | 'completedOn' | 'hours' | 'outcome' | 'score' | 'attendance' | 'expiresOn';
export type RecordErrors = Partial<Record<RecordField, string>>;

export const emptyRecord = (): RecordDraft => ({ courseId: '', title: '', completedOn: '', hours: '', outcome: '', score: '', attendance: '', result: '', certificateFileId: '', expiresOn: '' });

/** `was`: the record being corrected. A value the server left out of it (R-3198) may stay empty: it is then not sent, and the server keeps the stored one. */
export function checkRecord(d: RecordDraft, was?: Partial<{ title: string; completedOn: string; outcome: Outcome }>): RecordErrors {
  const errors: RecordErrors = {};
  const kept = (field: 'title' | 'completedOn' | 'outcome') => was !== undefined && was[field] === undefined && d[field].trim() === '';
  if (d.title.trim() === '' && !kept('title')) errors.title = 'lrn.err.title';
  if (!DATE.test(d.completedOn) && !kept('completedOn')) errors.completedOn = 'lrn.err.date';
  if (d.hours.trim() !== '' && !isDecimal(d.hours)) errors.hours = 'lrn.err.number';
  if (d.outcome === '' && !kept('outcome')) errors.outcome = 'lrn.err.outcome';
  if (d.score.trim() !== '' && !isDecimal(d.score)) errors.score = 'lrn.err.number';
  if (d.attendance.trim() !== '' && pctToFraction(d.attendance) === null) errors.attendance = 'lrn.err.percent';
  if (d.expiresOn !== '' && (!DATE.test(d.expiresOn) || d.expiresOn < d.completedOn)) errors.expiresOn = 'lrn.err.expiry';
  return errors;
}

const optional = <K extends string>(key: K, value: string | undefined): Partial<Record<K, string>> => (value && value.trim() !== '' ? ({ [key]: value.trim() } as Record<K, string>) : {});

export function recordBody(d: RecordDraft, employmentId?: string): RecordBody {
  return {
    ...(employmentId ? { employmentId } : {}), ...optional('courseId', d.courseId), ...optional('title', d.title), ...optional('completedOn', d.completedOn), ...(d.outcome === '' ? {} : { outcome: d.outcome }), ...optional('hours', d.hours),
    ...optional('score', d.score), ...(d.attendance.trim() !== '' ? { attendancePct: pctToFraction(d.attendance) ?? '' } : {}), ...optional('result', d.result),
    ...optional('certificateFileId', d.certificateFileId), ...optional('expiresOn', d.expiresOn),
  };
}

// ------------------------------------------------------------------------------------------------------------------ results of a session

export interface ResultDraft {
  enrolmentId: string; employeeNo: string; name: string; outcome: Outcome | ''; attendance: string; score: string; result: string; certificateFileId: string;
}
export type ResultErrors = Partial<Record<'outcome' | 'attendance' | 'score', string>>;

/** The people who hold a seat (enrolled) are the ones who get a result; waitlisted and waiting ones do not. */
export const isSeated = (r: Pick<RosterRow, 'status'>): boolean => r.status === 'enrolled';

export function resultDrafts(roster: RosterRow[]): ResultDraft[] {
  return roster.filter(isSeated).map((r) => ({ enrolmentId: r.id, employeeNo: r.employeeNo ?? '', name: r.name ?? '', outcome: '', attendance: '', score: '', result: '', certificateFileId: '' }));
}

export function checkResults(rows: ResultDraft[]): Map<string, ResultErrors> {
  const found = new Map<string, ResultErrors>();
  for (const r of rows) {
    const errors: ResultErrors = {};
    if (r.outcome === '') errors.outcome = 'lrn.err.outcome';
    if (r.attendance.trim() !== '' && pctToFraction(r.attendance) === null) errors.attendance = 'lrn.err.percent';
    if (r.score.trim() !== '' && !isDecimal(r.score)) errors.score = 'lrn.err.number';
    if (Object.keys(errors).length > 0) found.set(r.enrolmentId, errors);
  }
  return found;
}

export function resultBody(rows: ResultDraft[]): ResultLine[] {
  return rows.map((r) => ({
    enrolmentId: r.enrolmentId, outcome: r.outcome as Outcome, ...(r.attendance.trim() !== '' ? { attendancePct: pctToFraction(r.attendance) ?? '' } : {}), ...optional('score', r.score),
    ...optional('result', r.result), ...optional('certificateFileId', r.certificateFileId),
  }));
}

/** The status of an enrolment as one of the product's status chips. */
export const CHIP: Record<string, 'pending' | 'approved' | 'info' | 'rejected' | 'inactive' | 'blocked'> = {
  nominated: 'pending', enrolled: 'approved', waitlisted: 'info', withdrawn: 'inactive', attended: 'approved', completed: 'approved', failed: 'rejected', no_show: 'blocked', cancelled: 'inactive',
};

export const END_REASONS = ['withdrawn', 'session_cancelled', 'session_closed', 'session_ended', 'rejected', 'returned', 'cancelled'] as const;
export const SOURCES = ['session', 'internal', 'external', 'correction', 'online'] as const;
/** True when the value has words of its own in the catalogue (otherwise the code is shown as it is). */
export const isOneOf = (list: readonly string[], value: string): boolean => list.includes(value);

// ------------------------------------------------------------------------------------------------------------------ courses (HR)

export interface CourseDraft {
  companyId: string; code: string; nameEn: string; nameUr: string; descriptionEn: string; descriptionUr: string; delivery: string; provider: string; durationHours: string; cost: string;
  currencyCode: string; awards: string; validMonths: string; url: string; prerequisites: string; competencies: string; isActive: boolean;
}
export type CourseField = 'company' | 'code' | 'name' | 'delivery' | 'duration' | 'cost' | 'currency' | 'months' | 'url';
export type CourseErrors = Partial<Record<CourseField, string>>;

export const emptyCourse = (companyId = ''): CourseDraft => ({
  companyId, code: '', nameEn: '', nameUr: '', descriptionEn: '', descriptionUr: '', delivery: 'classroom', provider: '', durationHours: '', cost: '', currencyCode: '', awards: '', validMonths: '',
  url: '', prerequisites: '', competencies: '', isActive: true,
});

export function checkCourse(d: CourseDraft): CourseErrors {
  const errors: CourseErrors = {};
  if (d.companyId === '') errors.company = 'lrn.err.company';
  if (!/^\S{1,40}$/.test(d.code.trim())) errors.code = 'lrn.err.code';
  if (d.nameEn.trim() === '') errors.name = 'lrn.err.name';
  if (d.delivery === '') errors.delivery = 'lrn.err.delivery';
  if (d.durationHours.trim() !== '' && !isDecimal(d.durationHours)) errors.duration = 'lrn.err.number';
  if (d.cost.trim() !== '' && !isDecimal(d.cost)) errors.cost = 'lrn.err.number';
  if (d.cost.trim() !== '' && !/^[A-Z]{3}$/.test(d.currencyCode.trim())) errors.currency = 'lrn.err.currency';
  if (d.validMonths.trim() !== '' && !/^[1-9]\d{0,3}$/.test(d.validMonths.trim())) errors.months = 'lrn.err.months';
  if (d.url.trim() !== '' && !/^https?:\/\/\S+$/i.test(d.url.trim())) errors.url = 'lrn.err.url';
  return errors;
}

const nonEmpty = (en: string, ur: string): Record<string, string> => ({ ...(en.trim() ? { en: en.trim() } : {}), ...(ur.trim() ? { ur: ur.trim() } : {}) });
const orNull = (text: string): string | null => (text.trim() === '' ? null : text.trim());

export function courseBody(d: CourseDraft, rowVersion?: number): CourseBody {
  const description = nonEmpty(d.descriptionEn, d.descriptionUr);
  return {
    companyId: d.companyId, code: d.code.trim(), nameI18n: nonEmpty(d.nameEn, d.nameUr), delivery: d.delivery, provider: orNull(d.provider), durationHours: orNull(d.durationHours),
    descriptionI18n: Object.keys(description).length > 0 ? description : null, costPerParticipant: orNull(d.cost), currencyCode: d.cost.trim() === '' ? null : d.currencyCode.trim(),
    awardsCertification: orNull(d.awards), certificationValidMonths: d.validMonths.trim() === '' ? null : Number(d.validMonths.trim()), url: orNull(d.url),
    prerequisiteCodes: parseCodes(d.prerequisites), competencies: parseCodes(d.competencies), isActive: d.isActive, ...(rowVersion === undefined ? {} : { rowVersion }),
  };
}

export function courseDraftOf(c: CourseRow): CourseDraft {
  return {
    companyId: c.companyId, code: c.code, nameEn: c.nameI18n.en ?? '', nameUr: c.nameI18n.ur ?? '', descriptionEn: c.descriptionI18n?.en ?? '', descriptionUr: c.descriptionI18n?.ur ?? '', delivery: c.delivery,
    provider: c.provider ?? '', durationHours: trimZeros(c.durationHours), cost: trimZeros(c.costPerParticipant), currencyCode: c.currencyCode ?? '', awards: c.awardsCertification ?? '',
    validMonths: c.certificationValidMonths === null ? '' : String(c.certificationValidMonths), url: c.url ?? '', prerequisites: codesText(c.prerequisiteCodes), competencies: codesText(c.competencies), isActive: c.isActive,
  };
}
