// The payroll run screens (slice S1.38c; FR-HRM-PAY-10 to PAY-15, PAY-33, GHR-06, FR-XM-32): stage bar, actions per stage and permission, flags with resolve, variance with the
// trace, review, lock refusals, the reopen and close dialogs (paid and posted stay honest, R-337), failed lanes, hidden amounts, and the texts in both languages.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/payruns.en.json';
import ur from '@erp/i18n/messages/payruns.ur.json';
import { json, sent, serve, shell, show } from '../hrm/leave-test-kit';
import RunsScreen from './runs';

const RUN = (o: Record<string, unknown> = {}) => ({
  id: 'r1', runNo: 'PR-2026-11-001', companyId: 'c', payGroupId: 'g1', payPeriodId: 'p1', kind: 'regular', currencyCode: 'PKR', status: 'validated', employeeCount: 3, rowVersion: 5,
  snapshotTakenAt: '2026-11-30T05:00:00Z', stageLog: [{ stage: 'created', at: '2026-11-30T04:00:00Z' }, { stage: 'calculated', at: '2026-11-30T05:00:00Z' }],
  totalGross: 300000.5, totalNet: 250000, totalEmployer: 20000, employees: { calculated: 3 }, ...o,
});
const FLAGS = {
  runId: 'r1', runNo: 'PR-2026-11-001', status: 'calculated', counts: { negative_net: { raised: 1, accepted: 0 }, no_attendance: { raised: 1, accepted: 0 }, missing_bank: { raised: 0, accepted: 0 } }, blocking: 1, excluded: 0, total: 2,
  items: [
    { employmentId: 'e1', employeeNo: 'E-1', status: 'calculated', flags: ['negative_net'], open: ['negative_net'], accepted: [], blocking: true, excludedAs: null },
    { employmentId: 'e2', employeeNo: 'E-2', status: 'calculated', flags: ['no_attendance'], open: ['no_attendance'], accepted: [], blocking: false, excludedAs: null },
  ],
};
const VARIANCE = {
  runId: 'r1', runNo: 'PR-2026-11-001', status: 'validated', currencyCode: 'PKR', compareTo: { id: 'r0', runNo: 'PR-2026-10-001', payPeriodId: 'p0', status: 'locked' },
  totals: { net: 250000, previousNet: 240000, difference: 10000, percent: 4.2, gross: 300000, previousGross: 290000 }, total: 1, changed: 1,
  employees: [{ employmentId: 'e3', employeeNo: 'E-3', resultId: 'x3', previousResultId: 'x0', trace: '/t', previousTrace: '/t0', gross: 100000, previousGross: 90000, net: 90000, previousNet: 80000, difference: 10000, percent: 12.5, causes: ['revision'], components: [] }],
};
const TRACE = { resultId: 'x3', payRunId: 'r1', employmentId: 'e3', engineVersion: 'S1.35a.1', traceHash: 'abcdef0123456789abcdef', trace: { steps: [{ component: 'BASIC', step: 'fixed', text: 'Fixed amount 90000' }] } };
const problem = (status: number, title: string, extra: Record<string, unknown> = {}) => new Response(JSON.stringify({ title, status, ...extra }), { status, headers: { 'Content-Type': 'application/problem+json' } });

function run(over: Record<string, unknown> = {}, handler?: (method: string, url: string, body: unknown) => Response | undefined) {
  serve((method, url, body) => {
    const custom = handler?.(method, url, body);
    if (custom) return custom;
    if (url.endsWith('/summary')) return json(RUN(over));
    if (url.includes('/flags') && method === 'GET') return json(FLAGS);
    if (url.includes('/variance')) return json(VARIANCE);
    if (url.includes('/trace')) return json(TRACE);
    if (url.endsWith('/review') && method === 'GET') return problem(409, 'errors.hrm.pay.run.not_reviewed');
    if (url.includes('/api/hrm/pay-groups')) return json({ items: [{ id: 'g1', code: 'MONTHLY', nameI18n: {}, frequency: 'monthly', isActive: true }] });
    if (url.includes('/api/hrm/pay-calendar')) return json({ items: [{ id: 'p1', periodNo: 11, status: 'open' }], more: false });
    return json({});
  });
}
const HR = ['hrm.pay_runs.read', 'hrm.pay.run', 'hrm.pay.trace.read', 'hrm.pay.flags.accept', 'hrm.pay.run.reopen', 'hrm.pay.run.close'];
const open = async (status = 'validated', over: Record<string, unknown> = {}, permissions = HR, handler?: Parameters<typeof run>[1]) => {
  run({ status, ...over }, handler);
  show(<RunsScreen />, shell(permissions), '/r1');
  await screen.findByRole('heading', { name: /Run PR-2026-11-001/ });
};
const button = (name: RegExp | string) => screen.getByRole('button', { name });

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('S1.86b FR-HRM-PAY-10 FR-XM-26 R-2420 a calculation while the attendance is not finished', () => {
  const refuse = (path: string) => (method: string, url: string, body: unknown) => {
    if (method !== 'POST' || !url.endsWith(path)) return undefined;
    return (body as { acceptOpenItems?: boolean }).acceptOpenItems ? json({ id: 'r1' }, 202)
      : problem(409, 'errors.hrm.attendance.lock.open_items', { lock: { outcome: 'Refused', unprocessedDays: 1240, openExceptions: 3, waitingRequests: 4 } });
  };

  it('names both numbers, asks for the reason and calculates with it; nothing is accepted without one', async () => {
    await open('created', {}, HR, refuse('/calculate'));
    await userEvent.click(button('Calculate'));
    const dialog = await screen.findByRole('dialog', { name: 'The attendance of this period is not finished' });
    expect(within(dialog).getByText('Employee days not processed: 1,240')).toBeTruthy();
    expect(within(dialog).getByText('Open attendance exceptions: 3')).toBeTruthy();
    expect(within(dialog).getByText('Requests waiting for a decision: 4')).toBeTruthy(); // G6 (FR-HRM-ATT-17)
    expect(screen.queryByText(/unprocessedDays|openExceptions/)).toBeNull();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Accept and calculate' }));
    expect(within(dialog).getByText('Give the reason.')).toBeTruthy();
    expect(sent.filter((x) => x.url.endsWith('/calculate'))).toHaveLength(1);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), ' First month, no clock yet ');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Accept and calculate' }));
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(sent.filter((x) => x.url.endsWith('/calculate')).map((x) => x.body)).toEqual([{}, { acceptOpenItems: true, reason: 'First month, no clock yet' }]);
  });

  it('a recalculation asks the same and keeps the choice of fresh data; cancelling sends nothing', async () => {
    await open('calculated', {}, HR, refuse('/recalculate'));
    await userEvent.click(screen.getByRole('checkbox', { name: 'Recalculate with fresh data' }));
    await userEvent.click(button('Recalculate with fresh data'));
    let dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    expect(sent.filter((x) => x.url.endsWith('/recalculate'))).toHaveLength(1);
    await userEvent.click(button('Recalculate with fresh data'));
    dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Checked by HR');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Accept and calculate' }));
    await vi.waitFor(() => expect(sent.filter((x) => x.url.endsWith('/recalculate')).at(-1)?.body).toEqual({ freshSnapshot: true, acceptOpenItems: true, reason: 'Checked by HR' }));
  });
});

describe('FR-HRM-PAY-10 the run page and its stage bar', () => {
  it('shows the stage bar with the current stage marked in words, the totals in exact money and the counts', async () => {
    await open('validated');
    const bar = screen.getByRole('navigation', { name: 'Stages of the run' });
    expect(within(bar).getByText(/Validated \(now\)/)).toBeTruthy();
    expect(within(bar).getAllByRole('listitem')).toHaveLength(8);
    expect(screen.getByText(/300,000\.50/)).toBeTruthy();
    expect(screen.getByText('3 in the run')).toBeTruthy();
  });

  it('S1.87 FR-HRM-PAY-10 R-2427 a calculated run that pays nobody says why; one with people, or not calculated yet, does not', async () => {
    const nobody = /Nobody is in this run/;
    await open('calculated', { employeeCount: 0 });
    expect(await screen.findByText(nobody)).toBeTruthy();
    cleanup();
    await open('calculated', { employeeCount: 3 });
    expect(screen.queryByText(nobody)).toBeNull();
    cleanup();
    await open('created', { employeeCount: 0 });
    expect(screen.queryByText(nobody)).toBeNull();
  });

  it('GHR-06 says amounts are hidden, and shows none, when the server left them out', async () => {
    await open('validated', { totalGross: undefined, totalNet: undefined, totalEmployer: undefined });
    expect(screen.getByText(/You may see the counts and stages of this run, not the amounts/)).toBeTruthy();
    expect(screen.queryByText(/300,000/)).toBeNull();
  });

  it('shows the state and the actions for the stage: calculated validates, validated sends for approval, approved locks; a read-only person has no buttons', async () => {
    await open('calculated');
    expect(button('Validate')).toBeTruthy();
    cleanup();
    await open('approved');
    expect(button('Lock the run')).toBeTruthy();
    cleanup();
    await open('approved', {}, ['hrm.pay_runs.read']);
    expect(screen.queryByRole('button', { name: 'Lock the run' })).toBeNull();
  });

  it('FR-XM-32 in review shows no decision button here, only the way to the approvals', async () => {
    await open('in_review');
    expect(screen.getByText(/The decision is made on the approvals screen, never here/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Approve/ })).toBeNull();
    expect(screen.getByRole('link', { name: 'Open the approvals' })).toBeTruthy();
  });

  it('R-324 says when calculation lanes failed', async () => {
    await open('created', { calculation: { requestId: 'q', stage: 'calculating', running: false, employees: 10, calculated: 4, incomplete: 0, waiting: 6, percent: 40, lanes: [{ jobRunId: 'j1', status: 'failed', error: 'errors.hrm.pay.run.calculating' }, { jobRunId: 'j2', status: 'succeeded' }] } });
    expect(screen.getByText(/1 calculation lanes failed/)).toBeTruthy();
    expect(screen.getByText(/4 of 10 employees done/)).toBeTruthy();
  });

  it('shows the permission-denied state when the run cannot be read', async () => {
    serve(() => problem(403, 'errors.access.denied'));
    show(<RunsScreen />, shell(HR), '/r1');
    expect(await screen.findByText('You do not have access to this run.', )).toBeTruthy();
  });
});

describe('FR-HRM-PAY-11 flags and their resolution', () => {
  it('lists each flag as blocking or warning and excludes an employee with a reason', async () => {
    await open('calculated');
    const table = await screen.findByRole('region', { name: 'Employees with flags' });
    expect(within(table).getByText(/Negative net pay · blocking/)).toBeTruthy();
    expect(within(table).getByText(/No attendance · warning/)).toBeTruthy();
    expect(within(table).queryByRole('button', { name: 'Accept: E-1' })).toBeNull(); // a blocking flag cannot be accepted
    await userEvent.click(within(table).getByRole('button', { name: 'Exclude: E-1' }));
    const confirm = button('Confirm');
    expect((confirm as HTMLButtonElement).disabled).toBe(true); // a reason is required
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'On long leave');
    await userEvent.click(button('Confirm'));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/flags/resolve'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/flags/resolve'))!.body).toMatchObject({ action: 'exclude', employmentIds: ['e1'], reason: 'On long leave' });
  });

  it('R-3539 names the claims that wait for this month although the person is left out, says per kind what can be done, counts what the reader may not see, and shows nothing when there are none', async () => {
    const left = { source: 'benefit_claim', claimNo: 'BEN-1A2B3C4D', employeeNo: 'E-9' };
    const flags = (claimsLeftOut: unknown) => open('calculated', {}, HR, (method, url) => (url.includes('/flags') && method === 'GET' ? json({ ...FLAGS, claimsLeftOut }) : undefined));
    const [move, noMove] = [/A benefit claim can be moved/, /An expense claim can be paid another way/];
    await flags({ total: 4, items: [left, { ...left, source: 'expense_claim', claimNo: 'EXP-7' }] });
    expect(await screen.findByText('Claims this run does not pay')).toBeTruthy();
    expect(screen.getByText('Benefit claim BEN-1A2B3C4D, employee E-9')).toBeTruthy();
    expect(screen.getByText('Expense claim EXP-7, employee E-9')).toBeTruthy();
    expect([screen.queryByText(move), screen.queryByText(noMove)].every(Boolean)).toBe(true);
    expect(screen.getByText('2 more claims wait that are not shown to you here.')).toBeTruthy();
    cleanup();
    await flags({ total: 1, items: [{ ...left, source: 'expense_claim', claimNo: 'EXP-7' }] }); // moving is named only for a claim that can be moved
    expect(await screen.findByText(noMove)).toBeTruthy();
    expect([screen.queryByText(move), screen.queryByText(/not shown to you/)]).toEqual([null, null]);
    cleanup();
    await flags({ total: 1, items: [] });
    expect(await screen.findByText('1 more claim waits that is not shown to you here.')).toBeTruthy();
    cleanup();
    await flags({ total: 0, items: [] });
    await screen.findByRole('region', { name: 'Employees with flags' });
    expect(screen.queryByText('Claims this run does not pay')).toBeNull();
  });

  it('S1.87 R-2547 names the month payroll locked without the employee and what to do; the warning can be accepted', async () => {
    const item = { ...FLAGS.items[1]!, employeeNo: 'E-7', flags: ['locked_month_unpaid'], open: ['locked_month_unpaid'], lockedMonths: [{ start: '2026-10-01', end: '2026-10-31' }] };
    await open('calculated', {}, HR, (m, url) => (url.includes('/flags') && m === 'GET' ? json({ ...FLAGS, counts: {}, items: [item] }) : undefined));
    const row = (await screen.findByText('E-7')).closest('tr')!;
    expect(within(row).getByText(/Not paid for a locked month/)).toBeTruthy();
    expect(within(row).getByText(/2026 – .*2026 was locked without this employee/)).toBeTruthy();
    expect(within(row).getByRole('button', { name: /Accept/ })).toBeTruthy();
  });

  it('G6 FR-HRM-PAY-07 FR-HRM-PAY-02 names the pay part nobody spoke about, and people in no pay group, whom somebody accepts with a reason', async () => {
    const item = { ...FLAGS.items[1]!, employeeNo: 'E-8', flags: ['tax_word_missing', 'monthly_amount_undivided'], open: ['tax_word_missing', 'monthly_amount_undivided'], taxWordParts: ['HOUSE'] };
    const outside = { total: 2, items: [{ employmentId: 'o1', employeeNo: 'E-20', hasSalary: true }, { employmentId: 'o2', employeeNo: 'E-21', hasSalary: false }] };
    await open('calculated', {}, HR, (m, url) => (url.includes('/flags') && m === 'GET' ? json({ ...FLAGS, counts: {}, items: [item], outside }) : undefined));
    const row = (await screen.findByText('E-8')).closest('tr')!;
    expect(within(row).getByText(/A pay part is left out of the tax and nobody said so · warning/)).toBeTruthy();
    expect(within(row).getByText(/A whole month's contribution .* · blocking/)).toBeTruthy();
    expect(within(row).getByText(/Not counted for tax: HOUSE\./)).toBeTruthy();
    const people = screen.getByRole('region', { name: 'In no pay group' });
    expect(within(people).getByText(/2 employees of this company are in no pay group/)).toBeTruthy();
    expect(within(people).getAllByText('has a salary')).toHaveLength(1);
    await userEvent.click(within(people).getByRole('button', { name: 'Accept: E-21' }));
    expect(screen.getByText(/The person stays unpaid/)).toBeTruthy();
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'A partner');
    await userEvent.click(button('Confirm'));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/flags/resolve'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/flags/resolve'))!.body).toEqual({ action: 'accept', flag: 'not_in_pay_group', employmentIds: ['o2'], reason: 'A partner' });
    cleanup();
    await open('calculated', {}, ['hrm.pay_runs.read', 'hrm.pay.run'], (m, url) => (url.includes('/flags') && m === 'GET' ? json({ ...FLAGS, items: [], outside }) : undefined));
    expect(within(await screen.findByRole('region', { name: 'In no pay group' })).queryByRole('button')).toBeNull();
  });

  it('accepts a warning with its flag and reason, only with the accept permission', async () => {
    await open('calculated');
    const table = await screen.findByRole('region', { name: 'Employees with flags' });
    await userEvent.click(within(table).getByRole('button', { name: 'Accept: E-2' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'Works off site');
    await userEvent.click(button('Confirm'));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/flags/resolve'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/flags/resolve'))!.body).toMatchObject({ action: 'accept', flag: 'no_attendance', employmentIds: ['e2'] });
    cleanup();
    await open('calculated', {}, ['hrm.pay_runs.read', 'hrm.pay.run']);
    const again = await screen.findByRole('region', { name: 'Employees with flags' });
    expect(within(again).queryByRole('button', { name: /Accept/ })).toBeNull();
  });

  it('S1.54b G1: the absent-day deduction waits for an approval with its own permission, sent as accept of that flag; the override permission alone does not approve it', async () => {
    const ABSENT = {
      ...FLAGS, counts: { absent_deduction: { raised: 1, accepted: 0 }, deduction_above_limit: { raised: 1, accepted: 0 } },
      items: [{ employmentId: 'e4', employeeNo: 'E-4', status: 'calculated', flags: ['absent_deduction', 'deduction_above_limit'], open: ['absent_deduction', 'deduction_above_limit'], accepted: [], approved: [], blocking: true, excludedAs: null }],
    };
    const withAbsent = (m: string, url: string) => (url.includes('/flags') && m === 'GET' ? json(ABSENT) : undefined);
    await open('calculated', {}, [...HR, 'hrm.pay.absent_deduction.approve'], withAbsent);
    const table = await screen.findByRole('region', { name: 'Employees with flags' });
    expect(within(table).getByText(/Unpaid absent days: deduction to approve · approval needed/)).toBeTruthy();
    expect(within(table).getByText(/Deductions above the limit · warning/)).toBeTruthy();
    await userEvent.click(within(table).getByRole('button', { name: 'Approve: E-4' }));
    expect(screen.getByText(/Nothing is deducted until a payroll officer approves it/)).toBeTruthy();
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'Checked against the muster roll');
    await userEvent.click(button('Confirm'));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/flags/resolve'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/flags/resolve'))!.body).toMatchObject({ action: 'accept', flag: 'absent_deduction', employmentIds: ['e4'] });
    cleanup();
    await open('calculated', {}, HR, withAbsent);
    const again = await screen.findByRole('region', { name: 'Employees with flags' });
    expect(within(again).queryByRole('button', { name: 'Approve: E-4' })).toBeNull();
    expect(within(again).getByRole('button', { name: 'Accept: E-4' })).toBeTruthy(); // the warning only
  });

  it('validate that finds blocking flags says so instead of "passed"', async () => {
    await open('calculated', {}, HR, (m, url) => (m === 'POST' && url.endsWith('/validate') ? json({ id: 'r1', status: 'calculated', passed: false, employees: 3, blocking: 1, warningsOpen: 1, accepted: 0, flags: {} }) : undefined));
    await userEvent.click(button('Validate'));
    expect(await screen.findByText(/found 1 employees with a blocking flag/)).toBeTruthy();
  });
});

describe('FR-HRM-PAY-12 the variance report', () => {
  it('shows the change with its cause and opens the working (trace) of the employee', async () => {
    await open('validated');
    await userEvent.click(screen.getByRole('tab', { name: 'Variance' }));
    const table = await screen.findByRole('region', { name: 'Employees whose pay changed' });
    expect(within(table).getByText('Salary revision')).toBeTruthy();
    expect(within(table).getByText(/90,000/)).toBeTruthy();
    await userEvent.click(within(table).getByRole('button', { name: 'Open the working of E-3' }));
    expect(await screen.findByText(/Fixed amount 90000/)).toBeTruthy();
    expect(screen.getByText(/Calculation engine S1.35a.1/)).toBeTruthy();
  });

  it('says so when the person may not see the results', async () => {
    await open('validated', {}, HR, (_m, url) => (url.includes('/variance') ? problem(403, 'errors.access.denied') : undefined));
    await userEvent.click(screen.getByRole('tab', { name: 'Variance' }));
    expect(await screen.findByText('You may not see the pay results of this run.', )).toBeTruthy();
  });
});

describe('FR-HRM-PAY-10 PAY-30 lock, FR-HRM-PAY-14 reopen, close', () => {
  it('a lock refused for no go-live says so and links to the readiness checklist', async () => {
    await open('approved', {}, HR, (m, url) => (m === 'POST' && url.endsWith('/lock') ? problem(409, 'errors.hrm.pay.run.not_live', { module: 'hrm', action: 'payroll_finalization' }) : undefined));
    await userEvent.click(button('Lock the run'));
    expect(await screen.findByText(/Payroll has not gone live for this company yet/)).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Open the readiness checklist' }).getAttribute('href')).toBe('/setup');
  });

  it('a lock that sends the run back says what to do next, with the counts', async () => {
    await open('approved', {}, HR, (m, url) => (m === 'POST' && url.endsWith('/lock') ? problem(409, 'errors.hrm.pay.run.inputs_since_calculation', { status: 'calculated', pendingInputs: 2 }) : undefined));
    await userEvent.click(button('Lock the run'));
    expect(await screen.findByText(/The run was not locked and is back at calculated/)).toBeTruthy();
    expect(screen.getByText('2 one-time inputs of this period are waiting.')).toBeTruthy();
    expect(screen.getByText(/Recalculate it with fresh data/)).toBeTruthy();
  });

  it('R-3612: a lock refused because an input waits says the run stays approved, names the people and leads to the inputs', async () => {
    await open('approved', {}, HR, (m, url) => (m === 'POST' && url.endsWith('/lock') ? problem(409, 'errors.hrm.pay.run.inputs_waiting', { status: 'approved', employees: 1, employeeNumbers: ['E-7'] }) : undefined));
    await userEvent.click(button('Lock the run'));
    expect(await screen.findByText(/The run was not locked and stays approved/)).toBeTruthy();
    expect(screen.getByText('1 employee concerned: E-7')).toBeTruthy();
    expect(screen.queryByText(/back at calculated/)).toBeNull();
    expect(screen.getByRole('link', { name: 'One-time pay inputs' }).getAttribute('href')).toBe('/payroll/inputs');
  });

  it('S1.83b: a lock refused because another run was locked since names the people and asks for fresh data', async () => {
    await open('approved', {}, HR, (m, url) => (m === 'POST' && url.endsWith('/lock')
      ? problem(409, 'errors.hrm.pay.run.year_to_date_changed', { status: 'calculated', yearToDateChanged: 2, employeeNumbers: ['E-1', 'E-2'] }) : undefined));
    await userEvent.click(button('Lock the run'));
    expect(await screen.findByText(/The run was not locked and is back at calculated/)).toBeTruthy();
    expect(screen.getByText('2 employees concerned: E-1, E-2')).toBeTruthy();
    expect(screen.getByText(/the year so far includes the other run/)).toBeTruthy();
  });

  it('the reopen request needs a reason and a 202 says it waits for a second payroll manager', async () => {
    await open('locked', {}, HR, (m, url) => (m === 'POST' && url.endsWith('/reopen') ? json({ id: 'r1', status: 'locked', requestId: 'q1' }, 202) : undefined));
    await userEvent.click(button('Reopen'));
    expect((button('Ask to reopen') as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'Wrong bonus');
    await userEvent.click(button('Ask to reopen'));
    expect(await screen.findByText(/waits for a second payroll manager/)).toBeTruthy();
    expect(sent.find((c) => c.url.endsWith('/reopen'))!.body).toEqual({ reason: 'Wrong bonus' });
  });

  it('a reopen after payment is refused in words, with the way out', async () => {
    await open('locked', {}, HR, (m, url) => (m === 'POST' && url.endsWith('/reopen') ? problem(409, 'errors.hrm.pay.run.reopen_after_payment') : undefined));
    await userEvent.click(button('Reopen'));
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'Mistake');
    await userEvent.click(button('Ask to reopen'));
    expect(await screen.findByText(/cannot be reopened: The run was paid, posted or sent to the bank/)).toBeTruthy();
    expect(screen.getByText(/Use an adjustment or an off-cycle run instead/)).toBeTruthy();
  });

  it('R-337 close tells the truth: not paid yet, and the server refusal with its facts', async () => {
    await open('locked', {}, HR, (m, url) => (m === 'POST' && url.endsWith('/close')
      ? problem(409, 'errors.hrm.pay.run.not_closable', { status: 'locked', paid: false, posted: false, journalRequired: true }) : undefined));
    await userEvent.click(button('Close the run'));
    expect(screen.getByText(/Marking a run paid comes with the payment screens/)).toBeTruthy();
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Close the run' }));
    expect(await screen.findByText(/The run was not closed: The run can be closed only when it is paid/)).toBeTruthy();
    expect(screen.getByText('Journal needed by this company')).toBeTruthy();
  });

  it('a closed run offers no lock, reopen or close', async () => {
    await open('closed');
    expect(screen.queryByRole('button', { name: /Lock the run|Reopen|Close the run/ })).toBeNull();
  });
});

describe('the run list', () => {
  it('starts a run from a pay group and an open period', async () => {
    serve((m, url) => {
      if (url.includes('/api/hrm/pay-groups')) return json({ items: [{ id: 'g1', code: 'MONTHLY', nameI18n: {}, frequency: 'monthly', isActive: true }] });
      if (url.includes('/api/hrm/pay-calendar')) return json({ items: [{ id: 'p1', periodNo: 11, startDate: '2026-11-01', endDate: '2026-11-30', status: 'open' }], more: false });
      if (m === 'POST' && url.endsWith('/api/hrm/pay-runs')) return json({ id: 'r9', runNo: 'PR-9' }, 201);
      if (url.includes('/api/cfg/saved-views')) return json([]);
      if (url.includes('/api/hrm/pay-runs')) return json({ items: [], next: null });
      return json({});
    });
    show(<RunsScreen />, shell(['hrm.pay_runs.read', 'hrm.pay.run']), '/');
    await userEvent.click(await screen.findByRole('button', { name: /^New/ }));
    await userEvent.click(await screen.findByRole('button', { name: /Pay group/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'MONTHLY' }));
    await userEvent.click(await screen.findByRole('button', { name: /Pay period/ }));
    await userEvent.click(await screen.findByRole('option', { name: /11 ·/ }));
    await userEvent.click(button('Start run'));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/pay-runs'))).toBe(true));
    expect(sent.find((c) => c.method === 'POST')!.body).toEqual({ payGroupId: 'g1', payPeriodId: 'p1' });
  });

  it('S1.87 FR-HRM-PAY-10 R-2428 the first payroll of a pay group can be started: a period that has not opened yet is offered, a closed one is not', async () => {
    let runs: Record<string, unknown>[] = [];
    const calendar = (statuses: string[]) => serve((_m, url) => {
      if (url.includes('/api/hrm/pay-groups')) return json({ items: [{ id: 'g1', code: 'MONTHLY', nameI18n: {}, frequency: 'monthly', isActive: true }] });
      if (url.includes('/api/hrm/pay-calendar')) return json({ items: statuses.map((status, i) => ({ id: `p${i}`, periodNo: i + 1, startDate: '2026-07-01', endDate: '2026-07-31', status })), more: false });
      if (url.includes('/api/cfg/saved-views')) return json([]);
      return json({ items: url.includes('/api/hrm/pay-runs') ? runs : [], next: null });
    });
    const start = async () => {
      show(<RunsScreen />, shell(['hrm.pay_runs.read', 'hrm.pay.run']), '/');
      await userEvent.click(await screen.findByRole('button', { name: /^New/ }));
      await userEvent.click(await screen.findByRole('button', { name: /Pay group/ }));
      await userEvent.click(await screen.findByRole('option', { name: 'MONTHLY' }));
    };
    calendar(['closed', 'processing', 'open', 'future']);
    await start();
    await userEvent.click(await screen.findByRole('button', { name: /Pay period/ }));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent!.slice(0, 1))).toEqual(['2', '3', '4']);
    cleanup();
    runs = [{ id: 'r1', kind: 'regular', status: 'locked', payPeriodId: 'p1' }, { id: 'r2', kind: 'regular', status: 'cancelled', payPeriodId: 'p2' }, { id: 'r3', kind: 'correction', status: 'locked', payPeriodId: 'p3' }];
    calendar(['closed', 'processing', 'open', 'future']);
    await start(); // review L1: a month that has its regular run is not offered for a second one, but for a correction
    await userEvent.click(await screen.findByRole('button', { name: /Pay period/ }));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent!.slice(0, 1))).toEqual(['3', '4']);
    await userEvent.keyboard('{Escape}');
    await userEvent.click(screen.getByRole('button', { name: /Kind/ }));
    await userEvent.click(await screen.findByRole('option', { name: /Correction/ }));
    await userEvent.click(await screen.findByRole('button', { name: /Pay period/ }));
    expect(await screen.findAllByRole('option')).toHaveLength(3);
    cleanup();
    runs = [];
    calendar(['closed']);
    await start();
    expect(await screen.findByText(/No period is left to pay/)).toBeTruthy();
  });
});

describe('texts in both languages', () => {
  it('has every English key in Urdu with the same placeholders', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    for (const key of Object.keys(en) as (keyof typeof en)[]) {
      const holes = (s: string) => (s.match(/\{\w+\}/g) ?? []).sort().join();
      expect(holes(ur[key]), key).toBe(holes(en[key]));
    }
  });
});
