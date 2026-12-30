// The talent and planning screens of S1.73e (FR-HRM-PRF-05 to PRF-08, LND-09, WFP-01, WFP-02, FR-XM-32): the key flow of each, the denied, empty and error states, amounts and ratings only as the server sends
// them, and one screen in Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import { hrmScreens } from '../hrm';
import CalibrationScreen from './calibration';
import CheckInsScreen from './check-ins';
import FeedbackScreen from './feedback';
import HeadcountPlansScreen from './headcount-plans';
import ImprovementPlansScreen from './improvement-plans';
import SuccessionScreen from './succession';
import { BudgetTab } from './training-budget';
import REQUESTS from '../../../../../../tests/WebAnswers/requisition-list.json';
import { COMPANY, json, posts, problem, serve, shell, show } from './expense-test-kit';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const who = (id: string, no: string, name: string) => ({ employmentId: id, employeeNo: no, name });
const CYCLE = { id: 'cy1', companyId: COMPANY, name: 'Year 2026', cycleType: 'annual', periodStart: '2026-01-01', periodEnd: '2026-12-31', status: 'reviewing', phases: {}, reviewTypes: ['manager'], rowVersion: 4 };
const CALIBRATION = {
  cycleId: 'cy1', cycleStatus: 'reviewing', total: 2, adjusted: 0, guideline: { enforce: true, ratings: [{ rating: '5', maxPercent: 20 }] }, counts: { '5': 1, '3': 1 },
  breaches: [{ rating: '5', count: 1, total: 2, percent: 50, maxPercent: 20 }], byUnit: [], byManager: [{ managerEmploymentId: null, employeeNo: null, name: null, total: 2, counts: { '5': 1, '3': 1 } }],
  pending: [{ adjustmentId: 'a1', participantId: 'p1', employmentId: 'e1', employeeNo: 'E-1', name: 'Amna Khan', original: '5', proposed: '4', reason: 'Panel view', instanceId: 'i1' }],
};
const CALIBRATE = ['hrm.calibration_adjustments.manage', 'hrm.talent_placements.manage', 'hrm.review_cycles.read'];
const rules = { id: 'cy1', companyId: COMPANY, rowVersion: 4, calibrationGuideline: null, gridRules: { performanceBands: [{ code: 'High', minScore: 4 }, { code: 'Low', minScore: 0 }], potentialBands: ['Ready', 'Later'] } };
const calibrationServer = (url: string) => {
  if (url.startsWith('/api/hrm/performance/cycles/cy1/calibration')) return json(CALIBRATION);
  if (url.startsWith('/api/hrm/performance/cycles/cy1/talent-grid')) return json({ cycleId: 'cy1', performanceBands: ['High', 'Low'], potentialBands: ['Ready', 'Later'], unplaced: 1, cells: [], members: [{ employmentId: 'e1', employeeNo: 'E-1', name: 'Amna Khan', performanceBand: 'High', performanceSource: 'review', workedOutBand: 'High', potentialBand: null, reason: null }] });
  if (url.startsWith('/api/hrm/performance/cycles')) return json({ items: [CYCLE] });
  if (url.startsWith('/api/hrm/review-cycles/cy1')) return json(rules);
  if (url.startsWith('/api/org/org-units')) return json({ items: [] });
  return json({});
};

describe('S1.73e the declared screens', () => {
  it('declares them under their licence features with a permission and a component', () => {
    const ids = ['calibration', 'feedback', 'check-ins', 'improvement-plans', 'headcount-plans', 'succession'];
    const found = hrmScreens.filter((s) => ids.includes(s.id));
    expect(found.map((s) => s.id).sort()).toEqual([...ids].sort());
    expect(found.every((s) => s.permission && s.component && s.feature)).toBe(true);
  });
});

describe('FR-HRM-PRF-05 and PRF-06 calibration and the 9-box grid', () => {
  const at = <Routes><Route path="/performance/calibration/*" element={<CalibrationScreen />} /></Routes>;

  it('shows the spread against the guideline, the waiting change and the grid', async () => {
    serve((_m, url) => calibrationServer(url));
    show(at, shell(CALIBRATE), '/performance/calibration');
    expect(await screen.findByText(/Rating 5: 50% of people, limit 20%/)).toBeTruthy();
    expect(screen.getByText('From 5 to 4')).toBeTruthy();
    const user = userEvent.setup();
    await user.click(screen.getByRole('tab', { name: '9-box grid' }));
    expect(await screen.findByRole('button', { name: 'Place E-1 Amna Khan' })).toBeTruthy();
  });

  it('is denied without either permission and asks nothing', () => {
    serve(() => json({}));
    show(at, shell(['hrm.review_cycles.read']), '/performance/calibration');
    expect(screen.getByText('You cannot see this page')).toBeTruthy();
    expect(posts()).toHaveLength(0);
  });

  it('reads right to left in Urdu', async () => {
    serve((_m, url) => calibrationServer(url));
    show(at, shell(CALIBRATE), '/performance/calibration', 'ur');
    expect(await screen.findByRole('tab', { name: '9 خانوں کا جدول' })).toBeTruthy();
  });
});

describe('FR-HRM-PRF-07 feedback and one-on-ones', () => {
  it('lists what was received and offers to give', async () => {
    serve((_m, url) => (url.startsWith('/api/hrm/my/feedback') ? json({ items: [{ id: 'f1', kind: 'recognition', visibility: 'private', body: 'Well done', givenAt: '2026-12-01T10:00:00Z', from: who('e2', 'E-2', 'Sana'), to: who('e1', 'E-1', 'Mona') }] }) : json({})));
    show(<FeedbackScreen />, shell(['hrm.feedback_entries.give']));
    expect(await screen.findByText('Well done')).toBeTruthy();
    expect(screen.getByRole('heading', { name: 'From E-2 Sana' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Give feedback' })).toBeTruthy();
    expect(screen.queryByRole('tab', { name: 'About a person' })).toBeNull();
  });

  it('adds an agenda item to a one-on-one and lets only the manager close it', async () => {
    serve((method, url) => {
      if (method === 'POST') return json({});
      return url.startsWith('/api/hrm/my/check-ins') ? json({ items: [{ id: 'c1', meetingDate: '2026-12-10', status: 'planned', agenda: [], notes: null, rowVersion: 1, iAmManager: false, manager: { employmentId: 'm1', name: 'Zed Lead' }, employee: who('e1', 'E-1', 'Mona') }] }) : json({});
    });
    show(<CheckInsScreen />, shell(['hrm.check_ins.use']));
    const user = userEvent.setup();
    await user.type(await screen.findByRole('textbox', { name: 'New agenda item' }), 'Workload');
    await user.click(screen.getByRole('button', { name: 'Add to the agenda' }));
    expect(posts()[0]?.url).toBe('/api/hrm/check-ins/c1/change');
    expect(posts()[0]?.body).toEqual({ addAgenda: ['Workload'] });
    expect(screen.queryByRole('button', { name: /Mark as held/ })).toBeNull();
  });
});

describe('FR-HRM-PRF-08 improvement plans', () => {
  const plan = {
    id: 'pl1', status: 'draft', startDate: '2026-12-01', endDate: '2027-02-28', reason: 'Support needed', outcome: null, outcomeNote: null, activatedAt: null, employee: who('e1', 'E-1', 'Amna'), owner: null,
    items: [{ id: 'it1', kind: 'objective', title: 'Meet the dates', dueDate: '2027-01-31', status: 'open', note: null }],
  };

  it('lets HR start a draft and shows the server\'s refusal in its words', async () => {
    serve((method, url) => (method === 'POST' ? problem('errors.hrm.talent.plan_needs_objective') : url === '/api/hrm/improvement-plans' ? json({ items: [plan] }) : json({ items: [] })));
    show(<ImprovementPlansScreen />, shell(['hrm.improvement_plans.oversee']));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Start the plan of E-1 Amna' }));
    expect(await screen.findByText('A plan needs at least one objective before it can start.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Draft a plan' })).toBeNull();
  });

  it('shows the person their own plan without any action', async () => {
    serve((_m, url) => (url.startsWith('/api/hrm/my/improvement-plans') ? json({ items: [{ ...plan, status: 'active' }] }) : json({ items: [] })));
    show(<ImprovementPlansScreen />, shell(['hrm.improvement_plans.read_own']));
    expect(await screen.findByText('Support needed')).toBeTruthy();
    expect(screen.queryByRole('button', { name: /plan of|Add an item|Record result/ })).toBeNull();
  });
});

describe('FR-HRM-WFP-01 headcount plans', () => {
  const at = <Routes><Route path="/planning/headcount/*" element={<HeadcountPlansScreen />} /></Routes>;
  const row = { id: 'h1', orgUnitId: 'u1', name: 'Operations 2027', scenario: 'base', periodStart: '2027-01-01', periodEnd: '2027-12-31', status: 'draft', growthPercent: 5, budgetAmount: null, currencyCode: null, plannedHeadcount: 12, lines: 1 };

  it('shows no amount when the server sends none', async () => {
    serve(() => json({ items: [row] }));
    show(at, shell(['hrm.headcount_plans.read']), '/planning/headcount');
    const table = await screen.findByRole('table', { name: 'Headcount plans' });
    expect(within(table).getByText('12')).toBeTruthy();
    expect(within(table).queryByText(/PKR/)).toBeNull();
    expect(screen.queryByRole('button', { name: 'New plan' })).toBeNull();
  });

  it('approves a draft', async () => {
    serve((method, url) => {
      if (method === 'POST') return json({});
      if (url.startsWith('/api/hrm/planning/headcount-plans/h1')) return json({ ...row, assumptions: null, approvedAt: null, rowVersion: 1, comparison: { asOf: '2026-12-23', currentHeadcount: 10, plannedHeadcount: 12, difference: 2 }, lines: [] });
      return json({ items: [] });
    });
    show(at, shell(['hrm.headcount_plans.read', 'hrm.headcount_plans.approve']), '/planning/headcount/h1');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Approve' }));
    expect(posts()[0]?.url).toBe('/api/hrm/planning/headcount-plans/h1/approve');
  });

  it('FR-HRM-WFP-01 a line is linked to a vacancy request with a picker, fed with the server’s list', async () => {
    const line = { id: 'l1', positionId: 'po1', positionCode: 'P-1', gradeId: null, plannedHeadcount: 2, lineBudget: null, note: null, requisitionId: null };
    serve((method, url) => {
      if (method !== 'GET') return json({});
      if (url.startsWith('/api/hrm/planning/headcount-plans/h1')) return json({ ...row, assumptions: null, approvedAt: null, rowVersion: 1, comparison: { asOf: '2026-12-23' }, lines: [line] });
      if (url.startsWith('/api/hrm/recruitment/requisitions')) return json(REQUESTS);
      if (url.startsWith('/api/hrm/positions')) return json({ items: [{ id: 'po1', positionCode: 'P-1', title: 'Clerk' }], more: false, next: null });
      return json({ items: [] });
    });
    const value = shell(['hrm.headcount_plans.read', 'hrm.headcount_plans.manage', 'hrm.requisitions.read']);
    show(at, { ...value, capabilities: { ...value.capabilities, features: ['hrm.recruitment'] } }, '/planning/headcount/h1');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Edit lines' }));
    const dialog = await screen.findByRole('dialog');
    await user.click(await within(dialog).findByRole('button', { name: /Vacancy request/ }));
    await user.click(await screen.findByRole('option', { name: 'Archivist' }));
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts()[0]).toBeTruthy());
    expect((posts()[0]?.body as unknown as { requisitionId: string }[])[0]?.requisitionId).toBe(REQUESTS.items[0]?.id);
  });

  it('R-3198 a planned number the server left out may stay empty and is not sent as a zero', async () => {
    const line = { id: 'l1', positionId: 'po1', positionCode: 'P-1', gradeId: null, lineBudget: null, note: null, requisitionId: null };
    serve((method, url) => {
      if (method !== 'GET') return json({});
      if (url.startsWith('/api/hrm/planning/headcount-plans/h1')) return json({ ...row, plannedHeadcount: undefined, assumptions: null, approvedAt: null, rowVersion: 1, comparison: { asOf: '2026-12-23' }, lines: [line] });
      return json({ items: [] });
    });
    show(at, shell(['hrm.headcount_plans.read', 'hrm.headcount_plans.update', 'hrm.headcount_plans.manage']), '/planning/headcount/h1');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Edit lines' }));
    expect(document.body.textContent).not.toMatch(/undefined|NaN/); // R-3252
    expect(screen.getByText('On 23 December 2026 the unit has – people; the plan has –; difference –.')).toBeTruthy();
    await user.click(await screen.findByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(posts().length).toBe(1));
    expect(posts()[0]?.body).toMatchObject([{ positionId: 'po1', plannedHeadcount: null }]);
  });
});

describe('FR-HRM-WFP-02 succession', () => {
  it('shows holders, successors and the reasons for the risk, and withdraws a successor', async () => {
    serve((method, url) => {
      if (method === 'POST') return json({});
      return url.startsWith('/api/hrm/planning/succession') ? json({ asOf: '2026-12-23', readiness: [{ code: 'two_years', label: { en: 'Ready in two years', ur: null }, isActive: true }, { code: 'old', label: { en: 'Old rating', ur: null }, isActive: false }], items: [{ id: 'r1', code: 'CFO', positionId: 'po1', positionCode: 'P-1', positionTitle: 'Finance head', rationale: null, holders: [], vacancyRisk: ['vacant', 'no_ready_successor'],
        successors: [{ id: 's1', employmentId: 'e2', employeeNo: 'E-2', name: 'Sana', readiness: 'two_years', ready: false, note: null, reviewedOn: '2026-11-01' }] }] }) : json({});
    });
    show(<SuccessionScreen />, shell(['hrm.succession_candidates.read', 'hrm.succession_candidates.manage']));
    expect(await screen.findByText('Nobody holds this role now.')).toBeTruthy();
    expect(screen.getByText('No ready successor')).toBeTruthy();
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Withdraw E-2 Sana from CFO Finance head' }));
    expect(posts()[0]?.url).toBe('/api/hrm/planning/succession/successors/s1/withdraw');
  });

  it('R-3263 offers the ratings that come with the list to somebody who may not read option lists, and says what to do while there are none', async () => {
    const role = { id: 'r1', code: 'CFO', positionId: 'po1', positionCode: 'P-1', positionTitle: 'Finance head', rationale: null, holders: [], vacancyRisk: [], successors: [] };
    let readiness: unknown[] = [];
    serve((_method, url) => (url.startsWith('/api/hrm/planning/succession') ? json({ asOf: '2026-12-23', readiness, items: [role] }) : url.includes('option-lists') ? problem('errors.access.forbidden', 403) : json({})));
    const HR = ['hrm.succession_candidates.read', 'hrm.succession_candidates.manage'];
    show(<SuccessionScreen />, shell(HR));
    expect(await screen.findByText('No readiness ratings are set up yet')).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Name a successor/ })).toBeNull();
    cleanup();
    readiness = [{ code: 'two_years', label: { en: 'Ready in two years', ur: null }, isActive: true }, { code: 'old', label: { en: 'Old rating', ur: null }, isActive: false }];
    show(<SuccessionScreen />, shell(HR));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /Name a successor/ }));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: /Readiness/ }));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent)).toEqual(['Ready in two years']);
  });

  it('shows an error with a retry', async () => {
    serve(() => problem('errors.hrm.talent.role_unknown', 500));
    show(<SuccessionScreen />, shell(['hrm.succession_candidates.read']));
    expect(await screen.findByRole('button', { name: 'Try again' })).toBeTruthy();
  });
});

describe('FR-HRM-LND-09 training budget against actual', () => {
  it('shows nothing left over where the currencies differ, and opens a unit', async () => {
    serve(() => json({ year: 2026, rows: [{ unitId: 'u1', unitName: 'Operations', budget: '100000', actual: [{ currency: 'PKR', amount: '40000' }, { currency: 'USD', amount: '10' }], remaining: null, comparable: false,
      byMonth: [{ month: '03', cost: [{ currency: 'PKR', amount: '40000' }] }], byCourse: [{ courseId: 'c1', courseCode: 'SAFE-1', cost: [{ currency: 'PKR', amount: '40000' }] }] }] }));
    show(<BudgetTab />, shell(['hrm.learning_records.read', 'hrm.session_enrollments.read']));
    expect(await screen.findByText(/several currencies/)).toBeTruthy();
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Details of Operations' }));
    expect(screen.getByText('SAFE-1')).toBeTruthy();
  });
});
