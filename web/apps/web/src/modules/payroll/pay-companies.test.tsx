// Slice S1.75b: every company's payroll on one screen (FR-HRM-PAY-37, FR-XM-27, R-2069), the exchange rate of a pay period that another person approves (R-2064, FR-XM-32), and the
// loan of a person who moved to another company (FR-XM-30, R-2067). Fictional currencies.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import PayCompaniesScreen from './pay-companies';
import { LoanTransferPanel } from './loan-transfer';
import type { CompanyPayRow, PeriodRates } from '../../api/pay';
import type { LoanDetail, LoanMove } from '../../api/loans';
import { json, shell, show } from '../admin/access-test-support';
import './loans-messages';

const run = (extra: Partial<CompanyPayRow['runs'][number]> = {}): CompanyPayRow['runs'][number] => ({
  id: 'r1', runNo: 'PR-01', kind: 'regular', status: 'locked', currencyCode: 'PKR', employees: 3, incomplete: 0, blocking: 0, warnings: 0,
  payments: { batches: 2, paid: 1 }, journal: { waiting: 1, exported: 0 }, totals: { gross: 1200, net: 1000.5, employer: 0 }, ...extra,
});
const row = (extra: Partial<CompanyPayRow> = {}): CompanyPayRow => ({
  companyId: 'c1', payGroupId: 'g1', code: 'MONTHLY', nameI18n: { en: 'Monthly staff' }, currencyCode: 'PKR', day: '2026-12-25',
  period: { id: 'p1', startDate: '2026-12-01', endDate: '2026-12-31', cutOffDate: '2026-12-28', paymentDate: '2027-01-05', status: 'open' }, missingRates: [], runs: [run()], ...extra,
});
const rates = (extra: Partial<PeriodRates> = {}): PeriodRates => ({
  payPeriodId: 'p1', companyId: 'c1', currencyCode: 'PKR', periodStart: '2026-12-01', periodEnd: '2026-12-31', closed: false, fixed: false,
  currencies: [{ currencyCode: 'USD', needed: true, current: null, pending: null, history: [] }], ...extra,
});

interface Sent { url: string; text: string }
function serve(answers: Record<string, unknown>, sent: Sent[] = [], post: unknown = { requestId: 'q1' }) {
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const [path = ''] = url.split('?');
    if ((init?.method ?? 'GET') !== 'GET') { sent.push({ url: path, text: String(init?.body ?? '') }); return json(post, 202); }
    return path in answers ? json(answers[path]) : json({ title: 'errors.access.forbidden' }, 403);
  }));
}
const RATES = '/api/hrm/pay-periods/p1/rates';
const open = (permissions: string[]) => show('/payroll/companies', '/payroll/companies', <PayCompaniesScreen />, shell(permissions));

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-PAY-37 FR-XM-27 every company’s payroll on one screen', () => {
  it('shows a table per company with stage, problems, own currency, payments and journal, and adds nothing up', async () => {
    serve({ '/api/hrm/pay/companies': { companies: 2, more: false, items: [row(), row({ companyId: 'other', payGroupId: 'g2', code: 'ABROAD', currencyCode: 'AED', missingRates: ['USD'], runs: [run({ id: 'r2', runNo: 'PR-02', status: 'calculated', currencyCode: 'AED', incomplete: 2, blocking: 1, payments: null, journal: null, totals: null })] })] } });
    open(['hrm.pay_runs.read']);
    const tables = await screen.findAllByRole('table');
    expect(tables).toHaveLength(2);
    expect(within(tables[0]!).getByRole('link', { name: 'Open run PR-01' }).getAttribute('href')).toBe('/payroll/runs/r1');
    expect(tables[0]!.textContent).toContain('1,000.5');
    expect(within(tables[0]!).getByText('1 of 2 paid')).toBeTruthy();
    expect(within(tables[0]!).getByText('Waiting for export')).toBeTruthy();
    expect(within(tables[1]!).getByText('Rate missing: USD')).toBeTruthy();
    expect(within(tables[1]!).getByText('2 not worked out')).toBeTruthy();
    expect(tables[1]!.textContent).not.toContain('1,000'); // no amount the server did not send
    expect(screen.queryByText(/total of all/i)).toBeNull();
    expect(screen.queryByRole('button', { name: /Exchange rates/ })).toBeNull(); // needs its own permission
  });

  it('says plainly what is missing: no permission, no group, no period, no run', async () => {
    serve({});
    open([]);
    expect(await screen.findByText('You may not see payroll runs.')).toBeTruthy();
    cleanup();
    serve({ '/api/hrm/pay/companies': { companies: 0, more: false, items: [] } });
    open(['hrm.pay_runs.read']);
    expect(await screen.findByText('No pay group to show')).toBeTruthy();
    cleanup();
    serve({ '/api/hrm/pay/companies': { companies: 1, more: false, items: [row({ period: null, runs: [] })] } });
    open(['hrm.pay_runs.read']);
    expect(await screen.findByText('No period for this day')).toBeTruthy();
    expect(screen.getByText('Not started')).toBeTruthy();
  });
});

describe('FR-HRM-PAY-37 FR-XM-32 the exchange rate of a pay period', () => {
  const WRITE = ['hrm.pay_runs.read', 'hrm.pay_period_rates.read', 'hrm.pay_period_rates.manage'];
  const openRates = async (d: PeriodRates, sent: Sent[] = [], references: unknown = { items: [{ id: 'x1', type: 'SBP', rateDate: '2026-12-24', rate: '278.45' }] }, permissions = WRITE) => {
    serve({ '/api/hrm/pay/companies': { companies: 1, more: false, items: [row({ missingRates: ['USD'] })] }, [RATES]: d, '/api/hrm/pay-periods/p1/reference-rates': references }, sent);
    open(permissions);
    await userEvent.click(await screen.findByRole('button', { name: /Exchange rates of period/ }));
    return screen.findByRole('dialog');
  };

  it('sends the typed digits exactly, with date and source, for another person to approve', async () => {
    const sent: Sent[] = [];
    const dialog = await openRates(rates(), sent);
    expect(await within(dialog).findByText('No approved rate for USD yet')).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Ask for a rate' }));
    const ask = await screen.findByRole('dialog', { name: 'Ask for a rate' });
    const send = within(ask).getByRole('button', { name: 'Send for approval' });
    expect(send).toHaveProperty('disabled', true); // no way of choosing is assumed
    await userEvent.click(within(ask).getByRole('button', { name: /Where the rate comes from/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Typed here' }));
    const value = within(ask).getByRole('textbox', { name: /PKR for 1 USD/ });
    await userEvent.type(value, '278,5');
    expect(await within(ask).findByText('Enter a number above zero, for example 278.5.')).toBeTruthy();
    await userEvent.clear(value);
    await userEvent.type(value, '278.1234567891');
    const segments = within(ask).getAllByRole('spinbutton');
    for (const [n, digits] of ['31', '12', '2026'].entries()) { await userEvent.click(segments[n]!); await userEvent.keyboard(digits); }
    await userEvent.type(within(ask).getByRole('textbox', { name: /Source/ }), 'Bank letter');
    await waitFor(() => expect(send).toHaveProperty('disabled', false));
    await userEvent.click(send);
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]!.url).toBe(RATES);
    expect(sent[0]!.text).toContain('"rate":278.1234567891');
    expect(JSON.parse(sent[0]!.text)).toMatchObject({ fromCurrency: 'USD', source: 'Bank letter' });
    expect(await screen.findByText('The rate for USD was sent for approval.')).toBeTruthy();
  });

  it('offers the company’s rate list without choosing from it, and nothing while one waits or the rate is fixed', async () => {
    const sent: Sent[] = [];
    const dialog = await openRates(rates(), sent);
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Ask for a rate' }));
    const ask = await screen.findByRole('dialog', { name: 'Ask for a rate' });
    await userEvent.click(within(ask).getByRole('button', { name: /Where the rate comes from/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'From the company\'s rate list' }));
    expect(within(ask).getByRole('button', { name: 'Send for approval' })).toHaveProperty('disabled', true);
    await userEvent.click(await within(ask).findByRole('button', { name: /^(?!Where).*Rate/ }));
    await userEvent.click(await screen.findByRole('option', { name: /278.45/ }));
    await userEvent.click(within(ask).getByRole('button', { name: 'Send for approval' }));
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(JSON.parse(sent[0]!.text)).toEqual({ fromCurrency: 'USD', referenceRateId: 'x1' });
    cleanup();

    const current = { id: 'a1', rate: '278.45', rateDate: '2026-12-24', sourceKind: 'reference' as const, source: 'SBP' };
    let shown = await openRates(rates({ currencies: [{ currencyCode: 'USD', needed: true, current, pending: { requestId: 'q', mine: true }, history: [] }] }));
    expect(await within(shown).findByText('A rate for USD waits for approval.')).toBeTruthy();
    expect(within(shown).queryByRole('button', { name: /Ask for/ })).toBeNull();
    cleanup();
    shown = await openRates(rates({ fixed: true, currencies: [{ currencyCode: 'USD', needed: true, current, pending: null, history: [current] }] }));
    expect(await within(shown).findByText('A run of this period is locked, so an approved rate can no longer change.')).toBeTruthy();
    expect(within(shown).queryByRole('button', { name: /Ask for/ })).toBeNull();
    expect(within(shown).getByText('1 earlier rate')).toBeTruthy();
  });
});

describe('FR-XM-30 a loan whose borrower moved to another company', () => {
  const loan = (extra: Partial<LoanDetail> = {}) => ({ id: 'l1', loanNo: 'LN-1', status: 'active', employmentId: 'e1', borrowerMoved: true, ...extra }) as LoanDetail;
  const move = (state: string, extra: Partial<LoanMove['items'][number]> = {}): LoanMove => ({
    fromEmploymentId: 'e1', toEmploymentId: 'e2', firstDay: '2027-01-01', types: [{ id: 't1', code: 'STAFF', kind: 'loan' }, { id: 't2', code: 'ADV', kind: 'advance' }],
    items: [{ loanId: 'l1', loanNo: 'LN-1', kind: 'loan', state, hasGuarantor: false, movedToLoanId: null, movedToLoanNo: null, ...extra }],
  });
  const URL = '/api/hrm/employments/e1/loan-transfer';
  const panel = (d: LoanDetail, permissions = ['hrm.loans.read', 'hrm.loans.transfer']) => show('/x', '/x', <LoanTransferPanel d={d} />, shell(permissions));

  it('says why a loan has not moved, and asks nothing for a loan without a move', async () => {
    serve({ [URL]: move('waiting_payroll', { hasGuarantor: true }) });
    panel(loan());
    expect(await screen.findByText('Waiting for the first company\'s last payroll of this person.')).toBeTruthy();
    expect(screen.getByText('The guarantor does not move with the loan.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Move now' })).toBeNull();
    cleanup();
    serve({});
    panel(loan({ borrowerMoved: false }));
    expect(vi.mocked(fetch)).not.toHaveBeenCalled();
  });

  it('lets a person with the right choose the new company’s type of the same kind, and says when it moved', async () => {
    const sent: Sent[] = [];
    serve({ [URL]: move('needs_type') }, sent, { ...move('moved', { movedToLoanId: 'l2', movedToLoanNo: 'LN-9' }), moved: 1 });
    panel(loan());
    const button = await screen.findByRole('button', { name: 'Move now' });
    expect(button).toHaveProperty('disabled', true);
    await userEvent.click(screen.getByRole('button', { name: /Loan type of the new company/ }));
    expect(screen.queryByRole('option', { name: 'ADV' })).toBeNull();
    await userEvent.click(await screen.findByRole('option', { name: 'STAFF' }));
    await userEvent.click(button);
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(JSON.parse(sent[0]!.text)).toEqual({ maps: [{ loanId: 'l1', toLoanTypeId: 't1' }] });
    expect(await screen.findByText('The loan moved to the new company.')).toBeTruthy();
    cleanup();
    serve({ [URL]: move('needs_type') });
    panel(loan(), ['hrm.loans.read']);
    await screen.findByText(/has no loan type with this code/);
    expect(screen.queryByRole('button', { name: 'Move now' })).toBeNull();
  });
});
