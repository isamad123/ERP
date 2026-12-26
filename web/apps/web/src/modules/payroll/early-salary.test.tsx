// The early salary screens (slice S1.82b; CR-201, FR-HRM-PAY-07, -13, -15, -28, GHR-06, FR-XM-32): the start dialog's terms and what is sent, the early run's people with exact money, hidden
// amounts, left-out count, denied and error states, the actions an early run does not have, what the month-end run takes off, the marked slip and the texts in both languages.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/payruns.en.json';
import ur from '@erp/i18n/messages/payruns.ur.json';
import { json, sent, serve, shell, show } from '../hrm/leave-test-kit';
import { decimalTyped } from './payroll-early-start';
import MyPayslipsPage from './my-payslips';
import RunsScreen from './runs';

const RUN = (o: Record<string, unknown> = {}) => ({
  id: 'r1', runNo: 'PR-E-1', companyId: 'c', payGroupId: 'g1', payPeriodId: 'p1', kind: 'early_salary', currencyCode: 'PKR', status: 'calculated', employeeCount: 2, rowVersion: 5,
  snapshotTakenAt: null, stageLog: [{ stage: 'created', leftOut: 3, chosenBy: 'unit' }], totalNet: 75000.5, employees: { calculated: 2 }, ...o,
});
const RELEASE = {
  id: 'x1', employmentId: 'e1', employeeNo: 'E-1', resultId: 'res1', status: 'reserved', releaseDate: '2026-12-17', provisional: true, sharePercent: 75, capAmount: null,
  projectedGross: 120000, projectedDeductions: 20000, projectedNet: 100000.5, provisionalTax: 9000, provisionalContributions: 1000, amount: 75000.38, balance: null,
};
const problem = (status: number, title: string, extra: Record<string, unknown> = {}) => new Response(JSON.stringify({ title, status, ...extra }), { status, headers: { 'Content-Type': 'application/problem+json' } });
const HR = ['hrm.pay_runs.read', 'hrm.pay.run', 'hrm.pay.results.read', 'hrm.pay.run.reopen', 'hrm.pay.hold.manage'];

type Handler = (method: string, url: string, body: unknown) => Response | undefined;
function api(over: Record<string, unknown> = {}, handler?: Handler) {
  serve((method, url, body) => {
    const custom = handler?.(method, url, body);
    if (custom) return custom;
    if (url.endsWith('/summary')) return json(RUN(over));
    if (url.includes('/saved-views')) return json([]);
    if (url.includes('/early-releases')) return json({ total: 1, items: [RELEASE] });
    if (url.includes('/flags')) return json({ counts: {}, blocking: 0, excluded: 0, items: [] });
    if (url.includes('/api/hrm/pay-groups')) return json({ items: [{ id: 'g1', companyId: 'c', code: 'MONTHLY', nameI18n: {}, frequency: 'monthly', isActive: true, earlyReleaseEnabled: true }] });
    if (url.includes('/api/hrm/pay-calendar')) return json({ items: [{ id: 'p1', periodNo: 12, status: 'open', startDate: '2026-12-01', endDate: '2026-12-31' }], more: false });
    return json({ items: [] });
  });
}
const openRun = async (over: Record<string, unknown> = {}, permissions = HR, handler?: Handler) => {
  api(over, handler);
  show(<RunsScreen />, shell(permissions), '/r1');
  await screen.findByRole('heading', { name: /Run PR-E-1/ });
};

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-PAY-15 the terms of an early salary run', () => {
  it('reads a typed decimal exactly, with Urdu digits, and refuses anything that is not a positive number', () => {
    expect(decimalTyped(' 75.5 ')).toBe('75.5');
    expect(decimalTyped('۷۵٫۲۵')).toBe('75.25');
    expect(decimalTyped('٥٠')).toBe('50');
    for (const bad of ['', '0', '0.00', '-1', '1,000', '1e3', 'abc']) expect(decimalTyped(bad)).toBeNull();
  });

  it('has nothing preselected, waits for every term and sends the share as the exact decimal typed', async () => {
    api({}, (method, url) => {
      if (url.includes('/saved-views')) return json([]);
      if (url.includes('/pay-components')) return json({ items: [{ id: 'c1', code: 'EARLY', kind: 'earning' }, { id: 'c2', code: 'EARLYBACK', kind: 'deduction' }] });
      if (url.includes('/org/org-units') || url.includes('/api/org/')) return json({ items: [{ id: 'u1', code: 'OPS', nameI18n: { en: 'Operations' } }] });
      if (method === 'POST' && url.endsWith('/api/hrm/pay-runs')) return json({ id: 'r9', runNo: 'PR-9', members: 4 }, 201);
      return undefined;
    });
    const user = userEvent.setup();
    show(<RunsScreen />, shell(HR), '/');
    await user.click(await screen.findByRole('button', { name: /^New/ }));
    const dialog = await screen.findByRole('dialog');
    const pick = async (field: RegExp, option: RegExp | string) => {
      await user.click(within(dialog).getByRole('button', { name: field }));
      await user.click(await screen.findByRole('option', { name: option }));
    };
    await pick(/Kind/, 'Early salary release');
    await pick(/Pay group/, 'MONTHLY');
    const start = () => within(dialog).getByRole('button', { name: 'Start run' }) as HTMLButtonElement;
    const share = within(dialog).getByRole('textbox', { name: /Share in percent/ }) as HTMLInputElement;
    expect(share.value).toBe('');
    expect(start().disabled).toBe(true);
    await pick(/Pay period/, /12 ·/);
    const date = within(dialog).getByRole('group', { name: /Release date/ });
    const [first, second, third] = within(date).getAllByRole('spinbutton');
    for (const [part, keys] of [[first, '12'], [second, '17'], [third, '2026']] as const) { await user.click(part!); await user.keyboard(keys); }
    await user.type(share, '75.25');
    await pick(/Component that carries the payment/, 'EARLY');
    await pick(/takes it off/, 'EARLYBACK');
    await pick(/Who is paid/, 'Units, with their sub-units');
    await user.click(await within(dialog).findByRole('checkbox', { name: 'Operations' }));
    expect(start().disabled).toBe(true); // no reason yet
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Eid');
    await user.click(start());
    await vi.waitFor(() => expect(sent.some((r) => r.method === 'POST')).toBe(true));
    expect(sent.find((r) => r.method === 'POST')!.body).toEqual({
      payGroupId: 'g1', payPeriodId: 'p1', kind: 'early_salary',
      earlySalary: { releaseDate: '2026-12-17', reason: 'Eid', paymentComponentId: 'c1', recoveryComponentId: 'c2', sharePercent: '75.25', unitIds: ['u1'] },
    });
  });
});

describe('FR-HRM-PAY-15 a refused start (R-2520)', () => {
  it('says why directly above the actions, after the last term', async () => {
    api({}, (method, url) => {
      if (url.includes('/saved-views')) return json([]);
      return method === 'POST' && url.endsWith('/api/hrm/pay-runs') ? problem(409, 'errors.hrm.pay.early.already_paid') : undefined;
    });
    const user = userEvent.setup();
    show(<RunsScreen />, shell(HR), '/');
    await user.click(await screen.findByRole('button', { name: /^New/ }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: /Pay group/ }));
    await user.click(await screen.findByRole('option', { name: 'MONTHLY' }));
    await user.click(within(dialog).getByRole('button', { name: /Pay period/ }));
    await user.click(await screen.findByRole('option', { name: /12 ·/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Start run' }));
    const banner = await within(dialog).findByRole('alert');
    expect(within(dialog).getByRole('button', { name: /Pay period/ }).compareDocumentPosition(banner) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });
});

describe('FR-HRM-PAY-15 the people of an early run', () => {
  it('shows each person with exact money, the share, the provisional figures and how many were left out', async () => {
    await openRun();
    const table = await screen.findByRole('table', { name: 'Early payments of the run' });
    expect(within(table).getByText('E-1')).toBeTruthy();
    expect(within(table).getByText('75%')).toBeTruthy();
    expect(within(table).getByText(/75,000\.38/)).toBeTruthy();
    expect(within(table).getByText(/100,000\.50/)).toBeTruthy();
    expect(screen.getByText(/3 matched people were left out/)).toBeTruthy();
    expect(screen.getByText(/does not lock attendance/)).toBeTruthy();
  });

  it('GHR-06 says amounts are hidden and shows none when the server left them out', async () => {
    const money = ['sharePercent', 'capAmount', 'projectedGross', 'projectedDeductions', 'projectedNet', 'provisionalTax', 'provisionalContributions', 'amount', 'balance'];
    const bare = Object.fromEntries(Object.entries(RELEASE).filter(([k]) => !money.includes(k)));
    await openRun({ totalNet: undefined }, HR, (_m, url) => (url.includes('/early-releases') ? json({ total: 1, items: [bare] }) : undefined));
    const table = await screen.findByRole('table', { name: 'Early payments of the run' });
    expect(screen.getAllByText(/not the amounts/).length).toBeGreaterThan(0);
    expect(within(table).queryByText(/75,000/)).toBeNull();
  });

  it('says who may not read the results, and offers to try again after an error', async () => {
    await openRun({}, ['hrm.pay_runs.read']);
    expect(await screen.findByText('You do not have access to the results of this run.')).toBeTruthy();
    cleanup();
    await openRun({}, HR, (_m, url) => (url.includes('/early-releases') ? problem(500, 'errors.general') : undefined));
    expect(await screen.findByText('The early payments could not be loaded.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Try again' })).toBeTruthy();
  });

  it('FR-XM-05 a locked early run offers no reopen', async () => {
    await openRun({ status: 'locked' });
    await screen.findByRole('table', { name: 'Early payments of the run' });
    expect(screen.queryByRole('button', { name: /Reopen/ })).toBeNull();
    cleanup();
    await openRun({ status: 'locked', kind: 'regular' });
    expect(screen.getByRole('button', { name: /Reopen/ })).toBeTruthy();
  });
});

describe('FR-XM-05 reversing an early payment (R-2521)', () => {
  it('promises no correction run and speaks of no hold', async () => {
    const user = userEvent.setup();
    await openRun({ status: 'locked' }, [...HR, 'hrm.pay.result.reverse'], (_m, url) => (url.includes('/results') ? json({ items: [{ id: 'res1', employmentId: 'e1', employeeNo: 'E-1', net: 75000.38 }] })
      : url.includes('reversal') ? json({ items: [{ id: 'v1', resultId: 'res2', employeeNo: 'E-2', reason: 'wrong', reversedAt: '2026-12-18T05:00:00Z', correctedBy: null }] }) : undefined));
    await user.click(screen.getByRole('tab', { name: 'Reversed results' }));
    expect(await screen.findByText(/reversed before it is paid/)).toBeTruthy();
    expect(screen.queryByText(/Not corrected yet/)).toBeNull();
    await user.click(screen.getByRole('button', { name: /E-1/ }));
    expect(within(screen.getByRole('dialog')).getByText(/No correction run pays it again/)).toBeTruthy();
  });
});

describe('FR-HRM-PAY-13 what the month-end run takes off', () => {
  it('shows the total and each person’s amount already paid early in the variance', async () => {
    const variance = {
      currencyCode: 'PKR', compareTo: { runNo: 'PR-11' }, totals: { net: 25000, previousNet: 100000, difference: -75000, percent: -75, alreadyPaid: 75000.38 }, total: 1,
      employees: [{ employmentId: 'e1', employeeNo: 'E-1', resultId: null, net: 25000, previousNet: 25000, difference: 0, percent: 0, alreadyPaid: 75000.38, causes: [], components: [] }],
    };
    const user = userEvent.setup();
    await openRun({ kind: 'regular' }, HR, (_m, url) => (url.includes('/variance') ? json(variance) : undefined));
    await user.click(screen.getByRole('tab', { name: /Variance/ }));
    expect(await screen.findByText(/taken off in this run, for the people you may see: .*75,000\.38/)).toBeTruthy();
    expect(screen.getByRole('columnheader', { name: 'Already paid early' })).toBeTruthy();
  });
});

describe('FR-HRM-PAY-13 the month with nothing to compare with (R-2302)', () => {
  it('lists per person what was already paid early', async () => {
    const variance = { currencyCode: 'PKR', compareTo: null, total: 0, employees: [], earlyPaid: { total: 1, alreadyPaid: 54000, employees: [{ employmentId: 'e1', employeeNo: 'E-1', resultId: 'x', alreadyPaid: 54000 }] } };
    const user = userEvent.setup();
    await openRun({ kind: 'regular' }, HR, (_m, url) => (url.includes('/variance') ? json(variance) : undefined));
    await user.click(screen.getByRole('tab', { name: /Variance/ }));
    const table = await screen.findByRole('table', { name: 'Already paid early' });
    expect(within(table).getByText('E-1')).toBeTruthy();
    expect(within(table).getByText(/54,000\.00/)).toBeTruthy();
  });
});

describe('FR-HRM-PAY-28 the early slip', () => {
  it('marks an early payslip as provisional and names its download apart from the month’s slip', async () => {
    const slip = { id: 's1', employmentId: 'e', version: 1, runNo: 'PR-E-1', taxYear: 2027, periodNo: 6, startDate: '2026-12-01', endDate: '2026-12-31', paymentDate: '2026-12-17', currencyCode: 'PKR', generatedAt: '', readAt: null, net: 75000.38 };
    serve((_m, url) => (url.includes('/payslip-password') ? json({ hasEmployment: true, rule: 'id_digits_birth_year', isSet: false, protectorAvailable: false, minLength: 8, maxLength: 20 })
      : json({ items: [{ ...slip, provisional: true }, { ...slip, id: 's2', paymentDate: '2026-12-31' }] })));
    show(<MyPayslipsPage />, shell(['hrm.pay.payslip.read']), '/');
    expect(await screen.findAllByText('Early payment, provisional')).toHaveLength(2);
    const names = screen.getAllByRole('button', { name: /Download/ }).map((b) => b.getAttribute('aria-label'));
    expect(new Set(names).size).toBe(2);
  });
});

describe('FR-KRN-LOC-01 early salary texts', () => {
  it('has every English key in Urdu', () => {
    const keys = (m: object) => Object.keys(m).filter((k) => k.startsWith('early.')).sort();
    expect(keys(ur)).toEqual(keys(en));
  });
});
