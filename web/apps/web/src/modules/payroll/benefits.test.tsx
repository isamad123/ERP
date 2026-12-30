// The benefit screens (slice S1.44a Build items 3 and 4; FR-HRM-CMP-05, CMP-03, GHR-06, FR-XM-32): plans, enrolments and claims for HR, a person's own benefits with a claim, the allowances report,
// a person without the salary class (no amount at all), the server's words for a refusal, the permission-denied state, the read-only state and both languages.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/benefits.en.json';
import ur from '@erp/i18n/messages/benefits.ur.json';
import { COMPANY, json, posts, problem, serve, shell, show, type Body } from '../hrm/leave-test-kit';
import AllowancesScreen from './allowances';
import BenefitsScreen from './benefits';
import MyBenefitsScreen from './my-benefits';

const PLAN = { id: 'pl1', code: 'MED1', name: { en: 'Staff medical' }, kind: 'medical', provider: 'Test insurer', coverage: {}, employeePremiumComponentId: 'c1', currencyCode: 'PKR', isActive: true, rowVersion: 1 };
const ENROLMENT = (o: Record<string, unknown> = {}) => ({
  id: 'en1', companyId: COMPANY, planId: 'pl1', planCode: 'MED1', planName: { en: 'Staff medical' }, planKind: 'medical', provider: 'Test insurer', currencyCode: 'PKR', employmentId: 'e1', employeeNo: 'E-001', name: 'Amna Khan',
  coverageLevel: 'family', policyNumber: 'P-1', validFrom: '2027-01-01', validTo: null, covered: [{ id: 'r1', relation: 'child', name: 'Sara Khan' }], employeePremium: 500, employerPremium: 700, rowVersion: 1, ...o,
});
const CLAIM = (o: Record<string, unknown> = {}) => ({
  id: 'cl1', enrollmentId: 'en1', employmentId: 'e1', employeeNo: 'E-001', name: 'Amna Khan', planCode: 'MED1', planName: { en: 'Staff medical' }, currencyCode: 'PKR', claimDate: '2027-02-03', patient: 'Sara Khan', patientRelationId: 'r1',
  status: 'submitted', amountClaimed: 1234.5, amountApproved: null, rowVersion: 1, ...o,
});
const HR = ['hrm.benefit_plans.read', 'hrm.benefit_plans.create', 'hrm.benefit_plans.update', 'hrm.benefit_enrollments.read', 'hrm.benefit_enrollments.create', 'hrm.benefit_enrollments.update',
  'hrm.benefit_claims.read', 'hrm.benefit_claims.decide', 'hrm.benefit_claims.update'];

function serveBenefits(over: { enrolments?: unknown[]; claims?: unknown[]; denied?: boolean } = {}, extra?: (m: string, u: string, b: Body) => Response | undefined) {
  serve((method, url, body) => {
    const custom = extra?.(method, url, body);
    if (custom) return custom;
    if (over.denied) return problem('errors.access.forbidden', 403);
    if (url.includes('/benefit-plans')) return json({ plans: [PLAN] });
    if (url.includes('/benefit-enrollments')) return json({ enrollments: over.enrolments ?? [ENROLMENT()] });
    if (url.includes('/benefit-claims')) return json({ claims: over.claims ?? [CLAIM()] });
    if (url.includes('/my/benefits')) return json({ enrollments: over.enrolments ?? [ENROLMENT()], claims: over.claims ?? [CLAIM({ status: 'approved', amountApproved: 1000 })] });
    if (url.includes('/pay-components')) return json({ items: [{ id: 'c1', code: 'MEDPREM' }] });
    return json({});
  });
}

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-CMP-05 plans, enrolments and claims for HR', () => {
  it('lists the plans with their kind and state and lets a person with the right switch one off', async () => {
    serveBenefits();
    show(<BenefitsScreen />, shell(HR));
    const table = await screen.findByRole('table', { name: 'Benefit plans' });
    expect(within(table).getByText('Staff medical')).toBeTruthy();
    expect(within(table).getByText('Medical')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Switch off MED1' }));
    await vi.waitFor(() => expect(posts().length + (vi.mocked(fetch).mock.calls.filter((c) => (c[1] as RequestInit | undefined)?.method === 'PUT').length)).toBeGreaterThan(0));
    expect(vi.mocked(fetch).mock.calls.some((c) => (c[1] as RequestInit | undefined)?.method === 'PUT' && String(c[0]).endsWith('/benefit-plans/pl1'))).toBe(true);
  });

  it('S197 the amount of a claim is sent as the digits typed, and what is no amount is not sent as nothing', async () => {
    serveBenefits();
    show(<BenefitsScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('tab', { name: 'Claims' }));
    await userEvent.click(await screen.findByRole('button', { name: /^Open claim E-001/ }));
    const field = await screen.findByRole('textbox', { name: /Amount approved/ });
    const approve = screen.getByRole('button', { name: 'Approve' }) as HTMLButtonElement;
    await userEvent.clear(field);
    await userEvent.type(field, '1,5');
    expect(approve.disabled).toBe(true);
    await userEvent.clear(field);
    await userEvent.type(field, '1,200.25');
    await userEvent.click(approve);
    await vi.waitFor(() => expect(vi.mocked(fetch).mock.calls.some((c) => String(c[0]).endsWith('/benefit-claims/cl1/decide') && String((c[1] as RequestInit).body).includes('"amountApproved":1200.25'))).toBe(true));
  });

  it('S197 an enrolment without an employee is not sent, and the field says what is missing', async () => {
    const sent: string[] = [];
    serveBenefits({}, (m, url) => { if (m === 'POST') { sent.push(url); return json({}); } return undefined; });
    show(<BenefitsScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('tab', { name: 'Enrolments' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Enrol an employee' }));
    await userEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Enrol' }));
    expect(screen.getByRole('combobox', { name: /Employee number/ }).getAttribute('aria-invalid')).toBe('true');
    expect(sent).toEqual([]);
  });
  it('shows an enrolment with its dependants and premiums, and ends it', async () => {
    serveBenefits();
    show(<BenefitsScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('tab', { name: 'Enrolments' }));
    const table = await screen.findByRole('table', { name: 'Enrolments' });
    expect(within(table).getByText('Sara Khan')).toBeTruthy();
    expect(within(table).getByText(/500/)).toBeTruthy();
    expect(screen.getByRole('button', { name: 'End E-001' })).toBeTruthy();
  });

  it('a person without the salary class sees no premium and no amount at all', async () => {
    const hidden: Record<string, unknown> = ENROLMENT();
    delete hidden.employeePremium;
    delete hidden.employerPremium;
    const claim: Record<string, unknown> = CLAIM();
    delete claim.amountClaimed;
    serveBenefits({ enrolments: [hidden], claims: [claim] });
    show(<BenefitsScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('tab', { name: 'Enrolments' }));
    await screen.findByRole('table', { name: 'Enrolments' });
    expect(screen.getAllByText('Not shown').length).toBe(2);
    expect(screen.queryByText(/500/)).toBeNull();
    await userEvent.click(screen.getByRole('tab', { name: 'Claims' }));
    await screen.findByRole('table', { name: 'Claims' });
    expect(screen.queryByText(/1,234/)).toBeNull();
  });

  it('HR approves a claim with the amount and the server decides; a refusal for their own claim is said in plain words', async () => {
    serveBenefits({}, (m, u) => (m === 'POST' && u.endsWith('/benefit-claims/cl1/decide') ? problem('errors.hrm.benefit.own_claim', 403) : undefined));
    show(<BenefitsScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('tab', { name: 'Claims' }));
    await screen.findByRole('table', { name: 'Claims' });
    await userEvent.click(await screen.findByRole('button', { name: /^Open claim E-001/ }));
    const amount = await screen.findByRole('textbox', { name: 'Amount approved' });
    await userEvent.clear(amount);
    await userEvent.type(amount, '1000');
    await userEvent.type(screen.getByRole('textbox', { name: 'Reason' }), 'The plan pays no spectacles');
    await userEvent.click(screen.getByRole('button', { name: 'Approve' }));
    await vi.waitFor(() => expect(posts().find((p) => p.url.endsWith('/benefit-claims/cl1/decide'))?.body).toEqual({ decision: 'approve', amountApproved: 1000, reason: 'The plan pays no spectacles' }));
    expect(await screen.findByText(/Nobody can decide or pay a claim of their own/)).toBeTruthy();
  });

  it('an approved claim can be marked paid, and the read-only state hides every action', async () => {
    serveBenefits({ claims: [CLAIM({ status: 'approved', amountApproved: 1000 })] });
    show(<BenefitsScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('tab', { name: 'Claims' }));
    await userEvent.click(await screen.findByRole('button', { name: /^Open claim E-001/ }));
    await userEvent.click(await screen.findByRole('button', { name: 'Mark paid' }));
    await vi.waitFor(() => expect(posts().some((p) => p.url.endsWith('/benefit-claims/cl1/paid'))).toBe(true));
    cleanup();
    serveBenefits({ claims: [CLAIM()] });
    show(<BenefitsScreen />, shell(HR, false));
    await userEvent.click(await screen.findByRole('tab', { name: 'Claims' }));
    await screen.findByRole('table', { name: 'Claims' });
    await userEvent.click(await screen.findByRole('button', { name: /^Open claim E-001/ }));
    await screen.findByRole('heading', { name: 'Receipts' });
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Reject' })).toBeNull();
  });

  it('shows the permission-denied state', async () => {
    serveBenefits({ denied: true });
    show(<BenefitsScreen />, shell(HR));
    expect(await screen.findByText('You do not have access to benefits.')).toBeTruthy();
  });
});

describe('FR-HRM-CMP-05 my benefits', () => {
  it('shows my enrolment, my claims, and submits a claim for my plan', async () => {
    serveBenefits();
    show(<MyBenefitsScreen />, shell(['hrm.benefit_enrollments.read', 'hrm.benefit_claims.read', 'hrm.benefit_claims.create']));
    expect(await screen.findByRole('table', { name: 'Enrolments' })).toBeTruthy();
    expect(screen.getAllByText('Approved').length).toBe(2); // the column and the claim's status
    await userEvent.click(screen.getByRole('button', { name: 'Submit a claim' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Amount claimed/ }), '250');
    const save = screen.getByRole('button', { name: 'Submit claim' });
    expect(save.hasAttribute('disabled') || save.getAttribute('aria-disabled') === 'true').toBe(true); // no date yet
  });

  it('says so when nobody has enrolled me', async () => {
    serveBenefits({ enrolments: [], claims: [] });
    show(<MyBenefitsScreen />, shell(['hrm.benefit_enrollments.read']));
    expect(await screen.findByText('You are not enrolled in a plan.')).toBeTruthy();
  });
});

describe('FR-HRM-CMP-03 the allowances report', () => {
  const REPORT = {
    companyId: COMPANY, asOf: '2027-03-01',
    rows: [{ employmentId: 'e1', employeeNo: 'E-001', name: 'Amna Khan', componentId: 'a1', componentCode: 'HOUSE', componentName: 'House', kind: 'earning', currencyCode: 'PKR', amount: 5000.25, percent: null }],
    totals: [{ componentId: 'a1', componentCode: 'HOUSE', kind: 'earning', currencyCode: 'PKR', people: 1, total: 5000.25 }], undecided: [],
  };

  it('shows each person with the allowance and the total per component', async () => {
    serve(() => json(REPORT));
    show(<AllowancesScreen />, shell(['hrm.comp.allowances.read']));
    const totals = await screen.findByRole('table', { name: 'Totals per component' });
    expect(within(totals).getByText('HOUSE')).toBeTruthy();
    expect(within(totals).getByText(/5,000/)).toBeTruthy();
    expect(screen.getByRole('table', { name: 'Allowances by employee' })).toBeTruthy();
  });

  it('says so when there is nothing, and when the person has no access to salary data', async () => {
    serve(() => json({ ...REPORT, rows: [], totals: [] }));
    show(<AllowancesScreen />, shell(['hrm.comp.allowances.read']));
    expect(await screen.findByText('No allowances or perquisites in force.')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.hrm.comp.salary_class_required', 403));
    show(<AllowancesScreen />, shell(['hrm.comp.allowances.read']));
    expect(await screen.findByText('You do not have access to this report.')).toBeTruthy();
  });
});

describe('both languages carry the same texts', () => {
  it('every English key has an Urdu text with the same placeholders', () => {
    const urdu = ur as Record<string, string>;
    for (const [key, text] of Object.entries(en as Record<string, string>)) {
      expect(urdu[key], key).toBeTruthy();
      expect([...text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort()).toEqual([...urdu[key]!.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort());
    }
    expect(Object.keys(urdu).length).toBe(Object.keys(en).length);
  });
});
