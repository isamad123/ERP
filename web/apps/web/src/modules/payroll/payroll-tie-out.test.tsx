// Slice S1.83f: the monthly tie-out page (FR-KRN-QAS-02): the word of the month and of each line, the exact figures of each book, where to look, and every state. Fictional figures.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import PayrollTieOutPage from './payroll-tie-out';
import type { TieOutAnswer, TieOutLine } from '../../api/payroll-tie-out';
import { json, shell, show } from '../admin/access-test-support';

const line = (extra: Partial<TieOutLine> = {}): TieOutLine => ({
  code: 'net_journal', key: null, nameI18n: null, currencyCode: 'PKR', unit: 'money', figures: [{ source: 'payslips', amount: '1000.50' }, { source: 'journal', amount: '1000.50' }], heldBack: null,
  difference: '0.00', status: 'agrees', placeKind: 'run', placeCount: 0, places: [], ...extra,
});
const answer = (extra: Partial<TieOutAnswer> = {}): TieOutAnswer => ({ companyId: 'c1', month: '2026-11', hidden: false, status: 'agrees', openRuns: [], lines: [line()], ...extra });

const asked: string[] = [];
function open(body: unknown, status = 200, permissions = ['hrm.pay_reports.read']) {
  asked.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string) => { asked.push(url); return json(body, status); }));
  show('/payroll/tie-out', '/payroll/tie-out', <PayrollTieOutPage />, shell(permissions));
}
const row = async (name: RegExp) => { const cell = await screen.findByRole('rowheader', { name }); const found = cell.closest('tr'); if (!found) throw new Error('no row'); return within(found); };

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR_KRN_QAS_02 the monthly tie-out page', () => {
  it('asks for the month before this one and says that everything agrees, with the figures of each book', async () => {
    open(answer());
    expect(await screen.findByText('Everything agrees.')).toBeTruthy();
    const net = await row(/Net pay, in the journal/);
    expect(net.getByText('Payslips')).toBeTruthy();
    expect(net.getAllByText(/1,000\.50/)).toHaveLength(2);
    expect(net.getByText('Agrees')).toBeTruthy();
    const now = new Date();
    expect(asked[0]).toMatch(new RegExp(`companyId=[0-9a-f-]+&month=${new Date(Date.UTC(now.getFullYear(), now.getMonth() - 1, 15)).toISOString().slice(0, 7)}$`));
    expect(screen.queryByRole('list')).toBeNull();
    expect(screen.queryByRole('button', { name: /export/i })).toBeNull(); // needs its own permission
  });

  it('names the line that differs, the gap to the last place and where to look, and tells work still to do from a mistake', async () => {
    open(answer({ status: 'differs', openRuns: [{ id: 'r9', runNo: 'PR-09', kind: 'bonus', status: 'calculated' }], lines: [
      line({ code: 'component', key: 'TAX', nameI18n: { en: 'Income tax' }, figures: [{ source: 'payslips', amount: '500.00' }, { source: 'journal', amount: '500.0001' }], difference: '0.0001', status: 'differs', placeCount: 60,
        places: [{ label: 'PR-01', difference: '0.0001', unfinished: false }] }),
      line({ code: 'net_paid', placeKind: 'employee', heldBack: '70000.00', difference: '100.00', status: 'not_finished', placeCount: 1, places: [{ label: 'EMP-7', difference: '100.00', unfinished: true }] }),
      line({ code: 'leave_taken', key: 'AL', nameI18n: { en: 'Annual leave' }, currencyCode: null, unit: 'days', placeKind: 'employee', figures: [{ source: 'leave_requests', amount: '2.50' }, { source: 'leave_ledger', amount: '2.50' }] }),
    ] }));
    expect(await screen.findByText(/Something does not agree/)).toBeTruthy();
    expect(screen.getByText(/still being worked on: PR-09/)).toBeTruthy();
    const tax = await row(/Income tax/);
    expect(tax.getByText('Differs')).toBeTruthy();
    expect(within(tax.getByRole('list', { name: 'Payroll runs to look at' })).getByText('PR-01')).toBeTruthy();
    expect(tax.getByText('and 59 more')).toBeTruthy();
    const paid = await row(/Net pay, paid out/);
    expect(paid.getByText('Not finished')).toBeTruthy();
    expect(paid.getByText('Held back')).toBeTruthy();
    expect(paid.getByText('EMP-7')).toBeTruthy();
    expect((await row(/Leave taken: Annual leave/)).getAllByText(/2\.5.* days/)).toHaveLength(2);
  });

  it('shows no figure to somebody who may not see every payslip, and says so', async () => {
    open(answer({ hidden: true, status: null, lines: [] }));
    expect(await screen.findByText('No figures for you here')).toBeTruthy();
    expect(screen.queryByRole('table')).toBeNull();
  });

  it('has a state for an empty month, a refusal and a failure that can be tried again', async () => {
    open(answer({ status: 'nothing', lines: [] }));
    expect(await screen.findByText('Nothing to compare')).toBeTruthy();
    cleanup();
    open({ title: 'errors.access.forbidden' }, 403);
    expect(await screen.findByText('You may not see payroll reports.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Try again' })).toBeNull();
    cleanup();
    open({ title: 'errors.unexpected' }, 500);
    expect(await screen.findByText('The tie-out could not be loaded.')).toBeTruthy();
    const before = asked.length;
    await userEvent.setup().click(screen.getByRole('button', { name: /again|retry/i }));
    expect(asked.length).toBeGreaterThan(before);
  });
});
