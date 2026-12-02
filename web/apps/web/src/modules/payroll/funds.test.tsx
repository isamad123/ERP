// The S1.54d screens (slice S1.54 part d, gaps G10 to G12; FR-HRM-PAY-17 to -20, FR-XM-32, GHR-06): company fund years with the second person's approval, the lock and the reversal, the
// shares and the worker list (no wage without the salary class), the payable report; tax elections verified by someone else, refusals in the server's words; the taxpayer class
// records with their inputs; the permission-denied state and both languages. TEST ONLY fictional figures.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/funds.en.json';
import ur from '@erp/i18n/messages/funds.ur.json';
import { COMPANY, json, posts, problem, serve, shell, show, type Body } from '../hrm/leave-test-kit';
import CompanyFundsScreen from './funds';
import TaxElectionsScreen from './tax-elections';

const YEAR = (o: Record<string, unknown> = {}) => ({
  id: 'f1', companyId: COMPANY, fundCode: 'test_fund', periodStart: '2025-07-01', periodEnd: '2026-06-30', baseKind: 'test_profit', baseAmount: '10000000.00', currencyCode: 'PKR',
  baseSource: 'TEST accounts', fileIds: ['file1'], status: 'draft', enteredBy: 'u-other', approvedBy: null, approvedAt: null, rate: null, liability: null, distributed: null, undistributed: null,
  eligibleWorkers: null, lockedAt: null, accountingEventId: null, reversedAt: null, reverseReason: null, rowVersion: 1, ...o,
});
const DETAIL = (o: Record<string, unknown> = {}) => ({ row: YEAR(o), shares: [], steps: [], canApprove: true });
const FUNDS = ['hrm.company_contributions.read', 'hrm.company_contributions.manage', 'hrm.company_contributions.approve', 'hrm.company_contribution_workers.read'];

function serveFunds(year: Record<string, unknown>, extra?: (m: string, u: string, b: Body) => Response | undefined) {
  serve((method, url, body) => {
    const custom = extra?.(method, url, body);
    if (custom) return custom;
    if (url.includes('/company-funds/payable')) return json({ items: [{ id: 'f1', fundCode: 'test_fund', periodStart: '2025-07-01', periodEnd: '2026-06-30', status: 'locked', region: 'TA', amount: '300000.00', liability: '500000.00', currencyCode: 'PKR' }] });
    if (url.includes('/workers')) return json({ total: 2, items: [
      { employmentId: 'e1', employeeNo: 'E-001', region: 'TA', serviceDays: 365, eligible: true, reason: null, wages: null, share: null, currencyCode: 'PKR' },
      { employmentId: 'e2', employeeNo: 'E-002', region: 'TB', serviceDays: 30, eligible: false, reason: 'service', wages: null, share: null, currencyCode: 'PKR' },
    ] });
    if (url.includes('/company-funds/f1')) return json(DETAIL(year));
    if (url.includes('/company-funds')) return json({ items: [YEAR(year)] });
    return json({});
  });
}

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-PAY-20 company funds', () => {
  it('lists the years and a second person approves a draft; a refusal for one\'s own base is said in plain words', async () => {
    serveFunds({}, (m, u) => (m === 'POST' && u.endsWith('/company-funds/f1/approve') ? problem('errors.hrm.pay.fund.own_base', 403) : undefined));
    show(<CompanyFundsScreen />, shell(FUNDS));
    const table = await screen.findByRole('table', { name: 'Fund years' });
    expect(within(table).getByText('test_fund')).toBeTruthy();
    expect(within(table).getByText('Draft')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Open test_fund' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Approve' }));
    expect(await screen.findByText('You entered this base, so another person must approve it.')).toBeTruthy();
    expect(posts().some((p) => p.url.endsWith('/company-funds/f1/approve'))).toBe(true);
  });

  it('an approved year shows its shares and the worker list without wages for a person without the salary class, and can be locked', async () => {
    serveFunds({ status: 'approved', liability: '500000.00', distributed: '150000.00', undistributed: '350000.00', eligibleWorkers: 1 });
    show(<CompanyFundsScreen />, shell(FUNDS));
    await userEvent.click(await screen.findByRole('button', { name: 'Open test_fund' }));
    const workers = await screen.findByRole('table', { name: 'Eligible workers' });
    expect(within(workers).getByText('E-001')).toBeTruthy();
    expect(within(workers).getByText('No · Too little service')).toBeTruthy();
    expect(within(workers).getAllByText('Not shown').length).toBeGreaterThan(0);
    await userEvent.click(screen.getByRole('button', { name: 'Lock and raise the accounting event' }));
    await vi.waitFor(() => expect(posts().some((p) => p.url.endsWith('/company-funds/f1/lock'))).toBe(true));
  });

  it('a locked year is reversed only with a reason, and the payable report lists the regions', async () => {
    serveFunds({ status: 'locked', liability: '500000.00' });
    show(<CompanyFundsScreen />, shell(FUNDS));
    await userEvent.click(await screen.findByRole('button', { name: 'Open test_fund' }));
    const reverse = await screen.findByRole('button', { name: 'Reverse' });
    expect(reverse.hasAttribute('disabled') || reverse.getAttribute('aria-disabled') === 'true').toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: 'Reason for the reversal' }), 'TEST restated');
    await userEvent.click(screen.getByRole('button', { name: 'Reverse' }));
    await vi.waitFor(() => expect(posts().find((p) => p.url.endsWith('/company-funds/f1/reverse'))?.body).toEqual({ reason: 'TEST restated' }));
    await userEvent.click(screen.getByRole('tab', { name: 'Payable' }));
    const payable = await screen.findByRole('table', { name: 'Payable by region' });
    expect(within(payable).getByText('TA')).toBeTruthy();
  });

  it('a reader without the right to act sees no actions, and a person without access is told so', async () => {
    serveFunds({ status: 'approved', liability: '500000.00' });
    show(<CompanyFundsScreen />, shell(['hrm.company_contributions.read']));
    await userEvent.click(await screen.findByRole('button', { name: 'Open test_fund' }));
    await screen.findByRole('region', { name: 'Fund year' });
    expect(screen.queryByRole('button', { name: 'Lock and raise the accounting event' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Enter a base' })).toBeNull();
    cleanup();
    serveFunds({});
    show(<CompanyFundsScreen />, shell([]));
    expect(await screen.findByText('You do not have access to company funds.')).toBeTruthy();
  });
});

describe('FR-HRM-PAY-18 FR-XM-32 tax elections and the taxpayer class', () => {
  const ELECTION = (o: Record<string, unknown> = {}) => ({
    id: 'el1', companyId: COMPANY, employmentId: 'e1', employeeNo: 'E-001', taxYear: 2026, kind: 'loss_of_employment', status: 'recorded', currencyCode: 'PKR', fileIds: ['f'], note: null,
    createdBy: 'u-other', createdAt: '2026-12-01T00:00:00Z', decidedAt: null, decisionReason: null, canDecide: true, amountsShown: true,
    years: [{ taxYear: 2024, taxableIncome: '1000000.00', tax: '100000.00' }], ...o,
  });
  const RIGHTS = ['hrm.tax_elections.read', 'hrm.tax_elections.record', 'hrm.pay.tax.verify', 'hrm.taxpayer_class_records.read', 'hrm.taxpayer_class_records.evaluate'];

  it('a verifier verifies an election recorded by someone else; the server\'s refusal is shown', async () => {
    serve((m, u) => {
      if (m === 'POST' && u.endsWith('/tax-elections/el1/decide')) return problem('errors.hrm.pay.tax.election.own', 403);
      if (u.includes('/tax-election-queue')) return json({ items: [ELECTION()] });
      return json({ items: [] });
    });
    show(<TaxElectionsScreen />, shell(RIGHTS));
    const table = await screen.findByRole('table', { name: 'Tax elections' });
    expect(within(table).getByText('Loss of employment at the average rate')).toBeTruthy();
    expect(within(table).getByText('Waiting for verification')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Verify E-001' }));
    expect(await screen.findByText('You recorded this election, so another person must verify it.')).toBeTruthy();
  });

  it('the class records show their inputs only with the salary class, and payroll evaluates on request', async () => {
    serve((m, u) => {
      if (m === 'POST' && u.endsWith('/pay/tax/classes/evaluate')) return json({ items: [{ employmentId: 'e1', employeeNo: 'E-001', classCode: 'test_salaried' }] });
      if (u.includes('/pay/tax/classes')) return json({ items: [
        { id: 'r1', employmentId: 'e1', employeeNo: 'E-001', taxYear: 2026, classCode: 'test_salaried', basis: 'year_start', current: true, amountsShown: false, salaryIncome: null, otherIncome: null, salaryShare: null,
          threshold: '0.75', comparison: 'above', currencyCode: 'PKR', createdAt: '2026-07-01T00:00:00Z' },
      ] });
      return json({ items: [] });
    });
    show(<TaxElectionsScreen />, shell(RIGHTS));
    await userEvent.click(await screen.findByRole('tab', { name: 'Taxpayer class' }));
    const table = await screen.findByRole('table', { name: 'Taxpayer class records' });
    expect(within(table).getByText('test_salaried · In force')).toBeTruthy();
    expect(within(table).getAllByText('Not shown').length).toBe(3);
    await userEvent.click(screen.getByRole('button', { name: 'Evaluate the class of everyone now' }));
    await vi.waitFor(() => expect(posts().find((p) => p.url.endsWith('/pay/tax/classes/evaluate'))?.body).toEqual({ companyId: COMPANY }));
  });

  it('a person without access is told so', async () => {
    serve(() => json({ items: [] }));
    show(<TaxElectionsScreen />, shell([]));
    expect(await screen.findByText('You do not have access to tax elections.')).toBeTruthy();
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
