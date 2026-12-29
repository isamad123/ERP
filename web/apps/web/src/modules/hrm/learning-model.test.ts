// The pure rules of the learning screens (slice S1.50a; FR-HRM-LND-01 to LND-03): times in the company's zone, percent and fraction, the checks before the server is asked, the bodies sent,
// and exact decimals.
import { describe, expect, it } from 'vitest';
import { decimalJson, exactJson } from '../../api/learning';
import {
  checkCourse, checkRecord, checkResults, checkSession, courseBody, courseDraftOf, emptyCourse, emptyRecord, emptySession, fractionToPct, instantOf, isBookable, isSeated, knownError, parseCodes, partsOf,
  pctToFraction, recordBody, resultBody, resultDrafts, seatsOf, sessionBody, sessionDraftOf, trimZeros,
} from './learning-model';
import { courseRow, rosterRow, session } from './learning-test-kit';

const KARACHI = 'Asia/Karachi';

describe('FR-HRM-LND-02 clock times of a session', () => {
  it('turns a company clock time into an instant and back', () => {
    expect(instantOf('2026-12-01', '09:30', KARACHI)).toBe('2026-12-01T04:30:00Z');
    expect(partsOf('2026-12-01T04:30:00Z', KARACHI)).toEqual({ date: '2026-12-01', time: '09:30' });
    expect(partsOf('2026-12-01T20:00:00Z', KARACHI)).toEqual({ date: '2026-12-02', time: '01:00' });
  });
  it('follows the zone rules of a zone with summer time', () => {
    expect(instantOf('2026-07-01', '09:00', 'America/New_York')).toBe('2026-07-01T13:00:00Z');
    expect(instantOf('2026-01-15', '09:00', 'America/New_York')).toBe('2026-01-15T14:00:00Z');
  });
  it('refuses a date or time that is not valid', () => {
    expect(instantOf('2026-12-01', '9:30', KARACHI)).toBeNull();
    expect(instantOf('', '09:30', KARACHI)).toBeNull();
    expect(instantOf('2026-12-01', '24:00', KARACHI)).toBeNull();
  });
});

describe('FR-HRM-LND-02 the session form checks', () => {
  const ok = { ...emptySession('2026-12-01'), courseId: 'co1' };
  it('accepts a complete session and sends instants, trimmed text and a number or null for the capacity', () => {
    expect(checkSession(ok, KARACHI)).toEqual({});
    expect(sessionBody({ ...ok, venue: ' Room 1 ', trainer: 'A', capacity: '12' }, KARACHI, 4)).toEqual({
      courseId: 'co1', startAt: '2026-12-01T04:00:00Z', endAt: '2026-12-01T12:00:00Z', venue: 'Room 1', trainer: 'A', capacity: 12, rowVersion: 4,
    });
    expect(sessionBody(ok, KARACHI).capacity).toBeNull();
  });
  it('asks for a course, valid times, an end after the start and a whole capacity of at least 1', () => {
    const bad = { ...ok, courseId: '', startTime: '25:00', capacity: '0' };
    expect(checkSession(bad, KARACHI)).toEqual({ course: 'lrn.err.course', start: 'lrn.err.start', capacity: 'lrn.err.capacity' });
    expect(checkSession({ ...ok, endTime: '08:00' }, KARACHI).end).toBe('lrn.err.endBefore');
    expect(checkSession({ ...ok, capacity: '1.5' }, KARACHI).capacity).toBe('lrn.err.capacity');
  });
  it('reads a saved session back into the form in the company zone', () => {
    const draft = sessionDraftOf(session({ capacity: null }), KARACHI);
    expect(draft).toMatchObject({ courseId: 'co1', startDate: '2099-03-02', startTime: '09:30', endTime: '17:30', capacity: '' });
  });
});

describe('FR-HRM-LND-02 seats', () => {
  it('says unlimited, seats left or full', () => {
    expect(seatsOf({ seatsLeft: null })).toEqual({ kind: 'unlimited' });
    expect(seatsOf({ seatsLeft: 3 })).toEqual({ kind: 'left', count: 3 });
    expect(seatsOf({ seatsLeft: 0 })).toEqual({ kind: 'full' });
  });
  it('lets a seat be asked for only in an open session that has not begun', () => {
    const now = Date.parse('2026-11-30T00:00:00Z');
    expect(isBookable({ status: 'open', startAt: '2026-12-01T00:00:00Z' }, now)).toBe(true);
    expect(isBookable({ status: 'planned', startAt: '2026-12-01T00:00:00Z' }, now)).toBe(false);
    expect(isBookable({ status: 'open', startAt: '2026-11-29T00:00:00Z' }, now)).toBe(false);
  });
});

describe('FR-HRM-LND-03 attendance as a percent on screen and a fraction on the wire', () => {
  it('converts without a floating-point number', () => {
    expect(pctToFraction('90')).toBe('0.9');
    expect(pctToFraction('87.5')).toBe('0.875');
    expect(pctToFraction('5')).toBe('0.05');
    expect(pctToFraction('100')).toBe('1');
    expect(pctToFraction('0')).toBe('0');
    expect(pctToFraction('100.5')).toBeNull();
    expect(pctToFraction('101')).toBeNull();
    expect(pctToFraction('abc')).toBeNull();
    expect(pctToFraction('1.234')).toBeNull();
  });
  it('shows a stored fraction as the percent that was typed', () => {
    expect(fractionToPct('0.9000')).toBe('90');
    expect(fractionToPct('0.875')).toBe('87.5');
    expect(fractionToPct('1')).toBe('100');
    expect(fractionToPct('0.05')).toBe('5');
    expect(fractionToPct(null)).toBe('');
    expect(trimZeros('12.5000')).toBe('12.5');
    expect(trimZeros('10.0000')).toBe('10');
  });
});

describe('FR-HRM-LND-03 the learning record form', () => {
  const ok = { ...emptyRecord(), title: 'First aid', completedOn: '2026-11-01', outcome: 'passed' as const };
  it('needs a title, a date and an outcome; the numbers and the expiry are checked when given', () => {
    expect(checkRecord(emptyRecord())).toEqual({ title: 'lrn.err.title', completedOn: 'lrn.err.date', outcome: 'lrn.err.outcome' });
    expect(checkRecord(ok)).toEqual({});
    expect(checkRecord({ ...ok, hours: '1,5', score: 'x', attendance: '120', expiresOn: '2026-10-01' })).toEqual({ hours: 'lrn.err.number', score: 'lrn.err.number', attendance: 'lrn.err.percent', expiresOn: 'lrn.err.expiry' });
  });
  it('sends only what was filled, the attendance as a fraction and the person for an added record', () => {
    expect(recordBody({ ...ok, hours: '6', score: '70.5', attendance: '80', certificateFileId: 'f9', expiresOn: '2028-11-01' }, 'e1')).toEqual({
      employmentId: 'e1', title: 'First aid', completedOn: '2026-11-01', outcome: 'passed', hours: '6', score: '70.5', attendancePct: '0.8', certificateFileId: 'f9', expiresOn: '2028-11-01',
    });
    expect(recordBody(ok)).toEqual({ title: 'First aid', completedOn: '2026-11-01', outcome: 'passed' });
  });
});

describe('R-3198 the correction of a record with values the person was not shown', () => {
  const empty = { ...emptyRecord(), completedOn: '2026-11-01' };
  it('asks for nothing that was left out and does not send it; what was shown is still needed', () => {
    expect(checkRecord(empty, { completedOn: '2026-11-01' })).toEqual({});
    expect(recordBody(empty)).toEqual({ completedOn: '2026-11-01' });
    expect(checkRecord(empty, { completedOn: '2026-11-01', title: 'First aid' })).toEqual({ title: 'lrn.err.title' });
    expect(fractionToPct(undefined)).toBe('');
    expect(trimZeros(undefined)).toBe('');
  });
});

describe('FR-HRM-LND-03 the results of a session', () => {
  const roster = [rosterRow(), rosterRow({ id: 'n2', employmentId: 'e2', employeeNo: 'E-2', name: 'Sana' }), rosterRow({ id: 'n3', status: 'waitlisted', waitlistPosition: 1 })];
  it('asks a result of every person who holds a seat and of nobody else', () => {
    expect(roster.filter(isSeated)).toHaveLength(2);
    const drafts = resultDrafts(roster);
    expect(drafts.map((d) => d.enrolmentId)).toEqual(['n1', 'n2']);
    expect([...checkResults(drafts).keys()]).toEqual(['n1', 'n2']);
  });
  it('sends the outcome, attendance as a fraction and the certificate of each', () => {
    const drafts = resultDrafts(roster).map((d, i) => ({ ...d, outcome: i === 0 ? ('passed' as const) : ('no_show' as const), attendance: i === 0 ? '95' : '', score: i === 0 ? '88' : '' }));
    expect(checkResults(drafts).size).toBe(0);
    expect(resultBody(drafts)).toEqual([{ enrolmentId: 'n1', outcome: 'passed', attendancePct: '0.95', score: '88' }, { enrolmentId: 'n2', outcome: 'no_show' }]);
  });
});

describe('FR-HRM-LND-01 the course form', () => {
  const ok = { ...emptyCourse('c1'), code: 'FA-1', nameEn: 'First aid' };
  it('needs a company, a code without spaces, an English name; a cost needs a currency', () => {
    expect(checkCourse(emptyCourse())).toEqual({ company: 'lrn.err.company', code: 'lrn.err.code', name: 'lrn.err.name' });
    expect(checkCourse(ok)).toEqual({});
    expect(checkCourse({ ...ok, cost: '100' }).currency).toBe('lrn.err.currency');
    expect(checkCourse({ ...ok, cost: '100', currencyCode: 'PKR', url: 'ftp://x', validMonths: '0' })).toEqual({ url: 'lrn.err.url', months: 'lrn.err.months' });
  });
  it('sends the code lists as unique codes and empty fields as null', () => {
    expect(parseCodes('A, B  C;A')).toEqual(['A', 'B', 'C']);
    const body = courseBody({ ...ok, prerequisites: 'INTRO-0, INTRO-0', competencies: 'SAFETY', cost: '15000', currencyCode: 'PKR', nameUr: 'ابتدائی طبی امداد' }, 5);
    expect(body).toMatchObject({ code: 'FA-1', nameI18n: { en: 'First aid', ur: 'ابتدائی طبی امداد' }, prerequisiteCodes: ['INTRO-0'], competencies: ['SAFETY'], costPerParticipant: '15000', currencyCode: 'PKR', provider: null, descriptionI18n: null, rowVersion: 5 });
    expect(courseBody(ok).currencyCode).toBeNull();
  });
  it('reads a saved course into the form with the codes as text', () => {
    expect(courseDraftOf(courseRow() as never)).toMatchObject({ code: 'SAFE-1', nameEn: 'Workplace safety', durationHours: '8', cost: '15000', prerequisites: 'INTRO-0', competencies: 'SAFETY' });
  });
});

describe('FR-HRM-LND-02 the server refusals that have words of their own', () => {
  it('knows the learning keys and nothing else', () => {
    expect(knownError('errors.hrm.learning.prerequisites_missing')).toBe('prerequisites_missing');
    expect(knownError('errors.hrm.learning.something_new')).toBeNull();
    expect(knownError('errors.iam.denied')).toBeNull();
  });
});

describe('exact decimals', () => {
  it('reads costs and hours as the digits the server wrote and writes them back as numbers', () => {
    const read = exactJson<{ cost: string; hours: string; seatsLeft: number }>('{"cost":15000.1000,"hours":0.1,"seatsLeft":3}');
    expect(read).toEqual({ cost: '15000.1000', hours: '0.1', seatsLeft: 3 });
    expect(decimalJson({ hours: '0.1', score: '70.50', title: 'x' })).toBe('{"hours":0.1,"score":70.50,"title":"x"}');
  });
});
