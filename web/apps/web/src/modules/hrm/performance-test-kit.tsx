// Shared fixtures of the performance screen tests (slice S1.49a): the shell and the stubbed server come from the expense kit (a shell with chosen permissions, a server that records every call with
// its raw body); here are the answers the performance endpoints give.
import type { Cycle, Goal, MyCycle, Participant } from '../../api/performance';

export { COMPANY, json, problem, posts, sent, serve, shell, show } from './expense-test-kit';
import { COMPANY } from './expense-test-kit';

export const PHASES = { goal_setting: '2026-01-15', self_review: '2026-11-01', manager_review: '2026-11-15', calibration_input: '2026-11-25', sign_off: '2026-12-05' };

export const cycle = (extra: Partial<Cycle> = {}): Cycle => ({
  id: 'cy1', companyId: COMPANY, name: 'Annual review 2026', cycleType: 'annual', periodStart: '2026-01-01', periodEnd: '2026-12-31', formId: 'f1', eligibilityRule: { conditions: [] }, phases: PHASES,
  reviewTypes: ['self', 'manager'], status: 'draft', openedAt: null, closedAt: null, participants: 2, rowVersion: 4, ...extra,
});

export const myCycle = (extra: Partial<MyCycle> = {}): MyCycle => ({
  cycleId: 'cy1', companyId: COMPANY, goalLevels: [], name: 'Annual review 2026', cycleType: 'annual', periodStart: '2026-01-01', periodEnd: '2026-12-31', status: 'goal_setting', phases: PHASES, participantId: 'p1', employmentId: 'e1',
  participantStatus: 'not_started', goalsByStatus: { draft: 1, agreed: 1 }, teamSize: 2, ...extra,
});

export const goal = (extra: Partial<Goal> = {}): Goal => ({
  id: 'g1', cycleId: 'cy1', ownerEmploymentId: 'e1', ownerNo: 'E-1', ownerName: 'Mona Me', orgUnitId: null, orgUnitName: null, level: 'person', parentGoalId: null, framework: 'kpi', title: 'Raise sales', description: 'Sell more.',
  weight: 0.4, target: { value: 100, unit: 'orders', direction: 'higher', start: 10 }, actual: { value: 40 }, dueDate: '2026-12-01', perspective: null, versionNo: 1, previousGoalId: null, progress: 0.35,
  status: 'in_progress', waiting: false, approvedAt: '2026-02-01T05:00:00Z', pendingVersionId: null, children: 0, rowVersion: 3, ...extra,
});

export const participant = (extra: Partial<Participant> = {}): Participant => ({
  id: 'p1', employmentId: 'e1', employeeNo: 'E-1', name: 'Mona Me', managerEmploymentId: 'e9', managerName: 'Boss Person', status: 'not_started', source: 'rule', reason: null, rowVersion: 1, ...extra,
});

export const forms = { items: [
  { id: 'f1', companyId: COMPANY, code: 'APPR', nameI18n: { en: 'Annual appraisal', ur: 'سالانہ تشخیص' }, purpose: 'appraisal', isActive: true, activeVersionId: 'v1', rowVersion: 1 },
  { id: 'f2', companyId: COMPANY, code: 'PROB', nameI18n: { en: 'Probation review' }, purpose: 'probation', isActive: true, activeVersionId: 'v2', rowVersion: 1 },
] };
