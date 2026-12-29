// What was missing on the pages of insurance, medical claims and raise rounds (G8, CR-236; FR-HRM-CMP-05, FR-HRM-CMP-02, FR-HRM-PRF-09, GHR-06): the plan with its deduction, limit and way of payment for somebody
// who may not read pay components, the change of a plan that sends only what was changed, the claim with its patient and receipts, the decision with its reason, and the round with who takes part, the review and
// the percentages by rating.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import { COMPANY, json, posts, problem, sent, serve, shell, show, type Body } from '../hrm/leave-test-kit';
import BenefitsScreen from './benefits';
import IncrementsScreen from './increments';
import MyBenefitsScreen from './my-benefits';

const day = async (label: RegExp, iso: string) => {
  const [year, month, date] = iso.split('-') as [string, string, string];
  const group = within(screen.getByRole('group', { name: label }));
  for (const [part, text] of [['month', month], ['day', date], ['year', year]] as const) { await userEvent.click(group.getByRole('spinbutton', { name: new RegExp(`^${part}`, 'i') })); await userEvent.keyboard(text); }
};
const choose = async (label: RegExp, option: string | RegExp) => {
  await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: label }));
  await userEvent.click(await screen.findByRole('option', { name: option }));
};
/** The body as it was written: a decimal keeps its digits. */
const written = (method: string, part: string) => String(vi.mocked(fetch).mock.calls.find((c) => (c[1] as RequestInit | undefined)?.method === method && String(c[0]).includes(part))?.[1]?.body ?? '');

const PLAN = (o: Record<string, unknown> = {}) => ({
  id: 'pl1', code: 'MED1', name: { en: 'Staff medical', ur: 'طبی' }, kind: 'medical', provider: 'Test insurer', coverage: { dependentsAllowed: true, maxDependents: 4, hospital: 'A' }, eligibilityRule: { conditions: [] },
  employeePremiumComponentId: 'c1', claimsPaidVia: 'outside', claimComponentId: null, currencyCode: 'PKR', isActive: true, rowVersion: 7, ...o,
});
const COMPONENTS = { premiumComponents: [{ id: 'c1', code: 'MEDPREM', name: { en: 'Medical premium' } }], claimComponents: [{ id: 'c2', code: 'MEDCLAIM', name: { en: 'Medical refund' } }] };
const LIMIT = { amount: 50000, approved: 12000.5, left: 37999.5, from: '2027-01-01', to: '2027-12-31' };
const ENROLMENT = { id: 'en1', companyId: COMPANY, planId: 'pl1', planCode: 'MED1', planName: { en: 'Staff medical' }, planKind: 'medical', provider: null, currencyCode: 'PKR', employmentId: 'e1', employeeNo: 'E-001', name: 'Amna Khan',
  coverageLevel: null, policyNumber: null, validFrom: '2027-01-01', validTo: null, covered: [{ id: 'r1', relation: 'child', name: 'Sara Khan' }], employeePremium: 500, employerPremium: 700, limit: LIMIT, rowVersion: 1 };
const CLAIM = (o: Record<string, unknown> = {}) => ({
  id: 'cl1', claimNo: 'BEN-1A2B3C4D', enrollmentId: 'en1', employmentId: 'e1', employeeNo: 'E-001', name: 'Amna Khan', planCode: 'MED1', planName: { en: 'Staff medical' }, currencyCode: 'PKR', claimDate: '2027-02-03', patient: 'Sara Khan',
  patientRelationId: 'r1', status: 'submitted', amountClaimed: 1234.5, amountApproved: null, paidVia: null, paymentStatus: 'none', paidAt: null, decisionReason: null, limit: LIMIT, rowVersion: 1, ...o,
});
const RECEIPT = { id: 'f1', fileName: 'hospital-bill.pdf', contentType: 'application/pdf', sizeBytes: 12, scanStatus: 'clean', createdAt: '2027-02-03T10:00:00Z' };
/** The rights of the shipped HR role: it may not read pay components, and the server refuses it their list. */
const HR = ['hrm.benefit_plans.read', 'hrm.benefit_plans.create', 'hrm.benefit_plans.update', 'hrm.benefit_enrollments.read', 'hrm.benefit_claims.read', 'hrm.benefit_claims.decide', 'hrm.benefit_claims.update'];
const OWN = ['hrm.benefit_enrollments.read', 'hrm.benefit_claims.read', 'hrm.benefit_claims.create'];

function server(over: { plan?: Record<string, unknown>; claim?: Record<string, unknown>; files?: unknown[] } = {}, extra?: (m: string, u: string, b: Body) => Response | undefined) {
  serve((method, url, body) => {
    const custom = extra?.(method, url, body);
    if (custom) return custom;
    if (url.includes('/pay-components')) return problem('errors.access.forbidden', 403);
    if (url.includes('/api/doc/attachments')) return method === 'POST' ? json(RECEIPT, 201) : json(over.files ?? [RECEIPT]);
    if (method === 'PUT') return json({ id: 'pl1' });
    if (method === 'POST') return json({ id: 'new1' }, 201);
    if (url.includes('/benefit-plans')) return json({ plans: [over.plan ?? PLAN()], ...COMPONENTS });
    if (url.includes('/my/benefits')) return json({ enrollments: [ENROLMENT], claims: [over.claim ?? CLAIM()] });
    if (url.includes('/benefit-enrollments')) return json({ enrollments: [ENROLMENT] });
    if (url.includes('/benefit-claims')) return json({ claims: [over.claim ?? CLAIM()] });
    return json({ items: [], next: null });
  });
}

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-CMP-05 a plan set up by HR', () => {
  it('A12 R-2944 offers the deductions by name to somebody who may not read pay components, and sends the limit, its year and how claims are paid', async () => {
    server();
    show(<BenefitsScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('button', { name: 'New plan' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /^Code/ }), 'MED2');
    await userEvent.type(screen.getByRole('textbox', { name: /^Name/ }), 'Family medical');
    await choose(/Pay component for the employee's premium/, /Medical premium/);
    await userEvent.type(screen.getByRole('textbox', { name: 'Coverage levels' }), 'single, family');
    await userEvent.type(screen.getByRole('textbox', { name: 'Yearly limit for level family' }), '150,000.50');
    await choose(/How approved claims are paid/, 'By the company, with the salary');
    await userEvent.click(screen.getByRole('button', { name: 'Create plan' }));
    expect(sent.some((c) => c.method === 'POST')).toBe(false); // no month of the benefit year and no component of the claims yet
    await choose(/The benefit year starts in/, 'July');
    await choose(/Pay component that carries the claims/, /Medical refund/);
    await userEvent.click(screen.getByRole('button', { name: 'Create plan' }));
    await vi.waitFor(() => expect(posts().find((p) => p.url.endsWith('/benefit-plans'))?.body).toEqual({
      companyId: COMPANY, code: 'MED2', kind: 'medical', name: { en: 'Family medical' }, provider: '', eligibilityRule: { conditions: [] },
      coverage: { dependentsAllowed: true, levels: ['single', 'family'], yearlyLimits: { family: '150000.50' }, limitYearStartMonth: 7 }, employeePremiumComponentId: 'c1', claimsPaidVia: 'payroll', claimComponentId: 'c2',
    }));
    expect(sent.some((c) => c.url.includes('/pay-components'))).toBe(false);
  }, 15_000); // a whole form is typed

  it('a change sends only what was changed, with the version, and keeps what the customer wrote into the coverage beside the form', async () => {
    server();
    show(<BenefitsScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('button', { name: 'Change plan MED1' }));
    await screen.findByRole('dialog');
    await userEvent.click(screen.getByRole('button', { name: 'Save the change' }));
    expect(sent.some((c) => c.method === 'PUT')).toBe(false); // nothing was changed
    await userEvent.type(screen.getByRole('textbox', { name: 'Yearly limit' }), '50000');
    await choose(/The benefit year starts in/, 'January');
    await userEvent.click(screen.getByRole('button', { name: 'Save the change' }));
    await vi.waitFor(() => expect(JSON.parse(written('PUT', '/benefit-plans/pl1') || '{}')).toEqual({
      coverage: { hospital: 'A', dependentsAllowed: true, maxDependents: 4, yearlyLimit: '50000', limitYearStartMonth: 1 }, rowVersion: 7,
    }));
  });

  it('R-3544 a provider and a deduction that are emptied are taken away, not kept in silence', async () => {
    server();
    show(<BenefitsScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('button', { name: 'Change plan MED1' }));
    await userEvent.clear(await screen.findByRole('textbox', { name: 'Provider' }));
    await choose(/Pay component for the employee's premium/, 'No deduction');
    await userEvent.click(screen.getByRole('button', { name: 'Save the change' }));
    await vi.waitFor(() => expect(JSON.parse(written('PUT', '/benefit-plans/pl1') || '{}')).toEqual({ provider: '', noPremiumComponent: true, rowVersion: 7 }));
  });
});

describe('FR-HRM-CMP-05 GHR-06 a claim is decided', () => {
  const open = async () => {
    show(<BenefitsScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('tab', { name: 'Claims' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Open claim E-001 BEN-1A2B3C4D' }));
    return within(await screen.findByRole('dialog'));
  };

  it('B42 shows the patient, the receipts and what is left of the yearly limit beside the decision, and a refusal needs its reason', async () => {
    server();
    const dialog = await open();
    expect(dialog.getByText('Sara Khan')).toBeTruthy();
    expect(await dialog.findByText('hospital-bill.pdf')).toBeTruthy();
    expect(dialog.getByText(/37,999\.50\W* of the yearly limit of/)).toBeTruthy();
    const reject = dialog.getByRole('button', { name: 'Reject' }) as HTMLButtonElement;
    expect(reject.disabled).toBe(true);
    await userEvent.type(dialog.getByRole('textbox', { name: 'Reason' }), 'Not covered by the plan');
    await userEvent.click(reject);
    await vi.waitFor(() => expect(posts().find((p) => p.url.endsWith('/benefit-claims/cl1/decide'))?.body).toEqual({ decision: 'reject', amountApproved: null, reason: 'Not covered by the plan' }));
  });

  it('a bill of the employee is not called the reader\'s own by HR, and is by the employee', async () => {
    server({ claim: CLAIM({ patient: null, patientRelationId: null }) });
    const dialog = await open();
    expect(dialog.getByText('The employee')).toBeTruthy();
    expect(dialog.queryByText('Yourself')).toBeNull();
    cleanup();
    server({ claim: CLAIM({ patient: null, patientRelationId: null }) });
    show(<MyBenefitsScreen />, shell(OWN));
    await userEvent.click(await screen.findByRole('button', { name: 'Open claim BEN-1A2B3C4D' }));
    expect(within(await screen.findByRole('dialog')).getByText('Yourself')).toBeTruthy();
  });

  it('B42 FR-XM-27 an approved claim the company pays is not marked paid by hand and says how it is paid', async () => {
    server({ claim: CLAIM({ status: 'approved', amountApproved: 1000, paidVia: 'payroll', paymentStatus: 'pending' }) });
    const dialog = await open();
    expect(dialog.getByText('Approved, comes with the salary')).toBeTruthy();
    expect(dialog.queryByRole('button', { name: 'Mark paid' })).toBeNull();
    expect(dialog.queryByRole('button', { name: 'Approve' })).toBeNull();
  });

  it('R-3539 a claim whose salary does not come is moved with a reason, and only while no run has it', async () => {
    server({ claim: CLAIM({ status: 'approved', amountApproved: 1000, paidVia: 'payroll', paymentStatus: 'pending' }) });
    const dialog = await open();
    expect(dialog.queryByRole('button', { name: 'Move the payment' })).toBeNull();
    await choose(/Pay it another way/, 'By a payment run');
    const move = dialog.getByRole('button', { name: 'Move the payment' }) as HTMLButtonElement;
    expect(move.disabled).toBe(true);
    await userEvent.type(dialog.getByRole('textbox', { name: /Why the payment is moved/ }), 'Left out of the run');
    await userEvent.click(move);
    await vi.waitFor(() => expect(posts().find((p) => p.url.endsWith('/benefit-claims/cl1/payment'))?.body).toEqual({ way: 'payment_run', reason: 'Left out of the run' }));
    cleanup();
    server({ claim: CLAIM({ status: 'approved', amountApproved: 1000, paidVia: 'payroll', paymentStatus: 'failed' }) });
    expect((await open()).queryByRole('button', { name: /Pay it another way/ })).toBeNull();
  });
});

describe('FR-HRM-CMP-05 my own claim', () => {
  const file = () => new File(['bill'], 'bill.pdf', { type: 'application/pdf' });

  it('A12 the claim names who was treated and takes its receipts', async () => {
    server();
    show(<MyBenefitsScreen />, shell(OWN));
    await userEvent.click(await screen.findByRole('button', { name: 'Submit a claim' }));
    await choose(/Who was treated/, 'Sara Khan');
    await day(/Date of treatment/, '2027-02-03');
    await userEvent.type(screen.getByRole('textbox', { name: /Amount claimed/ }), '1,234.50');
    await userEvent.upload(screen.getByTestId('proof-input'), file());
    await userEvent.click(screen.getByRole('button', { name: 'Submit claim' }));
    await vi.waitFor(() => expect(written('POST', '/comp/benefit-claims')).toBe('{"enrollmentId":"en1","claimDate":"2027-02-03","amountClaimed":1234.50,"patientRelationId":"r1"}'));
    await vi.waitFor(() => expect(posts().some((p) => p.url.includes('/api/doc/attachments'))).toBe(true));
    const form = posts().find((p) => p.url.includes('/api/doc/attachments'))?.body as unknown as FormData;
    expect([form.get('OwnerType'), form.get('OwnerId')]).toEqual(['hrm.benefit_claims', 'new1']);
  });

  it('B42 the person reads the decision with its reason, and adds a receipt only while the claim waits', async () => {
    server();
    show(<MyBenefitsScreen />, shell(OWN));
    await userEvent.click(await screen.findByRole('button', { name: 'Open claim BEN-1A2B3C4D' }));
    await userEvent.upload(await screen.findByTestId('proof-input'), file());
    await userEvent.click(screen.getByRole('button', { name: 'Add these receipts' }));
    await vi.waitFor(() => expect(posts().some((p) => p.url.includes('/api/doc/attachments'))).toBe(true));
    cleanup();
    server({ claim: CLAIM({ status: 'rejected', decisionReason: 'Not covered by the plan' }) });
    show(<MyBenefitsScreen />, shell(OWN));
    await userEvent.click(await screen.findByRole('button', { name: 'Open claim BEN-1A2B3C4D' }));
    expect(await screen.findByText('Not covered by the plan')).toBeTruthy();
    expect(screen.queryByTestId('proof-input')).toBeNull();
  });
});

describe('FR-HRM-CMP-02 FR-HRM-PRF-09 a round of raises', () => {
  const CYCLE = (o: Record<string, unknown> = {}) => ({
    id: 'cy1', companyId: COMPANY, name: 'Annual 2027', effectiveDate: '2027-01-01', status: 'draft', currencyCode: 'PKR', basisComponentId: 'c1', reviewCycleId: null, eligibilityRule: { conditions: [] }, guidelines: { ratings: [] },
    exceptionApproved: false, exceptionReason: null, proposalCounts: {}, rowVersion: 1, budget: { amount: 100000, committed: 0, inApproval: 0, recommended: 0, left: 100000, over: false }, ...o,
  });
  const MAKER = ['hrm.increment_cycles.read', 'hrm.increment_cycles.update', 'hrm.increment_cycles.create', 'hrm.increment_proposals.read'];
  const round = (cycle = CYCLE()) => serve((method, url) => {
    if (method === 'PUT') return json({ id: 'cy1' });
    if (method === 'POST') return json({ id: 'cy1' }, 201);
    if (url.includes('/proposals')) return json({ proposals: [] });
    if (url.includes('/increment-cycles/cy1')) return json(cycle);
    if (url.includes('/increment-cycles')) return json({ cycles: [cycle], basisComponents: [{ id: 'c1', code: 'BASIC' }], reviewCycles: [{ id: 'rv1', name: 'Review 2026', ratings: ['Good', 'Excellent'] }] });
    if (url.includes('/employee_type') || url.includes('option-lists')) return json({ items: [] });
    return json({ items: [], next: null });
  });

  it('B41 a new round takes the review that gives the ratings and a percentage for each of them, as the digits typed', async () => {
    round();
    show(<IncrementsScreen />, shell(MAKER));
    await userEvent.click(await screen.findByRole('button', { name: 'New cycle' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /^Name/ }), 'Mid year');
    await day(/Effective from/, '2027-07-01');
    await choose(/Pay component raised/, 'BASIC');
    await choose(/Performance review that gives the ratings/, 'Review 2026');
    await userEvent.type(screen.getByRole('textbox', { name: 'Rating Good, percent' }), '5');
    await userEvent.type(screen.getByRole('textbox', { name: 'Rating Excellent, percent' }), '10.25');
    expect(screen.getByRole('group', { name: 'Who takes part' })).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Create cycle' }));
    await vi.waitFor(() => expect(written('POST', '/increment-cycles')).toContain('"reviewCycleId":"rv1"'));
    expect(written('POST', '/increment-cycles')).toContain('"guidelines":{"ratings":[{"rating":"Good","percent":5},{"rating":"Excellent","percent":10.25}]}');
  });

  it('B41 a round says who takes part, and a correction of the percentages sends nothing else', async () => {
    round(CYCLE({ reviewCycleId: 'rv1', guidelines: { ratings: [{ rating: 'Good', percent: 5 }] }, eligibilityRule: { conditions: [{ attribute: 'grade', operator: 'in', values: ['g5'] }] } }));
    show(<IncrementsScreen />, shell(MAKER));
    await userEvent.click(await screen.findByRole('button', { name: 'Open Annual 2027' }));
    expect(await screen.findByText(/One condition says who takes part · Ratings from Review 2026/)).toBeTruthy();
    await userEvent.click(await screen.findByRole('button', { name: 'Change Annual 2027' }));
    const good = await screen.findByRole('textbox', { name: 'Rating Good, percent' });
    await userEvent.clear(good);
    await userEvent.type(good, '6.5');
    await userEvent.click(screen.getByRole('button', { name: 'Save the change' }));
    await vi.waitFor(() => expect(written('PUT', '/increment-cycles/cy1')).toBe('{"guidelines":{"ratings":[{"rating":"Good","percent":6.5}]}}'));
  });
});
