// Shared fixtures of the learning screen tests (slice S1.50a): the shell and the stubbed server come from the expense kit (a shell with chosen permissions, a server that records every call with
// its raw body); here are the answers the learning endpoints give.
import type { CatalogueCourse, EnrolmentCheck, LearningRecord, LearningSession, MyEnrolment, MyLearning, RosterRow, SessionView } from '../../api/learning';

export { COMPANY, json, problem, raw, posts, sent, serve, shell, show, showRouted } from './expense-test-kit';

export const session = (extra: Partial<LearningSession> = {}): LearningSession => ({
  id: 's1', courseId: 'co1', status: 'open', startAt: '2099-03-02T04:30:00Z', endAt: '2099-03-02T12:30:00Z', venue: 'Room 1', locationId: null, trainer: 'Ayesha Khan', capacity: 10,
  seatsTaken: 4, seatsLeft: 6, waitlisted: 0, pending: 1, cancelReason: null, rowVersion: 3, ...extra,
});

export const course = (extra: Partial<CatalogueCourse> = {}): CatalogueCourse => ({
  id: 'co1', code: 'SAFE-1', name: { en: 'Workplace safety', ur: 'کام کی جگہ کی حفاظت' }, delivery: 'classroom', provider: 'Safety Institute', durationHours: '8.0000', description: { en: 'Basics of safety.' },
  costPerParticipant: '15000.0000', currencyCode: 'PKR', awardsCertification: 'Safety certificate', certificationValidMonths: 24, url: null, prerequisites: ['INTRO-0'], competencies: ['SAFETY'],
  sessions: [session()], ...extra,
});

export const check = (extra: Partial<EnrolmentCheck> = {}): EnrolmentCheck => ({
  allowed: true, reasons: [], missingPrerequisites: [], seatsLeft: 6, willWaitlist: false, cost: '15000.0000', currencyCode: 'PKR', overBudget: false, budget: '100000.0000', committed: '20000.0000',
  existingStatus: null, employmentId: 'e1', employeeNo: 'E-1', ...extra,
});

export const myEnrolment = (extra: Partial<MyEnrolment> = {}): MyEnrolment => ({
  id: 'n1', sessionId: 's1', courseId: 'co1', courseCode: 'SAFE-1', courseName: { en: 'Workplace safety', ur: 'کام کی جگہ کی حفاظت' }, status: 'enrolled', startAt: '2099-03-02T04:30:00Z', endAt: '2099-03-02T12:30:00Z',
  venue: 'Room 1', url: null, sessionStatus: 'open', overBudget: false, endReason: null, instanceId: null, canWithdraw: true, feedback: null, canGiveFeedback: false, ...extra,
});

export const record = (extra: Partial<LearningRecord> = {}): LearningRecord => ({
  id: 'r1', courseId: 'co1', courseCode: 'SAFE-1', title: 'Workplace safety', completedOn: '2026-02-10', hours: '8.0000', outcome: 'passed', score: '85.0000', attendancePct: '0.9000', result: 'Good',
  certificateFileId: 'f1', expiresOn: '2028-02-10', source: 'session', correctsRecordId: null, replaced: false, enrolmentId: 'n1', ...extra,
});

export const mine = (extra: Partial<MyLearning> = {}): MyLearning => ({
  employmentId: 'e1', employeeNo: 'E-1', name: 'Mona Me', canRecord: false, enrolments: [myEnrolment()], records: [record()], ...extra,
});

export const rosterRow = (extra: Partial<RosterRow> = {}): RosterRow => ({
  id: 'n1', employmentId: 'e1', employeeNo: 'E-1', name: 'Mona Me', status: 'enrolled', waitlistPosition: null, nominated: false, overBudget: false, attendancePct: null, assessmentScore: null,
  endReason: null, feedback: null, instanceId: null, rowVersion: 1, ...extra,
});

export const sessionView = (extra: Partial<SessionView> = {}): SessionView => ({
  session: session(), course: { id: 'co1', code: 'SAFE-1', name: { en: 'Workplace safety', ur: 'کام کی جگہ کی حفاظت' }, durationHours: '8.0000', delivery: 'classroom', url: null }, canManage: true,
  roster: [rosterRow(), rosterRow({ id: 'n2', employmentId: 'e2', employeeNo: 'E-2', name: 'Sana Colleague' }), rosterRow({ id: 'n3', employmentId: 'e3', employeeNo: 'E-3', name: 'Zain Waiting', status: 'waitlisted', waitlistPosition: 1, nominated: true, overBudget: true })],
  ...extra,
});

export const courseRow = (extra: Record<string, unknown> = {}) => ({
  id: 'co1', companyId: '00000000-0000-7000-8000-000000000001', code: 'SAFE-1', nameI18n: { en: 'Workplace safety', ur: 'حفاظت' }, delivery: 'classroom', provider: 'Safety Institute', durationHours: '8.0000',
  descriptionI18n: null, costPerParticipant: '15000.0000', currencyCode: 'PKR', awardsCertification: null, certificationValidMonths: null, url: null, prerequisiteCodes: ['INTRO-0'], competencies: ['SAFETY'], isActive: true,
  rowVersion: 2, ...extra,
});
