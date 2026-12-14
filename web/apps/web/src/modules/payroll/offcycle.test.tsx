// Off-cycle pay screens (slice S1.39b Build item 10; FR-HRM-PAY-08, -09, -16, FR-XM-05, FR-XM-32, GHR-06): retroactive adjustments with defer and cancel, the bonus batch preview and
// request, salary holds with release, the run page's holds and reversals part with the cancel of an off-cycle run, the kind of run in the start dialog, hidden amounts, the denied
// state, and the texts in both languages.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/offcycle.en.json';
import ur from '@erp/i18n/messages/offcycle.ur.json';
import { COMPANY, json, posts, serve, shell, show, type Body } from '../hrm/leave-test-kit';
import OffCycleScreen from './offcycle';
import RunsScreen from './runs';

const GROUPS = { items: [{ id: 'g1', companyId: COMPANY, currencyCode: 'PKR', code: 'MONTHLY', nameI18n: {}, frequency: 'monthly', isActive: true }] };
const CALENDAR = { items: [{ id: 'p1', periodNo: 11, startDate: '2026-11-01', endDate: '2026-11-30', paymentDate: '2026-11-30', cutOffDate: '2026-11-25', status: 'open' }], more: false };
const RETRO = (o: Record<string, unknown> = {}) => ({
  id: 'a1', employmentId: 'e1', employeeNo: 'E-1', componentId: 'k1', componentCode: 'BASIC', originalRunId: 'r0', originalRunNo: 'PR-2026-09-001', payGroupId: 'g1',
  periodStart: '2026-09-01', periodEnd: '2026-09-30', causeType: 'hrm.compensation_assignments', causeId: 'c1', workedOutAt: '2026-11-20T05:00:00Z', status: 'pending',
  appliedInRunId: null, appliedInRunNo: null, currencyCode: 'PKR', amount: 12500.5, ...o,
});
const HOLD = (o: Record<string, unknown> = {}) => ({
  id: 'h1', employmentId: 'e2', employeeNo: 'E-2', reason: 'Clearance pending', status: 'active', heldFromRunId: 'r1', runNo: 'PR-2026-11-001', runStatus: 'locked', payGroupId: 'g1',
  periodStart: '2026-11-01', periodEnd: '2026-11-30', taxYear: 2026, crossesTaxYear: false, heldBy: 'u1', heldAt: '2026-11-25T05:00:00Z', releasedBy: null, releasedAt: null,
  resultId: 'x2', paidInRunId: null, paymentStatus: null, net: 80000, ...o,
});
const PREVIEW = (lines = 2) => ({
  policyId: 'pol1', policyVersionId: 'v1', policyCode: 'ANNUAL', payPeriodId: 'p1', asOf: '2026-11-30', target: 'bonus', componentCode: 'BONUS', currencyCode: 'PKR', basis: 'basic',
  employees: lines, total: 50000 * lines,
  lines: [
    { employmentId: 'e1', employeeNo: 'E-1', amount: 50000, basisAmount: 100000, problem: null, explanation: '50% of BASIC 100000' },
    { employmentId: 'e2', employeeNo: 'E-2', amount: 50000, basisAmount: 100000, problem: null, explanation: '50% of BASIC 100000' },
  ].slice(0, lines),
});
const RUN = (o: Record<string, unknown> = {}) => ({
  id: 'r1', runNo: 'PR-2026-11-001', companyId: COMPANY, payGroupId: 'g1', payPeriodId: 'p1', kind: 'regular', currencyCode: 'PKR', status: 'validated', employeeCount: 2, rowVersion: 5,
  snapshotTakenAt: '2026-11-30T05:00:00Z', stageLog: [], totalGross: 200000, totalNet: 180000, totalEmployer: 10000, employees: { calculated: 2 }, ...o,
});
const RESULTS = { runId: 'r1', runNo: 'PR-2026-11-001', status: 'validated', items: [
  { id: 'x1', employmentId: 'e1', employeeNo: 'E-1', correctsResultId: null, net: 100000, lines: [] },
  { id: 'x2', employmentId: 'e2', employeeNo: 'E-2', correctsResultId: null, net: 80000, lines: [] },
] };
const ALL = ['hrm.pay_runs.read', 'hrm.pay.run', 'hrm.pay.expense_payment.create', 'hrm.retro_adjustments.read', 'hrm.pay.retro.adjust', 'hrm.pay.bonus.manage', 'hrm.salary_holds.read', 'hrm.pay.hold.manage', 'hrm.pay.result.reverse', 'hrm.pay.results.read'];

const CLAIM = (o: Record<string, unknown> = {}) => ({
  claimId: 'c1', claimNo: 'EXP-2026-00001', employmentId: 'e1', employeeNo: 'E-1', title: 'Site visit', currencyCode: 'PKR', submittedAt: '2026-11-20T05:00:00Z', problem: null, approvedTotal: 1250.5, ...o,
});

function serveAll(over: { retro?: unknown; holds?: unknown; claims?: unknown; releases?: unknown; preview?: (b: Body) => unknown; run?: Record<string, unknown>; reversals?: unknown; results?: (url: string) => unknown } = {}) {
  serve((method, url, body) => {
    if (url.includes('/api/hrm/pay-groups')) return json(GROUPS);
    if (url.includes('/api/hrm/pay-calendar')) return json(CALENDAR);
    if (url.includes('/api/hrm/retro-adjustment-views')) return json(over.retro ?? { items: [RETRO()] });
    if (url.includes('/api/hrm/retro-adjustments/') && method === 'POST') return json({ id: 'a1', requestId: 'q1' }, 202);
    if (url.endsWith('/api/hrm/pay/retro/preview')) return json({ employmentId: 'e1', periods: [{ payPeriodId: 'p9', runId: 'r0', runNo: 'PR-2026-09-001', start: '2026-09-01', end: '2026-09-30', problems: [],
      differences: [{ componentId: 'k1', code: 'BASIC', kind: 'earning', paid: 100000, shouldBe: 112500.5, adjusted: 0, difference: 12500.5 }], steps: [{ component: 'BASIC', step: 'fixed', text: 'Fixed amount 112500.5' }] }], totals: [] });
    if (url.includes('/api/hrm/expense-payments/waiting')) return json(over.claims ?? { items: [CLAIM(), CLAIM({ claimId: 'c2', claimNo: 'EXP-2026-00002', employeeNo: 'E-2', approvedTotal: 300 }), CLAIM({ claimId: 'c3', claimNo: 'EXP-2026-00003', problem: 'errors.hrm.expense.no_component', approvedTotal: 99 })], hidden: 0 });
    if (url.includes('/api/hrm/held-releases/waiting')) return json(over.releases ?? { items: [], hidden: 0 });
    if (url.includes('/api/hrm/salary-hold-views')) return json(over.holds ?? { items: [HOLD()] });
    if (url.includes('/api/hrm/salary-holds/') && method === 'POST') return json({ requestId: 'q2' }, 202);
    if (url.includes('/api/hrm/policies')) return json({ items: [{ id: 'pol1', companyId: COMPANY, code: 'ANNUAL', nameI18n: { en: 'Annual bonus' }, policyType: 'bonus', source: 'customer', isActive: true, rowVersion: 1 }] });
    if (url.endsWith('/api/hrm/bonus-batches/preview')) return json(over.preview?.(body) ?? PREVIEW());
    if (url.endsWith('/api/hrm/bonus-batches') && method === 'POST') return json({ ...PREVIEW(), batchId: 'b1', requestId: 'q3' }, 202);
    if (url.includes('/api/hrm/bonus-batches')) return json({ items: [] });
    if (url.endsWith('/summary')) return json(RUN(over.run));
    if (url.includes('/flags') && method === 'GET') return json({ runId: 'r1', runNo: 'PR-2026-11-001', status: 'calculated', counts: {}, blocking: 0, excluded: 0, total: 0, items: [] });
    if (url.includes('/variance')) return json({ runId: 'r1', runNo: 'PR-2026-11-001', status: 'calculated', currencyCode: 'PKR', compareTo: null, total: 0, employees: [] });
    if (url.endsWith('/review') && method === 'GET') return new Response(JSON.stringify({ title: 'errors.hrm.pay.run.not_reviewed', status: 409 }), { status: 409, headers: { 'Content-Type': 'application/problem+json' } });
    if (url.includes('/results')) return json(over.results?.(url) ?? RESULTS);
    if (url.includes('/api/hrm/pay-result-reversal-views')) return json(over.reversals ?? { items: [] });
    if (url.endsWith('/holds') && method === 'POST') return json({ id: 'h9' }, 201);
    if (url.endsWith('/reverse') && method === 'POST') return json({ requestId: 'q4' }, 202);
    if (url.endsWith('/cancel') && method === 'POST') return json({ status: 'cancelled' });
    if (url.includes('/api/hrm/pay-components')) return json({ items: [{ id: 'k9', code: 'ADVANCE', kind: 'earning', isActive: true }, { id: 'k8', code: 'PF', kind: 'deduction', isActive: true }] });
    if (method === 'POST' && url.endsWith('/api/hrm/pay-runs')) return json({ id: 'r9', runNo: 'PR-9', members: 3 }, 201);
    if (url.includes('/api/cfg/saved-views')) return json([]);
    if (url.includes('/api/hrm/pay-runs')) return json({ items: [{ id: 'r1', runNo: 'PR-2026-11-001', kind: 'regular', status: 'calculated', payGroupId: 'g1', payPeriodId: 'p1' }], next: null });
    return json({});
  });
}
const pick = async (field: RegExp, option: RegExp | string) => {
  await userEvent.click(await screen.findByRole('button', { name: field }));
  await userEvent.click(await screen.findByRole('option', { name: option }));
};
const post = (tail: string) => posts().find((p) => p.url.endsWith(tail));

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-PAY-16 retroactive adjustments waiting for a run', () => {
  it('lists each adjustment with its period, cause, exact amount and when it was worked out', async () => {
    serveAll();
    show(<OffCycleScreen />, shell(ALL));
    const table = await screen.findByRole('table', { name: 'Retroactive adjustments' });
    expect(within(table).getByText('BASIC')).toBeTruthy();
    expect(within(table).getByText('Backdated salary change')).toBeTruthy();
    expect(within(table).getByText(/12,500\.50/)).toBeTruthy();
    expect(within(table).getByText('From run PR-2026-09-001')).toBeTruthy();
  });

  it('defers an adjustment past a chosen open run with a reason, sent for a second person', async () => {
    serveAll();
    show(<OffCycleScreen />, shell(ALL));
    await userEvent.click(await screen.findByRole('button', { name: 'Defer the adjustment of E-1, BASIC' }));
    const dialog = await screen.findByRole('dialog');
    await pick(/Run to skip/, /PR-2026-11-001/);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Paid next month by agreement');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    expect(await screen.findByText('Sent. A second person must approve it before it takes effect.')).toBeTruthy();
    expect(post('/retro-adjustments/a1/defer')?.body).toEqual({ payRunId: 'r1', reason: 'Paid next month by agreement' });
  });

  it('cancels an adjustment with a reason', async () => {
    serveAll();
    show(<OffCycleScreen />, shell(ALL));
    await userEvent.click(await screen.findByRole('button', { name: 'Cancel the adjustment of E-1, BASIC' }));
    const dialog = await screen.findByRole('dialog');
    expect((within(dialog).getByRole('button', { name: 'Send for approval' }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Recorded in error');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    await vi.waitFor(() => expect(post('/retro-adjustments/a1/cancel')?.body).toEqual({ reason: 'Recorded in error' }));
  });

  it('GHR-06 an amount the person may not read is said to be hidden, and read-only people get no actions', async () => {
    serveAll({ retro: { items: [RETRO({ amount: undefined })] } });
    show(<OffCycleScreen />, shell(['hrm.pay_runs.read', 'hrm.retro_adjustments.read']));
    const table = await screen.findByRole('table', { name: 'Retroactive adjustments' });
    expect(within(table).getByText('Not shown (salary information)')).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Defer the adjustment/ })).toBeNull();
  });
});

describe('FR-HRM-PAY-16 how an adjustment was worked out', () => {
  it('shows paid, should be and the difference of the period with the working, from the preview', async () => {
    serveAll();
    show(<OffCycleScreen />, shell(ALL));
    await userEvent.click(await screen.findByRole('button', { name: 'How the adjustment of E-1, BASIC was worked out' }));
    const dialog = await screen.findByRole('dialog', { name: 'E-1: BASIC' });
    expect(await within(dialog).findByText('Fixed amount 112500.5')).toBeTruthy();
    expect(within(dialog).getByText(/112,500\.50/)).toBeTruthy();
    expect(within(dialog).getByText('Difference').nextElementSibling?.textContent).toMatch(/(^|[^\d,])12,500\.50/);
    expect(within(dialog).queryByText(/Facts changed/)).toBeNull();
    expect(post('/pay/retro/preview')?.body).toEqual({ employmentId: 'e1', from: '2026-09-01' });
  });
});

describe('FR-HRM-PAY-08 bonus batches', () => {
  it('previews a bonus policy for a period, leaves a person out and sends the batch for approval', async () => {
    serveAll({ preview: (b) => PREVIEW(Array.isArray(b?.excludedEmploymentIds) && b.excludedEmploymentIds.length > 0 ? 1 : 2) });
    show(<OffCycleScreen />, shell(ALL), '/?tab=bonus');
    await pick(/Bonus policy/, /Annual bonus/);
    await pick(/Pay period/, /11 ·/);
    await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
    const table = await screen.findByRole('table', { name: 'Bonus of each person' });
    expect(within(table).getAllByText('50% of BASIC 100000')).toHaveLength(2);
    expect(screen.getByText('A bonus run beside the regular run')).toBeTruthy();
    expect(post('/bonus-batches/preview')?.body).toEqual({ policyId: 'pol1', payPeriodId: 'p1', asOf: '2026-11-30', excludedEmploymentIds: [] });
    await userEvent.click(within(table).getByRole('checkbox', { name: 'E-2' }));
    await vi.waitFor(() => expect(posts().filter((p) => p.url.endsWith('/bonus-batches/preview')).at(-1)?.body).toMatchObject({ excludedEmploymentIds: ['e2'] }));
    await userEvent.click(await screen.findByRole('button', { name: 'Send the batch for approval' }));
    expect(await screen.findByText('Sent. A second person must approve it before it takes effect.')).toBeTruthy();
    expect(post('/api/hrm/bonus-batches')?.body).toEqual({ policyId: 'pol1', payPeriodId: 'p1', asOf: '2026-11-30', excludedEmploymentIds: ['e2'] });
  });
});

describe('FR-HRM-PAY-09 salary holds', () => {
  it('lists holds, marks one from an earlier tax year and asks for a release with a reason', async () => {
    serveAll({ holds: { items: [HOLD({ crossesTaxYear: true })] } });
    show(<OffCycleScreen />, shell(ALL), '/?tab=holds');
    const table = await screen.findByRole('table', { name: 'Salary holds' });
    expect(within(table).getByText('Clearance pending')).toBeTruthy();
    expect(within(table).getByText(/80,000\.00/)).toBeTruthy();
    expect(screen.getByText(/is from an earlier tax year/)).toBeTruthy();
    await userEvent.click(within(table).getByRole('button', { name: 'Release the held pay of E-2' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText(/paid with the next regular run of the pay group/)).toBeTruthy();
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Clearance done');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    await vi.waitFor(() => expect(post('/salary-holds/h1/release')?.body).toEqual({ reason: 'Clearance done' }));
  });

  it('says so when the person may see none of the parts', async () => {
    serveAll();
    show(<OffCycleScreen />, shell(['hrm.pay_runs.read']));
    expect(await screen.findByText('You do not have permission to see this.')).toBeTruthy();
  });
});

describe('FR-HRM-PAY-09 FR-XM-05 the run page: holds, reversals and the off-cycle cancel', () => {
  const openRun = async (run: Record<string, unknown>, permissions = ALL) => {
    serveAll({ run, holds: { items: [] } });
    show(<RunsScreen />, shell(permissions), '/r1');
    await screen.findByRole('heading', { name: /Run PR-2026-11-001/ });
    await userEvent.click(screen.getByRole('tab', { name: 'Holds and reversals' }));
    return screen.findByRole('table', { name: 'People of the run' });
  };

  it('holds one person of a run before review', async () => {
    const table = await openRun({ status: 'validated' });
    expect(within(table).queryByRole('button', { name: /Reverse the result/ })).toBeNull();
    await userEvent.click(within(table).getByRole('button', { name: 'Hold the pay of E-1' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Absconding');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Hold pay' }));
    await vi.waitFor(() => expect(post('/pay-runs/r1/holds')?.body).toEqual({ employmentId: 'e1', reason: 'Absconding' }));
  });

  it('S1.52b R-525 asks for the results a page at a time and shows more on request', async () => {
    const asked: string[] = [];
    serveAll({ run: { status: 'validated' }, holds: { items: [] }, results: (url) => {
      asked.push(url);
      return url.includes('offset=0') ? { ...RESULTS, items: [RESULTS.items[0]], more: true, next: 1 } : { ...RESULTS, items: [RESULTS.items[1]], more: false, next: null };
    } });
    show(<RunsScreen />, shell(ALL), '/r1');
    await screen.findByRole('heading', { name: /Run PR-2026-11-001/ });
    await userEvent.click(screen.getByRole('tab', { name: 'Holds and reversals' }));
    const table = await screen.findByRole('table', { name: 'People of the run' });
    expect(within(table).getByText('E-1')).toBeTruthy();
    expect(within(table).queryByText('E-2')).toBeNull();
    expect(asked[0]).toContain('limit=200&offset=0');
    await userEvent.click(screen.getByRole('button', { name: 'Show more' }));
    await vi.waitFor(() => expect(within(screen.getByRole('table', { name: 'People of the run' })).getByText('E-2')).toBeTruthy());
    expect(asked.some((u) => u.includes('offset=1'))).toBe(true);
    expect(screen.queryByRole('button', { name: 'Show more' })).toBeNull();
  });

  it('S1.52b review finding 1: finds a person by employee number and releases a hold of someone not among the rows shown', async () => {
    const asked: string[] = [];
    serveAll({ run: { status: 'validated' }, holds: { items: [HOLD()] }, results: (url) => {
      asked.push(url);
      return url.includes('search=') ? { ...RESULTS, items: [RESULTS.items[1]], more: false, next: null } : { ...RESULTS, items: [RESULTS.items[0]], more: true, next: 1 };
    } });
    show(<RunsScreen />, shell(ALL), '/r1');
    await screen.findByRole('heading', { name: /Run PR-2026-11-001/ });
    await userEvent.click(screen.getByRole('tab', { name: 'Holds and reversals' }));
    await screen.findByRole('table', { name: 'People of the run' });
    const others = screen.getByRole('region', { name: 'Other people held in this run' });
    await userEvent.click(within(others).getByRole('button', { name: 'Release the held pay of E-2' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Cleared');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    await vi.waitFor(() => expect(post('/salary-holds/h1/release')?.body).toEqual({ reason: 'Cleared' }));

    await userEvent.type(screen.getByRole('textbox', { name: 'Find by employee number' }), 'E-2');
    await vi.waitFor(() => expect(asked.some((u) => u.includes('search=E-2'))).toBe(true));
    expect(await within(await screen.findByRole('table', { name: 'People of the run' })).findByText('E-2')).toBeTruthy();
  });

  it('asks for the reversal of a locked result before payment', async () => {
    const table = await openRun({ status: 'locked' });
    expect(within(table).queryByRole('button', { name: /Hold the pay/ })).toBeNull();
    await userEvent.click(within(table).getByRole('button', { name: 'Reverse the result of E-2' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Wrong allowance');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    await vi.waitFor(() => expect(post('/pay-results/x2/reverse')?.body).toEqual({ reason: 'Wrong allowance' }));
  });

  it('an off-cycle run shows its kind and can be cancelled before review; a regular run cannot', async () => {
    serveAll({ run: { kind: 'correction', status: 'calculated' } });
    show(<RunsScreen />, shell(ALL), '/r1');
    await screen.findByRole('heading', { name: /Run PR-2026-11-001/ });
    expect(screen.getByText('Kind: Correction')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Cancel the run' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Started by mistake');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Cancel the run' }));
    await vi.waitFor(() => expect(post('/pay-runs/r1/cancel')?.body).toEqual({ reason: 'Started by mistake' }));
    cleanup();
    serveAll({ run: { kind: 'regular', status: 'calculated' } });
    show(<RunsScreen />, shell(ALL), '/r1');
    await screen.findByRole('heading', { name: /Run PR-2026-11-001/ });
    expect(screen.queryByRole('button', { name: 'Cancel the run' })).toBeNull();
  });
});

describe('the start dialog: kind of run', () => {
  it('an advance run needs a non-deduction component and sends its kind', async () => {
    serveAll();
    show(<RunsScreen />, shell(ALL), '/');
    await userEvent.click(await screen.findByRole('button', { name: /^New/ }));
    await pick(/Kind of run/, 'Advance');
    await pick(/Pay group/, 'MONTHLY');
    await pick(/Pay period/, /11 ·/);
    const start = screen.getByRole('button', { name: 'Start run' }) as HTMLButtonElement;
    expect(start.disabled).toBe(true);
    await userEvent.click(await screen.findByRole('button', { name: /Component of the advance/ }));
    expect(screen.queryByRole('option', { name: 'PF' })).toBeNull();
    await userEvent.click(await screen.findByRole('option', { name: 'ADVANCE' }));
    await userEvent.click(start);
    await vi.waitFor(() => expect(post('/api/hrm/pay-runs')?.body).toEqual({ payGroupId: 'g1', payPeriodId: 'p1', kind: 'advance', advanceComponentId: 'k9' }));
  });
});

describe('S1.62b FR-HRM-EXP-06 claims to pay and FR-HRM-PAY-09 held salaries paid by a run of their own', () => {
  it('lists the claims waiting for a payment run, leaves out one a run cannot pay, and makes an expense payment run of the ones chosen', async () => {
    serveAll();
    show(<OffCycleScreen />, shell(ALL), '/?tab=claims');
    const table = await screen.findByRole('table', { name: 'Expense claims waiting for payment' });
    expect(within(table).getByText(/1,250\.50/)).toBeTruthy();
    expect(within(table).getByText(/Cannot be paid by a run/)).toBeTruthy();
    await userEvent.click(within(table).getByRole('checkbox', { name: 'Pay claim EXP-2026-00002' }));
    await userEvent.click(screen.getByRole('button', { name: 'Make an expense payment run (1 claims)' }));
    await vi.waitFor(() => expect(post('/api/hrm/pay-runs')?.body).toEqual({ payGroupId: 'g1', payPeriodId: 'p1', kind: 'expense_payment', claimIds: ['c1'] }));
  });

  it('GHR-06 a claim amount the person may not read is said to be hidden; without the right the tab is not offered', async () => {
    serveAll({ claims: { items: [CLAIM({ approvedTotal: undefined })], hidden: 2 } });
    show(<OffCycleScreen />, shell(ALL), '/?tab=claims');
    const table = await screen.findByRole('table', { name: 'Expense claims waiting for payment' });
    expect(within(table).getByText('Not shown (salary information)')).toBeTruthy();
    expect(screen.getByText('2 more claims are outside what you may see.')).toBeTruthy();
    cleanup();
    serveAll();
    show(<OffCycleScreen />, shell(ALL.filter((p) => p !== 'hrm.pay.expense_payment.create')));
    await screen.findByRole('table', { name: 'Retroactive adjustments' });
    expect(screen.queryByRole('tab', { name: 'Claims to pay' })).toBeNull();
  });

  it('asks for a release to be paid now by its own run, and makes a release run of the salaries waiting for one with a chosen component', async () => {
    serveAll({ holds: { items: [HOLD({ separateRunOffered: true })] }, releases: { items: [{ holdId: 'h7', employmentId: 'e7', employeeNo: 'E-7', heldRunId: 'r0', heldRunNo: 'PR-2026-10-001', resultId: 'x7', periodStart: '2026-10-01', net: 45000 }], hidden: 0 } });
    show(<OffCycleScreen />, shell(ALL), '/?tab=holds');
    const table = await screen.findByRole('table', { name: 'Salary holds' });
    await userEvent.click(within(table).getByRole('button', { name: 'Release the held pay of E-2' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('checkbox', { name: /Pay now with a release run of its own/ }));
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Cleared, pay now');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    await vi.waitFor(() => expect(post('/salary-holds/h1/release')?.body).toEqual({ reason: 'Cleared, pay now', payWith: 'separate_run' }));
    // The run is made after the release request (making it opens the run's page).
    const waiting = await screen.findByRole('table', { name: 'Released salaries waiting for a release run' });
    expect(within(waiting).getByText(/45,000\.00/)).toBeTruthy();
    await pick(/Pay with component/, 'ADVANCE');
    await userEvent.click(screen.getByRole('button', { name: 'Make a held-salary release run (1 salaries)' }));
    await vi.waitFor(() => expect(post('/api/hrm/pay-runs')?.body).toEqual({ payGroupId: 'g1', payPeriodId: 'p1', kind: 'held_release', holdIds: ['h7'], releaseComponentId: 'k9' }));

  });
});

describe('S1.62b review findings 5 and 7', () => {
  it('offers "pay now" only where the company chose release runs', async () => {
    serveAll({ holds: { items: [HOLD({ separateRunOffered: false })] } });
    show(<OffCycleScreen />, shell(ALL), '/?tab=holds');
    const table = await screen.findByRole('table', { name: 'Salary holds' });
    await userEvent.click(within(table).getByRole('button', { name: 'Release the held pay of E-2' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).queryByRole('checkbox', { name: /Pay now with a release run of its own/ })).toBeNull();
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Cleared');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    await vi.waitFor(() => expect(post('/salary-holds/h1/release')?.body).toEqual({ reason: 'Cleared' }));
  });

  it('a release run of a period pays only the salaries held in it or before, and says how many wait for a later one', async () => {
    const waiting = (holdId: string, periodStart: string) => ({ holdId, employmentId: 'e' + holdId, employeeNo: 'E-' + holdId, heldRunId: 'r0', heldRunNo: 'PR-0', resultId: 'x' + holdId, periodStart, net: 1000 });
    serveAll({ releases: { items: [waiting('h7', '2026-10-01'), waiting('h8', '2026-12-01')], hidden: 0 } });
    show(<OffCycleScreen />, shell(ALL), '/?tab=holds');
    await screen.findByRole('table', { name: 'Released salaries waiting for a release run' });
    expect(await screen.findByText('1 of these salaries were held in a later period; a release run of that period or later pays them.')).toBeTruthy();
    await pick(/Pay with component/, 'ADVANCE');
    await userEvent.click(screen.getByRole('button', { name: 'Make a held-salary release run (1 salaries)' }));
    await vi.waitFor(() => expect(post('/api/hrm/pay-runs')?.body).toEqual({ payGroupId: 'g1', payPeriodId: 'p1', kind: 'held_release', holdIds: ['h7'], releaseComponentId: 'k9' }));
  });
});

describe('FR-KRN-LOC-01 texts in both languages', () => {
  it('has every English key in Urdu with the same placeholders', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    for (const key of Object.keys(en) as (keyof typeof en)[]) {
      const holes = (s: string) => (s.match(/\{\w+\}/g) ?? []).sort().join();
      expect(holes(ur[key]), key).toBe(holes(en[key]));
      expect(ur[key].trim().length, key).toBeGreaterThan(0);
    }
  });
});
