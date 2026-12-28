// Salary bands and the corrections of pay set-up (slice S1.97; FR-HRM-CMP-01, POS-06, CMP-02, CMP-05, PAY-20, GHR-06): the ranges of a day with the grades that have none and those that start later, a new range with
// its digits unchanged, the report asked for by a press with the people outside first; an enrolment, a raise cycle and a fund entry are corrected with only what was changed. TEST ONLY figures.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/salary-bands.en.json';
import ur from '@erp/i18n/messages/salary-bands.ur.json';
import { COMPANY, json, problem, sent, serve, shell, show, type Body } from '../hrm/leave-test-kit';
import BenefitsScreen from './benefits';
import CompanyFundsScreen from './funds';
import IncrementsScreen from './increments';
import SalaryBandsScreen from './salary-bands';

const G1 = { id: 'g1', code: 'G1', name: { en: 'Officer', ur: 'افسر' } };
const BAND = (o: Record<string, unknown> = {}) => ({ id: 'b1', gradeId: 'g1', gradeCode: 'G1', gradeName: G1.name, currencyCode: 'PKR', validFrom: '2027-01-01', validTo: null, minimum: 1000, midpoint: 1500.1234, maximum: 2000, ...o });
const ROW = (o: Record<string, unknown> = {}) => ({ employmentId: 'e1', employeeNo: 'E-001', gradeId: 'g1', status: 'below', currencyCode: 'PKR', salary: 800, minimum: 1000, midpoint: 1500, maximum: 2000, compaRatio: 0.5333, rangePenetration: -0.2, ...o });
const READER = ['hrm.comp.bands.read', 'hrm.salary_bands.read', 'hrm.pay.compensation.read', 'hrm.pay_components.read', 'hrm.employments.read'];
const KEEPER = [...READER, 'hrm.salary_bands.create'];

function serveBands(extra?: (m: string, u: string, b: Body) => Response | undefined) {
  serve((method, url, body) => {
    const custom = extra?.(method, url, body);
    if (custom) return custom;
    if (url.includes('/comp/band-report')) {
      return json({ asOf: '2027-02-01', basisComponentCode: 'BASIC', summary: { total: 3, below: 1, inside: 1, above: 0, noBand: 1, noSalary: 0 },
        rows: [ROW(), ROW({ employmentId: 'e2', employeeNo: 'E-002', status: 'inside', salary: 1500, compaRatio: 1, rangePenetration: 0.5 }), { employmentId: 'e3', employeeNo: 'E-003', gradeId: 'g2', status: 'no_band', currencyCode: 'PKR', salary: 900 }] });
    }
    if (url.includes('/comp/bands')) return json({ companyId: COMPANY, asOf: '2027-02-01', bands: [BAND()], gradesWithoutBand: [{ id: 'g2', code: 'G2', name: { en: 'Clerk' } }] });
    if (url.includes('/salary-bands')) return json({ items: [BAND(), BAND({ id: 'b2', gradeCode: undefined, gradeName: undefined, gradeId: 'g2', validFrom: '2027-06-01', minimum: 500, midpoint: 600, maximum: 700 })], next: null });
    if (url.includes('/pay-components')) return json({ items: [{ id: 'c1', code: 'BASIC', kind: 'earning', isActive: true }, { id: 'c2', code: 'TAX', kind: 'deduction', isActive: true }], next: null });
    if (url.includes('/employee-list')) return json({ items: [{ id: 'e1', employeeNo: 'E-001', person: { firstName: 'Amna', lastName: 'Khan' } }], next: null });
    return json({});
  });
}

/** Types a day given as yyyy-mm-dd, whatever order the language writes it in. */
const day = async (label: RegExp | string, iso: string) => {
  const [year, month, date] = iso.split('-') as [string, string, string];
  const group = within(screen.getByRole('group', { name: label }));
  for (const [part, text] of [['month', month], ['day', date], ['year', year]] as const) { await userEvent.click(group.getByRole('spinbutton', { name: new RegExp(`^${part}`, 'i') })); await userEvent.keyboard(text); }
};
const choose = async (label: RegExp, option: string) => {
  await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: label }));
  await userEvent.click(await screen.findByRole('option', { name: option }));
};
/** The body as it was written: a decimal keeps its digits. */
const written = (method: string, part: string) => String(vi.mocked(fetch).mock.calls.find((c) => (c[1] as RequestInit | undefined)?.method === method && String(c[0]).includes(part))?.[1]?.body ?? '');

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-CMP-01 POS-06 salary bands', () => {
  it('shows the ranges of the day with every digit, the grades without one and the ranges that start later', async () => {
    serveBands();
    show(<SalaryBandsScreen />, shell(READER));
    const now = await screen.findByRole('table', { name: /Bands in force on/ });
    expect(within(now).getByRole('rowheader', { name: 'G1 Officer' })).toBeTruthy();
    expect(within(now).getByText(/1,500\.1234/)).toBeTruthy();
    expect(screen.getByText('G2 Clerk', { selector: 'div, p, span' })).toBeTruthy();
    const later = await screen.findByRole('table', { name: 'Bands that start later' });
    expect(within(later).getByRole('rowheader', { name: 'G2 Clerk' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Enter a band' })).toBeNull(); // reading is not entering
  });

  it('a range the person may not read is said to be hidden, never shown empty', async () => {
    serveBands((_m, u) => (u.includes('/comp/bands') ? json({ companyId: COMPANY, asOf: '2027-02-01', bands: [BAND({ minimum: undefined, midpoint: undefined, maximum: undefined })], gradesWithoutBand: [] }) : undefined));
    show(<SalaryBandsScreen />, shell(['hrm.comp.bands.read']));
    expect((await screen.findAllByText('Not shown to you')).length).toBe(3);
  });

  it('enters a range from a date with the digits typed, and says a refusal in the server\'s words', async () => {
    let refuse = true;
    serveBands((m, u) => (m === 'POST' && u.endsWith('/comp/bands') ? (refuse ? problem('errors.data.invalid', 400, { validFrom: ['errors.hrm.comp.band_not_later'] }) : json({ id: 'b9' }, 201)) : undefined));
    show(<SalaryBandsScreen />, shell(KEEPER));
    await userEvent.click(await screen.findByRole('button', { name: 'Enter a band' }));
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(sent.some((c) => c.method === 'POST')).toBe(false); // nothing goes out while something is missing
    await choose(/Grade$/, 'G2 Clerk');
    await userEvent.type(screen.getByRole('textbox', { name: /Minimum/ }), '1,000.5');
    await userEvent.type(screen.getByRole('textbox', { name: /Midpoint/ }), '1234567890123.4567');
    await userEvent.type(screen.getByRole('textbox', { name: /Maximum/ }), '1234567890124');
    await day(/In force from/, '2027-07-01');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('A new pay range must start after the one in force.')).toBeTruthy();
    expect(written('POST', '/comp/bands')).toContain('"minimum":1000.5,"midpoint":1234567890123.4567,"maximum":1234567890124,"validFrom":"2027-07-01"');
    refuse = false;
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('GHR-06 asks for the report only on a press and shows the people outside their range first', async () => {
    serveBands();
    show(<SalaryBandsScreen />, shell(READER));
    await userEvent.click(await screen.findByRole('tab', { name: 'Outside the band' }));
    await userEvent.click(await screen.findByRole('button', { name: /Pay component to compare/ }));
    expect(screen.queryByRole('option', { name: 'TAX' })).toBeNull();
    await userEvent.click(await screen.findByRole('option', { name: 'BASIC' }));
    expect(sent.some((c) => c.url.includes('band-report'))).toBe(false);
    await userEvent.click(screen.getByRole('button', { name: 'Show' }));
    const table = await screen.findByRole('table', { name: /BASIC against the band/ });
    expect(await within(table).findByRole('rowheader', { name: 'E-001 Amna Khan' })).toBeTruthy();
    expect(within(table).getByText('Below the band')).toBeTruthy();
    expect(within(table).getByText('0.5333')).toBeTruthy();
    expect(within(table).queryByText('E-002')).toBeNull();
    expect(sent.filter((c) => c.url.includes('employee-list')).at(-1)?.url).toContain('ids=e1');
    expect(sent.filter((c) => c.url.includes('employee-list')).at(-1)?.url).not.toContain('ids=e2');
    await userEvent.click(screen.getByRole('button', { name: /^Below or above the band \(1\) Show/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Everybody (3)' }));
    expect(await within(screen.getByRole('table')).findByText('Grade without a band')).toBeTruthy();
    expect(within(screen.getByRole('table')).getByText('G2 Clerk')).toBeTruthy();
    expect(sent.filter((c) => c.url.includes('band-report')).length).toBe(1); // another view is not another look at the pay
  });

  it('offers no report without the right to read pay, and says when the page is not for the person', async () => {
    serveBands();
    show(<SalaryBandsScreen />, shell(['hrm.comp.bands.read']));
    await screen.findByRole('table', { name: /Bands in force on/ });
    expect(screen.queryByRole('tab', { name: 'Outside the band' })).toBeNull();
    cleanup();
    show(<SalaryBandsScreen />, shell([]));
    expect(await screen.findByText('You do not have access to salary bands.')).toBeTruthy();
    cleanup();
    serveBands(() => problem('errors.access.forbidden', 403));
    show(<SalaryBandsScreen />, shell(READER));
    expect(await screen.findByRole('alert')).toBeTruthy();
  });

  it('R-2810 a lost answer says that it is not known, and the amounts typed stay when the page cannot be read again', async () => {
    let gone = false;
    serveBands((m) => { if (m === 'POST') { gone = true; return problem('errors.server', 502); } return gone ? problem('errors.server', 503) : undefined; });
    show(<SalaryBandsScreen />, shell(KEEPER));
    await userEvent.click(await screen.findByRole('button', { name: 'Enter a band' }));
    const box = within(screen.getByRole('dialog'));
    await userEvent.click(box.getByRole('button', { name: /Grade$/ }));
    await userEvent.click((await screen.findAllByRole('option'))[0] as HTMLElement);
    for (const [name, value] of [['Minimum', '1000.5'], ['Midpoint', '1500'], ['Maximum', '2000']] as const) await userEvent.type(box.getByRole('textbox', { name: new RegExp(name) }), value);
    await day(/In force from/, '2027-03-01');
    await userEvent.click(box.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText(/not known whether this was done/)).toBeTruthy();
    expect(await screen.findByText(/could not be read again/)).toBeTruthy();
    expect((within(screen.getByRole('dialog')).getByRole('textbox', { name: /Minimum/ }) as HTMLInputElement).value).toBe('1000.5');
  });

  it('has the same texts in English and Urdu', () => { expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort()); });
});

describe('R-2945 corrections send only what was changed', () => {
  const ENROLMENT = (o: Record<string, unknown> = {}) => ({
    id: 'en1', companyId: COMPANY, planId: 'pl1', planCode: 'MED1', planName: { en: 'Staff medical' }, planKind: 'medical', provider: null, currencyCode: 'PKR', employmentId: 'e1', employeeNo: 'E-001', name: 'Amna Khan', coverageLevel: 'family',
    policyNumber: 'P-1', validFrom: '2027-01-01', validTo: null, coveredRelationIds: ['r1'], covered: [{ id: 'r1', relation: 'child', name: 'Sara Khan' }], employeePremium: 500, employerPremium: 700, rowVersion: 1, ...o,
  });
  const HR = ['hrm.benefit_enrollments.read', 'hrm.benefit_enrollments.create', 'hrm.benefit_enrollments.update', 'hrm.person_relations.read', 'hrm.employments.read'];
  const serveEnrolment = (row: Record<string, unknown>) => serve((method, url) => {
    if (method === 'POST') return json({ id: 'en2' }, 201);
    if (url.includes('/benefit-enrollments')) return json({ enrollments: [row] });
    if (url.includes('/person-relations')) return json({ items: [{ id: 'r1', fullName: 'Sara Khan', relation: 'child', isDependent: true }, { id: 'r2', fullName: 'Bilal Khan', relation: 'child', isDependent: true }, { id: 'r3', fullName: 'Uncle', relation: 'other', isDependent: false }], next: null });
    if (url.includes('/employments/e1')) return json({ id: 'e1', personId: 'p1' });
    return json({});
  });

  it('FR-HRM-CMP-05 changes an enrolment from a day: the new premium and one more dependant, nothing else', async () => {
    serveEnrolment(ENROLMENT());
    show(<BenefitsScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('button', { name: 'Change the enrolment of E-001' }));
    const premium = screen.getByRole('textbox', { name: /Employee premium/ });
    await userEvent.clear(premium);
    await userEvent.type(premium, '650.25');
    await userEvent.click(await screen.findByRole('checkbox', { name: 'Bilal Khan' }));
    expect(screen.queryByRole('checkbox', { name: 'Uncle' })).toBeNull();
    await day(/The change applies from/, '2027-03-01');
    await userEvent.click(screen.getByRole('button', { name: 'Save the change' }));
    await vi.waitFor(() => expect(written('POST', '/benefit-enrollments/en1/change')).toBe('{"validFrom":"2027-03-01","employeePremium":650.25,"coveredRelationIds":["r1","r2"]}'));
  });

  it('GHR-06 a premium the person may not see is neither offered nor sent, and a value cannot be emptied', async () => {
    serveEnrolment(ENROLMENT({ employeePremium: undefined, employerPremium: undefined }));
    show(<BenefitsScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('button', { name: 'Change the enrolment of E-001' }));
    expect(screen.queryByRole('textbox', { name: /premium/i })).toBeNull();
    const policy = screen.getByRole('textbox', { name: /Policy number/ });
    await userEvent.clear(policy);
    await day(/The change applies from/, '2027-03-01');
    await userEvent.click(screen.getByRole('button', { name: 'Save the change' }));
    expect(await screen.findByText('This cannot be emptied; enter the new value.')).toBeTruthy();
    expect(sent.some((c) => c.method === 'POST')).toBe(false);
    await userEvent.type(policy, 'P-2');
    await userEvent.click(screen.getByRole('button', { name: 'Save the change' }));
    await vi.waitFor(() => expect(written('POST', '/change')).toBe('{"validFrom":"2027-03-01","policyNumber":"P-2"}'));
  });

  const CYCLE = (o: Record<string, unknown> = {}) => ({
    id: 'cy1', companyId: COMPANY, name: 'Annual 2027', effectiveDate: '2027-01-01', status: 'draft', currencyCode: 'PKR', basisComponentId: 'c1', reviewCycleId: null, exceptionApproved: false, exceptionReason: null, proposalCounts: {}, rowVersion: 1,
    budget: { amount: 100000.5, committed: 0, inApproval: 0, recommended: 0, left: 100000.5, over: false }, ...o,
  });
  const MAKER = ['hrm.increment_cycles.read', 'hrm.increment_cycles.update', 'hrm.increment_cycles.create', 'hrm.increment_proposals.read'];
  const serveCycle = (cycle: Record<string, unknown>) => serve((method, url) => {
    if (method === 'PUT') return json({ id: 'cy1' });
    if (method === 'POST') return json({ id: 'cy1' }, 201);
    if (url.includes('/proposals')) return json({ proposals: [] });
    if (url.includes('/increment-cycles/cy1')) return json(cycle);
    if (url.includes('/increment-cycles')) return json({ cycles: [cycle], basisComponents: [{ id: 'c1', code: 'BASIC' }, { id: 'c3', code: 'HOUSE' }] });
    return problem('errors.access.forbidden', 403); // HR may not read the pay components themselves (R-2944)
  });

  it('FR-HRM-CMP-02 corrects a draft cycle, and an open one only by name and budget', async () => {
    serveCycle(CYCLE());
    show(<IncrementsScreen />, shell(MAKER));
    await userEvent.click(await screen.findByRole('button', { name: 'Open Annual 2027' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Change Annual 2027' }));
    await choose(/Pay component raised/, 'HOUSE');
    await userEvent.click(screen.getByRole('button', { name: 'Save the change' }));
    await vi.waitFor(() => expect(written('PUT', '/increment-cycles/cy1')).toBe('{"basisComponentId":"c3"}'));
    cleanup();
    serveCycle(CYCLE({ status: 'open' }));
    show(<IncrementsScreen />, shell(MAKER));
    await userEvent.click(await screen.findByRole('button', { name: 'Open Annual 2027' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Change Annual 2027' }));
    expect(screen.queryByRole('group', { name: /Effective from/ })).toBeNull();
    const budget = screen.getByRole('textbox', { name: 'Budget' });
    expect((budget as HTMLInputElement).value).toBe('100000.5');
    await userEvent.clear(budget);
    await userEvent.click(screen.getByRole('button', { name: 'Save the change' }));
    expect(await screen.findByText('A budget that was set cannot be removed; enter another amount.')).toBeTruthy();
    await userEvent.type(budget, '250,000.1234');
    await userEvent.click(screen.getByRole('button', { name: 'Save the change' }));
    await vi.waitFor(() => expect(written('PUT', '/increment-cycles/cy1')).toBe('{"budgetAmount":250000.1234}'));
  });

  it('R-2944 a new cycle offers the components the server names, for somebody who may not read pay components', async () => {
    serveCycle(CYCLE());
    show(<IncrementsScreen />, shell(MAKER));
    await userEvent.click(await screen.findByRole('button', { name: 'New cycle' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Name/ }), 'Mid year');
    await day(/Effective from/, '2027-07-01');
    await userEvent.type(screen.getByRole('textbox', { name: /Budget/ }), '1,000,000');
    await choose(/Pay component raised/, 'BASIC');
    await userEvent.click(screen.getByRole('button', { name: 'Create cycle' }));
    await vi.waitFor(() => expect(written('POST', '/increment-cycles')).toContain('"budgetAmount":1000000'));
  });

  it('FR-HRM-PAY-20 corrects the base of a draft with its version, and says who then approves; an approved year has no such button', async () => {
    const YEAR = (o: Record<string, unknown> = {}) => ({
      id: 'f1', companyId: COMPANY, fundCode: 'test_fund', periodStart: '2025-07-01', periodEnd: '2026-06-30', baseKind: 'test_profit', baseAmount: '10000000.00', currencyCode: 'PKR', baseSource: 'TEST accounts', fileIds: ['file1'], status: 'draft',
      enteredBy: 'u-other', approvedBy: null, approvedAt: null, rate: null, liability: null, distributed: null, undistributed: null, eligibleWorkers: null, lockedAt: null, accountingEventId: null, reversedAt: null, reverseReason: null, rowVersion: 4, ...o,
    });
    const serveYear = (year: Record<string, unknown>) => serve((method, url) => (url.includes('/company-funds/f1') ? json({ row: year, shares: [], steps: [], canApprove: true }) : method === 'GET' && url.includes('/company-funds') ? json({ items: [year] }) : json({})));
    const FUND = ['hrm.company_contributions.read', 'hrm.company_contributions.manage'];
    serveYear(YEAR());
    show(<CompanyFundsScreen />, shell(FUND));
    await userEvent.click(await screen.findByRole('button', { name: 'Open test_fund' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Correct the base' }));
    expect(screen.getByText(/another person must approve it/)).toBeTruthy();
    const amount = screen.getByRole('textbox', { name: /Base amount/ });
    await userEvent.clear(amount);
    await userEvent.type(amount, '12,000,000.5');
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Save draft' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'PUT')).toBeTruthy());
    expect(sent.find((c) => c.method === 'PUT')).toMatchObject({ url: '/api/hrm/company-funds/f1', body: { baseAmount: '12000000.5', fundCode: 'test_fund', fileIds: ['file1'], rowVersion: 4 } });
    cleanup();
    serveYear(YEAR({ status: 'approved' }));
    show(<CompanyFundsScreen />, shell(FUND));
    await userEvent.click(await screen.findByRole('button', { name: 'Open test_fund' }));
    await screen.findByRole('button', { name: 'Send back' });
    expect(screen.queryByRole('button', { name: 'Correct the base' })).toBeNull();
  });
});
