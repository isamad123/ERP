// Shared fixtures of the review screen tests (slice S1.49b): the answers the review endpoints give, and a routed render of the screen.
import { Route, Routes } from 'react-router';
import ReviewsScreen from './reviews';
import type { FormView } from '../../api/forms';
import type { AssignmentForm, InboxItem, ParticipantReviews, ResultsShown } from '../../api/reviews';
import { json, serve, shell, show } from './performance-test-kit';

export { json, problem, posts, sent, shell, serve } from './performance-test-kit';
export { cycle, myCycle } from './performance-test-kit';

export const FORM: FormView = {
  id: 'v1', formId: 'f1', code: 'APPR', nameI18n: { en: 'Appraisal' }, purpose: 'appraisal', version: 1, status: 'active', roles: ['employee', 'manager'],
  scales: [{ code: 's5', name: { en: 'One to five' }, min: 1, max: 5 }],
  blocks: [
    { id: 'q1', kind: 'rating', label: { en: 'Quality of work' }, scale: 's5', mandatory: true },
    { id: 'c1', kind: 'long_text', label: { en: 'Comments on work' } },
  ],
};

export const inboxItem = (extra: Partial<InboxItem> = {}): InboxItem => ({
  assignmentId: 'a1', reviewType: 'manager', status: 'pending', dueDate: '2026-11-20', cycleId: 'cy1', cycleName: 'Annual review 2026', cycleStatus: 'in_progress', answerable: true, isAnonymous: false,
  subject: { employmentId: 'e2', employeeNo: 'E-2', name: 'Sana Colleague' }, ...extra,
});

export const assignment = (extra: Partial<AssignmentForm> = {}): AssignmentForm => ({
  assignmentId: 'a1', reviewType: 'manager', status: 'in_progress', isAnonymous: false, dueDate: '2026-11-20', cycleName: 'Annual review 2026', subject: { employeeNo: 'E-2', name: 'Sana Colleague' },
  canEdit: true, rowVersion: 7, responseStatus: 'draft', answers: { c1: 'Good so far' }, form: FORM, ...extra,
});

export const reviewers = (extra: Partial<ParticipantReviews> = {}): ParticipantReviews => ({
  participantId: 'p2', cycle: { id: 'cy1', name: 'Annual review 2026', status: 'in_progress' }, status: 'manager_review', subjectIsMe: false, canManage: true, canPropose: false, signedOffAt: null,
  groups: [
    { reviewType: 'manager', anonymous: false, reviewers: [{ assignmentId: 'm1', reviewerEmploymentId: 'e9', employeeNo: 'E-9', name: 'Boss Person', status: 'pending', dueDate: '2026-11-20' }] },
    { reviewType: 'peer', anonymous: true, waiting: true, invited: 3, answered: null, minRespondents: 3, complete: false },
  ],
  proposals: [{ assignmentId: 'pr1', reviewType: 'peer', reviewerEmploymentId: 'e7', employeeNo: 'E-7', name: 'Pia Proposed', source: 'employee' }], ...extra,
});

export const released = (extra: Partial<ResultsShown> = {}): ResultsShown => ({
  participantId: 'p2', released: true, status: 'signed_off', cycle: { id: 'cy1', name: 'Annual review 2026' }, subject: { employmentId: 'e2', employeeNo: 'E-2', name: 'Sana Colleague' }, subjectIsMe: false,
  minRespondents: 3, form: FORM, final: { rating: 'Exceeds', score: 4.25, inForce: 'Exceeds' }, managerScore: 4.5,
  signoff: { requestedAt: null, waiting: false, signedOffAt: null, acknowledgedAt: null, comment: null, rowVersion: 1 },
  groups: [], ...extra,
});

export const ME = { employments: [{ id: 'e1', employeeNo: 'E-1' }], cycles: [] as unknown[] };

/** Answers of every endpoint the screens ask, with the test's own routes first. */
export function stub(own: (m: string, u: string, body: Record<string, unknown> | undefined) => Response | undefined = () => undefined) {
  serve((m, u, body) => {
    const mine = own(m, u, body);
    if (mine) return mine;
    if (u === '/api/hrm/performance/cycles') return json({ items: [
      { id: 'cy1', companyId: 'c1', name: 'Annual review 2026', cycleType: 'annual', periodStart: '2026-01-01', periodEnd: '2026-12-31', formId: 'f1', eligibilityRule: { conditions: [] }, phases: {}, reviewTypes: ['self', 'manager'], status: 'in_progress', openedAt: null, closedAt: null, participants: 2, rowVersion: 1 },
      { id: 'cy0', companyId: 'c1', name: 'Annual review 2025', cycleType: 'annual', periodStart: '2025-01-01', periodEnd: '2025-12-31', formId: 'f1', eligibilityRule: { conditions: [] }, phases: {}, reviewTypes: ['self', 'manager'], status: 'closed', openedAt: null, closedAt: null, participants: 2, rowVersion: 1 },
    ] });
    if (u === '/api/hrm/performance/my') return json(ME);
    if (u.startsWith('/api/hrm/employee-list')) return json({ items: [{ id: 'e5', employeeNo: 'E-5', status: 'active', companyId: 'c1' }, { id: 'e6', employeeNo: 'E-6', status: 'active', companyId: 'c1' }] });
    return json({});
  });
}

export function open(path: string, permissions: string[], locale: 'en' | 'ur' = 'en') {
  show(<Routes><Route path="/performance/reviews/*" element={<ReviewsScreen />} /></Routes>, shell(permissions), path, locale);
}
