// The provident fund, liability and total rewards screens (slice S1.44b Build items 5 to 7; FR-HRM-CMP-04, CMP-06, CMP-07, GHR-06, FR-XM-32): accounts and balances for HR, a person without the salary class (no
// figure at all), a statement, a request that waits for a second person, a refused request in the server's words, the profit allocation (shown first, then asked for), the liabilities (a kind with no rule
// is listed), the total rewards statement and a person's own fund, the permission-denied state, the read-only state and both languages. Every number here is a TEST value.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/fund.en.json';
import ur from '@erp/i18n/messages/fund.ur.json';
import { COMPANY, json, posts, problem, serve, shell, show, type Body } from '../hrm/leave-test-kit';
import FundScreen from './fund';
import LiabilitiesScreen from './liabilities';
import MyFundScreen from './my-fund';
import MyRewardsScreen from './my-rewards';
import { RewardsPanel } from './rewards-panel';

const ACCOUNT = (o: Record<string, unknown> = {}) => ({
  id: 'ac1', companyId: COMPANY, employmentId: 'e1', employeeNo: 'E-001', name: 'Amna Khan', schemeCode: 'test_pf', openedOn: '2027-01-01', closedOn: null, currencyCode: 'PKR', status: 'active', rowVersion: 1, balance: 20000, ...o,
});
const STATEMENT = {
  accountId: 'ac1', companyId: COMPANY, employmentId: 'e1', employeeNo: 'E-001', name: 'Amna Khan', schemeCode: 'test_pf', currencyCode: 'PKR', status: 'active', from: '2027-01-01', to: '2027-03-31', moneyVisible: true, opening: 0, closing: 20000,
  entries: [{ id: 'x1', date: '2027-02-28', kind: 'employee_contribution', amount: 10000, reference: 'RUN-1' }, { id: 'x2', date: '2027-02-28', kind: 'employer_contribution', amount: 10000, reference: 'RUN-1' }],
  totals: [{ kind: 'employee_contribution', amount: 10000 }, { kind: 'employer_contribution', amount: 10000 }],
};
const HR = ['hrm.provident_fund_accounts.read', 'hrm.provident_fund_accounts.create', 'hrm.provident_fund_accounts.update', 'hrm.provident_fund_ledger.read', 'hrm.provident_fund_ledger.create', 'hrm.provident_fund_ledger.allocate'];
const REWARDS = {
  employmentId: 'e1', employeeNo: 'E-001', name: 'Amna Khan', year: 2027, currencyCode: 'PKR', from: '2027-01-01', to: '2027-03-31',
  sections: {
    pay: { gross: 100000, deductions: 10000, net: 90000, employer_cost: 10000, periods: 3, earnings: [{ code: 'BASIC', name: 'Basic', name_ur: 'بنیادی', amount: 100000 }], deduction_lines: [], employer_lines: [{ code: 'PFER', name: 'Provident fund employer', name_ur: 'آجر', amount: 10000 }], others: [] },
    benefits: [{ code: 'MED1', name: 'Staff medical', name_ur: 'طبی', periods: 3, employee_premium: 1500, employer_premium: 2100 }],
    provident_fund: [{ scheme: 'test_pf', currency: 'PKR', opening: 0, employee: 10000, employer: 10000, profit: 0, other: 0, closing: 20000 }],
    liabilities: [{ kind: 'gratuity', balance: 100000, currency: 'PKR' }],
    hidden: [] as string[],
  },
};

function serveFund(over: { accounts?: unknown[]; denied?: boolean; statement?: unknown } = {}, extra?: (m: string, u: string, b: Body) => Response | undefined) {
  serve((method, url, body) => {
    const custom = extra?.(method, url, body);
    if (custom) return custom;
    if (over.denied) return problem('errors.access.forbidden', 403);
    if (url.includes('/statement')) return json(over.statement ?? STATEMENT);
    if (url.includes('/my/provident-fund')) return json({ accounts: over.accounts ?? [ACCOUNT()] });
    if (url.includes('/pf/accounts')) return json({ accounts: over.accounts ?? [ACCOUNT()] });
    if (url.includes('/my/rewards')) return json({ employments: [{ id: 'e1', employeeNo: 'E-001', companyId: COMPANY }], years: [2027, 2026] });
    if (url.includes('/rewards/')) return json(REWARDS);
    if (url.includes('/liabilities/summary')) return json({ companyId: COMPANY, summary: [{ payPeriodId: 'pp1', periodEnd: '2027-03-31', kind: 'gratuity', currencyCode: 'PKR', rows: 2, people: 2, movement: 150000 }], kindsWithoutRule: ['leave_encashment'] });
    if (url.includes('/pay-calendar')) return json({ items: [{ id: 'pp1', companyId: COMPANY, payGroupId: 'g1', payGroupCode: 'PG1', periodNo: 3, taxYear: 2027, startDate: '2027-03-01', endDate: '2027-03-31', cutOffDate: '2027-03-25', paymentDate: '2027-03-31', status: 'closed', daysToCutOff: 0, daysToPayment: 0, rowVersion: 1 }], more: false });
    return json({});
  });
}

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-CMP-04 the provident fund accounts for HR', () => {
  it('FR-XM-30 says why the account of somebody who moved to another company is still open, and nothing for the others (S1.83f)', async () => {
    serveFund({ accounts: [ACCOUNT({ transfer: 'no_scheme' }), ACCOUNT({ id: 'ac2', employeeNo: 'E-002', transfer: 'waiting_payroll' }), ACCOUNT({ id: 'ac3', employeeNo: 'E-003' })] });
    show(<FundScreen />, shell(HR));
    const rows = within(await screen.findByRole('table', { name: 'Provident fund accounts' })).getAllByRole('row').slice(1);
    expect(rows[0]!.textContent).toContain('open an account with this code there');
    expect(rows[1]!.textContent).toContain('when the last payroll here is paid');
    expect(rows[2]!.textContent).not.toContain('another company');
    for (const state of ['due', 'waiting_payroll', 'waiting_request', 'service_restarted', 'no_scheme', 'other_currency', 'account_closed', 'waiting_salary', 'waiting_period', 'no_pay_group']) {
      expect((en as Record<string, string>)[`fnd.transfer.${state}`]).toBeTruthy();
      expect((ur as Record<string, string>)[`fnd.transfer.${state}`]).toMatch(/[\u0600-\u06FF]/);
    }
  });

  it('lists the accounts with their balance and shows the statement the server worked out', async () => {
    serveFund();
    show(<FundScreen />, shell(HR));
    const table = await screen.findByRole('table', { name: 'Provident fund accounts' });
    expect(within(table).getByText('test_pf')).toBeTruthy();
    expect(within(table).getByText(/20,000/)).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Statement' }));
    const entries = await screen.findByRole('table', { name: 'Entries' });
    expect(within(entries).getAllByText(/10,000/).length).toBe(2);
    expect(screen.getByText('Closing balance')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Document in Urdu' })).toBeTruthy();
  });

  it('GHR-06: a person without the salary class sees the account and no figure, in the list and in the statement', async () => {
    const hidden: Record<string, unknown> = ACCOUNT();
    delete hidden.balance;
    serveFund({ accounts: [hidden], statement: { ...STATEMENT, moneyVisible: false, opening: null, closing: null, entries: [], totals: [] } });
    show(<FundScreen />, shell(HR));
    const table = await screen.findByRole('table', { name: 'Provident fund accounts' });
    expect(within(table).getByText('Hidden')).toBeTruthy();
    expect(screen.queryByText(/20,000/)).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Statement' }));
    expect(await screen.findByText(/need access to salary data|needs access to salary data|they need access to salary data/i)).toBeTruthy();
    expect(screen.queryByRole('table', { name: 'Entries' })).toBeNull();
  });

  it('FR-XM-32: a withdrawal is sent for approval and said to wait for a second person; the refusal of an own account is said in plain words', async () => {
    serveFund({}, (m, u) => (m === 'POST' && u.endsWith('/pf/accounts/ac1/entries') ? json({ status: 'pending', requestId: 'r1' }, 202) : undefined));
    show(<FundScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('button', { name: 'Ask for an entry' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Amount/ }), '400');
    const date = screen.getByRole('group', { name: /Date/ });
    await userEvent.type(within(date).getAllByRole('spinbutton')[0] as HTMLElement, '03');
    await userEvent.type(within(date).getAllByRole('spinbutton')[1] as HTMLElement, '15');
    await userEvent.type(within(date).getAllByRole('spinbutton')[2] as HTMLElement, '2027');
    await userEvent.click(screen.getByRole('button', { name: 'Send for approval' }));
    await vi.waitFor(() => expect(posts().find((p) => p.url.endsWith('/pf/accounts/ac1/entries'))?.body).toEqual({ kind: 'withdrawal', amount: 400, date: '2027-03-15', reason: null }));
    expect(await screen.findByText(/waits for a second person/)).toBeTruthy();
  });

  it('a refusal is shown in the server\'s words', async () => {
    serveFund({}, (m, u) => (m === 'POST' && u.endsWith('/pf/accounts/ac1/entries') ? problem('errors.hrm.fund.own_account', 409) : undefined));
    show(<FundScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('button', { name: 'Ask for an entry' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Amount/ }), '5');
    const date = screen.getByRole('group', { name: /Date/ });
    await userEvent.type(within(date).getAllByRole('spinbutton')[0] as HTMLElement, '03');
    await userEvent.type(within(date).getAllByRole('spinbutton')[1] as HTMLElement, '15');
    await userEvent.type(within(date).getAllByRole('spinbutton')[2] as HTMLElement, '2027');
    await userEvent.click(screen.getByRole('button', { name: 'Send for approval' }));
    expect(await screen.findByText(/Nobody can move money in, or approve a request about, their own provident fund account/)).toBeTruthy();
  });

  it('shows the permission-denied state and, read-only, offers no action', async () => {
    serveFund({ denied: true });
    show(<FundScreen />, shell(HR));
    expect(await screen.findByText('You do not have access to the provident fund.')).toBeTruthy();
    cleanup();
    serveFund();
    show(<FundScreen />, shell(HR, false));
    await screen.findByRole('table', { name: 'Provident fund accounts' });
    expect(screen.queryByRole('button', { name: 'Ask for an entry' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Open an account' })).toBeNull();
  });
});

describe('FR-HRM-CMP-04 my own provident fund', () => {
  it('shows only the accounts the server returns for the person, with the balance and the statement', async () => {
    serveFund();
    show(<MyFundScreen />, shell(['hrm.provident_fund_accounts.read', 'hrm.provident_fund_ledger.read']));
    const table = await screen.findByRole('table', { name: 'Provident fund accounts' });
    expect(within(table).getByText(/20,000/)).toBeTruthy();
    expect(vi.mocked(fetch).mock.calls.every((c) => !String(c[0]).includes('companyId'))).toBe(true);
    expect(screen.getByRole('button', { name: 'Statement' })).toBeTruthy();
  });

  it('says plainly when there is no account', async () => {
    serveFund({ accounts: [] });
    show(<MyFundScreen />, shell(['hrm.provident_fund_accounts.read']));
    expect(await screen.findByText('You have no provident fund account.')).toBeTruthy();
  });
});

describe('FR-HRM-CMP-04 the profit allocation', () => {
  it('shows the shares first and asks for approval only after them; the rate is the customer\'s own and is never filled in', async () => {
    serveFund({}, (m, u, b) => {
      if (m === 'POST' && u.endsWith('/pf/allocations')) return b?.preview === true ? json({ companyId: COMPANY, schemeCode: 'test_pf', ratePercent: 2.5, date: '2027-03-31', accounts: 1, shares: [{ accountId: 'ac1', employmentId: 'e1', balance: 20000, amount: 500 }], total: 500, leftOut: [{ accountId: 'ac7', employeeNo: 'E-007', name: 'Bilal Raza', balance: 1000, currencyCode: 'PKR' }] }) : json({ status: 'pending', requestId: 'r9', accounts: 1, total: 500 }, 202);
      return undefined;
    });
    show(<FundScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('button', { name: 'Profit allocation' }));
    const rate = await screen.findByRole('textbox', { name: /Rate/ });
    expect((rate as HTMLInputElement).value).toBe('');
    expect((screen.getByRole('button', { name: 'Send for approval' }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: /Scheme/ }), 'test_pf');
    await userEvent.type(rate, '2.5');
    const date = screen.getByRole('group', { name: /Date/ });
    await userEvent.type(within(date).getAllByRole('spinbutton')[0] as HTMLElement, '03');
    await userEvent.type(within(date).getAllByRole('spinbutton')[1] as HTMLElement, '31');
    await userEvent.type(within(date).getAllByRole('spinbutton')[2] as HTMLElement, '2027');
    expect((screen.getByRole('button', { name: 'Send for approval' }) as HTMLButtonElement).disabled).toBe(true); // not before the shares were shown
    await userEvent.click(screen.getByRole('button', { name: 'Show the shares' }));
    expect(await screen.findByText(/500/)).toBeTruthy();
    expect(screen.getByText(/E-007 · Bilal Raza/).closest('li')?.textContent).toMatch(/1,000/); // an account closed since is named, not left out in silence (R-2650)
    await userEvent.click(screen.getByRole('button', { name: 'Send for approval' }));
    await vi.waitFor(() => expect(posts().filter((p) => p.url.endsWith('/pf/allocations')).map((p) => p.body?.preview)).toEqual([true, undefined]));
  });
});

describe('GHR-06 the profit allocation without a right to amounts (S1.92, R-2656)', () => {
  it('names who is left out, shows no figure and says that they are hidden', async () => {
    serveFund({}, (m, u) => (m === 'POST' && u.endsWith('/pf/allocations')
      ? json({ companyId: COMPANY, schemeCode: 'test_pf', ratePercent: 2.5, date: '2027-03-31', accounts: 1, shares: [{ accountId: 'ac1', employmentId: 'e1', balance: null, amount: null }], total: null, leftOut: [{ accountId: 'ac7', employeeNo: 'E-007', name: 'Bilal Raza', balance: null, currencyCode: 'PKR' }] })
      : undefined));
    show(<FundScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('button', { name: 'Profit allocation' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Scheme/ }), 'test_pf');
    await userEvent.type(screen.getByRole('textbox', { name: /Rate/ }), '2.5');
    const parts = within(screen.getByRole('group', { name: /Date/ })).getAllByRole('spinbutton');
    for (const [i, value] of ['03', '31', '2027'].entries()) await userEvent.type(parts[i] as HTMLElement, value);
    await userEvent.click(screen.getByRole('button', { name: 'Show the shares' }));
    expect((await screen.findByText(/E-007 · Bilal Raza/)).closest('li')?.textContent).toBe('E-007 · Bilal Raza: Hidden');
    expect(screen.getByText(/Total to allocate/).textContent).toBe('Total to allocate: Hidden · Accounts: 1');
  });
});

describe('FR-HRM-CMP-07 the liabilities', () => {
  it('lists the accrued movement by period and kind and names the kind with no rule', async () => {
    serveFund();
    show(<LiabilitiesScreen />, shell(['hrm.liability_accruals.read']));
    const table = await screen.findByRole('table', { name: 'Liabilities by period' });
    expect(within(table).getByText(/150,000/)).toBeTruthy();
    expect(await screen.findByText(/No rule is configured for: Leave encashment/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Accrue' })).toBeNull(); // no right to run it
  });

  it('previews an accrual, writes nothing, and then accrues; the result lists what was not configured', async () => {
    serveFund({}, (m, u, b) => (m === 'POST' && u.endsWith('/liabilities/accrue')
      ? json({ payPeriodId: 'pp1', companyId: COMPANY, periodEnd: '2027-03-31', preview: b?.preview === true, kinds: [
        { kind: 'gratuity', hasCalculator: true, employees: 2, added: 2, corrected: 0, unchanged: 0, notConfigured: 0, items: [] },
        { kind: 'leave_encashment', hasCalculator: false, employees: 2, added: 0, corrected: 0, unchanged: 0, notConfigured: 2, items: [] }] })
      : undefined));
    show(<LiabilitiesScreen />, shell(['hrm.liability_accruals.read', 'hrm.liability_accruals.create']));
    await screen.findByRole('table', { name: 'Liabilities by period' });
    await userEvent.click(await screen.findByRole('button', { name: /Pay period/ }));
    await userEvent.click(await screen.findByRole('option', { name: /2027\/3/ }));
    await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
    const result = await screen.findByRole('table', { name: /Preview \(nothing was written\)/ });
    expect(within(result).getByText(/no rule configured/)).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Accrue' }));
    await vi.waitFor(() => expect(posts().filter((p) => p.url.endsWith('/liabilities/accrue')).map((p) => p.body?.preview)).toEqual([true, false]));
  });
});

describe('FR-HRM-CMP-06 the total rewards statement', () => {
  it('shows pay, employer shares, benefits, the fund and the liabilities as the server worked them out, and offers the document in both languages', async () => {
    serveFund();
    show(<RewardsPanel employmentId="e1" year={2027} />, shell(['hrm.comp.rewards.read']));
    expect(await screen.findByText('Gross pay')).toBeTruthy();
    expect(screen.getAllByText(/100,000/).length).toBeGreaterThan(0);
    expect(screen.getByRole('table', { name: 'Benefits' })).toBeTruthy();
    expect(screen.getByRole('table', { name: 'Provident fund' })).toBeTruthy();
    expect(screen.getByRole('table', { name: 'Liabilities' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Document in English' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Document in Urdu' })).toBeTruthy();
  });

  it('GHR-06: a section the reader may not read is named as not shown', async () => {
    serveFund({}, (_m, u) => (u.includes('/rewards/') ? json({ ...REWARDS, sections: { ...REWARDS.sections, liabilities: [], hidden: ['liabilities'] } }) : undefined));
    show(<RewardsPanel employmentId="e1" year={2027} />, shell(['hrm.comp.rewards.read']));
    expect(await screen.findByText(/Not shown to you \(no access\): Liabilities/)).toBeTruthy();
    expect(screen.queryByRole('table', { name: 'Liabilities' })).toBeNull();
  });

  it('GHR-06: a refusal for the salary class is said, and no partial statement is shown', async () => {
    serveFund({}, (_m, u) => (u.includes('/rewards/') ? problem('errors.hrm.comp.salary_class_required', 403) : undefined));
    show(<RewardsPanel employmentId="e1" year={2027} />, shell(['hrm.comp.rewards.read']));
    expect(await screen.findByText('You do not have access to this statement.')).toBeTruthy();
    expect(screen.queryByText('Gross pay')).toBeNull();
  });

  it('a person reads their own statement for the latest year they were paid in and can choose another year', async () => {
    serveFund();
    show(<MyRewardsScreen />, shell(['hrm.comp.rewards.read']));
    expect(await screen.findByText('Gross pay')).toBeTruthy();
    expect(vi.mocked(fetch).mock.calls.some((c) => String(c[0]).endsWith('/api/hrm/rewards/e1/2027'))).toBe(true);
    expect(screen.getByRole('button', { name: /Year/ })).toBeTruthy();
  });
});

describe('S1.44b both languages', () => {
  it('has every English text in Urdu and no text is empty', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    for (const [key, text] of Object.entries(ur)) expect(text.trim(), key).not.toBe('');
  });
});
