// Final settlement screens (slice S1.43; FR-HRM-PAY-26, -27, FR-XM-29, FR-HRM-ONB-17, GHR-06): the list with hidden amounts, opening from an accepted separation, the settlement page
// with its lines (a missing rule shown as "rule not configured"), what stops completion, the three ways to close an open item (a write-off with its reason waiting for approval),
// sending for approval, the employee's own settlement with the acknowledgement, and the texts in both languages. TEST ONLY figures.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/settlements.en.json';
import ur from '@erp/i18n/messages/settlements.ur.json';
import { COMPANY, json, posts, sent, serve, shell, show } from '../hrm/leave-test-kit';
import SettlementsScreen from './settlements';
import MySettlementScreen from './my-settlement';
import LeaverPage from './my-settlement-leaver';
import FINANCE from '../../../../../../tests/WebAnswers/settlement-finance.json';
import LEAVER from '../../../../../../tests/WebAnswers/leaver-settlement.json';

const ROW = (o: Record<string, unknown> = {}) => ({
  id: 's1', companyId: COMPANY, employmentId: 'e1', employeeNo: 'E-7', employeeName: 'Ayesha Khan', status: 'blocked', clearanceStatus: 'pending', lastWorkingDay: '2026-11-20',
  separationKind: 'resignation', payRunId: 'r1', currencyCode: 'PKR', netAmount: 193000, amountsShown: true, rowVersion: 3, ...o,
});
const DETAIL = (o: Record<string, unknown> = {}) => ({
  ...ROW(), separationId: 'sep1', mine: false, payRun: { id: 'r1', runNo: 'PR-2026-11-009', status: 'created', periodStart: '2026-11-01', periodEnd: '2026-11-30' }, result: null,
  lines: [
    { id: 'l1', kind: 'gratuity', source: 'calculator', status: 'rule_missing', reasonKey: 'errors.hrm.pay.gratuity.no_rule', componentId: null, componentCode: null, amount: 0, note: null, itemId: null, steps: ['no gratuity policy applies'], inRun: false },
    { id: 'l2', kind: 'notice_recovery', source: 'calculator', status: 'calculated', reasonKey: null, componentId: 'k2', componentCode: 'NREC', amount: 22000, note: null, itemId: null, steps: ['11 days not given'], inRun: false },
    { id: 'l3', kind: 'bonus', source: 'manual', status: 'calculated', reasonKey: null, componentId: 'k3', componentCode: 'BONUS', amount: 10000, note: 'Retention', itemId: null, steps: [], inRun: false },
  ],
  items: [
    { id: 'i1', source: 'loans', key: 'loan1', titleKey: 'hrm.separation.open.loan', title: null, detail: 'LN-1', manual: false, amount: null, resolution: null, reason: null, reassignedTo: null, status: 'open', lineId: null, workflowInstanceId: null, resolvedAt: null },
    { id: 'i2', source: 'assets', key: 'a1', titleKey: 'hrm.settlement.open.asset', title: { en: 'Laptop', ur: 'Laptop' }, detail: null, manual: true, amount: 5000, resolution: 'written_off', reason: 'Lost', reassignedTo: null, status: 'pending', lineId: null, workflowInstanceId: 'w1', resolvedAt: '2026-12-01T05:00:00Z' },
  ],
  problems: ['errors.hrm.settlement.writeoff_waiting', 'errors.hrm.settlement.items_open', 'errors.hrm.settlement.lines_incomplete'],
  documents: { statementLetterId: null, finalLetterId: null, statementDocumentId: null, acknowledgedAt: null },
  workflowInstanceId: null, calculatedAt: '2026-12-01T05:00:00Z', submittedAt: null, approvedAt: null, paidAt: null, cancelledAt: null, cancelReason: null, ...o,
});
const MANAGE = ['hrm.final_settlements.read', 'hrm.settlement.manage', 'hrm.settlement.writeoff'];

function serveAll(over: { list?: unknown; detail?: unknown; mine?: unknown } = {}) {
  serve((method, url) => {
    if (url.includes('/api/hrm/separations')) return json({ items: [{ id: 'sep1', employeeNo: 'E-7', employeeName: 'Ayesha Khan', kind: 'resignation', status: 'accepted', lastWorkingDay: '2026-11-20' }] });
    if (url.includes('/api/hrm/me/settlement') && method === 'POST') return json({ acknowledgedAt: '2026-12-02T05:00:00Z' });
    if (url.includes('/api/hrm/me/settlement')) return json(over.mine ?? { items: [] });
    if (url.includes('/resolve')) return json({ status: 'pending', resolution: 'written_off', instanceId: 'w2' }, 202);
    if (method === 'POST' && url.endsWith('/api/hrm/settlements')) return json({ id: 's9', status: 'draft', payRunId: 'r9' }, 201);
    if (/\/api\/hrm\/settlements\/s\d+$/u.test(url)) return json(over.detail ?? DETAIL());
    if (url.includes('/api/hrm/settlements')) return json(over.list ?? { total: 1, items: [ROW()] });
    return json({});
  });
}

const routed = () => (
  <Routes>
    <Route path="/payroll/settlements/*" element={<SettlementsScreen />} />
  </Routes>
);

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-PAY-26 the settlement list', () => {
  it('lists each settlement with its status, clearance and exact net', async () => {
    serveAll();
    show(routed(), shell(MANAGE), '/payroll/settlements');
    const table = await screen.findByRole('table', { name: 'Final settlements' });
    expect(within(table).getByText('E-7')).toBeTruthy();
    expect(within(table).getByText('Blocked')).toBeTruthy();
    expect(within(table).getByText('Not cleared')).toBeTruthy();
    expect(within(table).getByText(/193,000\.00/)).toBeTruthy();
  });

  it('GHR-06 says an amount is hidden and offers no opening to a reader', async () => {
    serveAll({ list: { total: 1, items: [ROW({ amountsShown: false, netAmount: null })] } });
    show(routed(), shell(['hrm.final_settlements.read']), '/payroll/settlements');
    const table = await screen.findByRole('table', { name: 'Final settlements' });
    expect(within(table).getByText('Not shown (salary information)')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Open a settlement' })).toBeNull();
  });

  it('opens a settlement for an accepted separation', async () => {
    serveAll();
    show(routed(), shell(MANAGE), '/payroll/settlements');
    await userEvent.click(await screen.findByRole('button', { name: 'Open a settlement' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: /Separation/ }));
    await userEvent.click(await screen.findByRole('option', { name: /E-7 Ayesha Khan/ }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Open a settlement' }));
    await vi.waitFor(() => expect(posts().find((p) => p.url.endsWith('/api/hrm/settlements'))?.body).toEqual({ separationId: 'sep1' }));
  });
});

describe('FR-XM-29 the settlement page', () => {
  it('G6 FR-HRM-PAY-26 reminds of a provident fund that still holds money, and is silent without one', async () => {
    serveAll({ detail: DETAIL({ fundsNotPaidOut: ['test_pf'] }) });
    show(routed(), shell([...MANAGE, 'hrm.provident_fund_accounts.read']), '/payroll/settlements/s1');
    expect(await screen.findByText(/The provident fund still holds money of this person/)).toBeTruthy();
    expect(screen.getByRole('link', { name: 'test_pf' }).getAttribute('href')).toBe('/payroll/fund');
    cleanup();
    serveAll({ detail: DETAIL({ fundsNotPaidOut: [] }) });
    show(routed(), shell(MANAGE), '/payroll/settlements/s1');
    await screen.findByRole('table', { name: 'Settlement lines' });
    expect(screen.queryByText(/provident fund still holds/)).toBeNull();
  });

  it('shows a missing rule as rule not configured, the working of each line and everything that stops completion', async () => {
    serveAll();
    show(routed(), shell(MANAGE), '/payroll/settlements/s1');
    const lines = await screen.findByRole('table', { name: 'Settlement lines' });
    expect(within(lines).getByText('Rule not configured')).toBeTruthy();
    expect(within(lines).getByText(/22,000\.00/)).toBeTruthy();
    expect(within(lines).getByText('Retention')).toBeTruthy();
    expect(screen.getByText('Completion is stopped by:')).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Send for approval' }) as HTMLButtonElement).disabled).toBe(true);
    const items = screen.getByRole('table', { name: 'Open items of the leaver' });
    expect(within(items).getByText('Write-off waiting')).toBeTruthy();
    expect(within(items).getByText('Lost')).toBeTruthy();
  });

  it('writes off an open item with a reason, which waits for approval', async () => {
    serveAll();
    show(routed(), shell(MANAGE), '/payroll/settlements/s1');
    await userEvent.click(await screen.findByRole('button', { name: /Close the open item/ }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: /Closed by/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Written off' }));
    expect((within(dialog).getByRole('button', { name: 'Close the item' }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Forgiven by the board');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Close the item' }));
    expect(await screen.findByText('Sent. The write-off takes effect when it is approved.')).toBeTruthy();
    expect(posts().find((p) => p.url.endsWith('/items/i1/resolve'))?.body).toEqual({ resolution: 'written_off', reason: 'Forgiven by the board', toUserId: null });
  });

  it.each([[null, 'L2', true], ['L1', null, true], ['L1', 'L2', false]])('FR-HRM-PAY-27 offers to make the documents while one of the two is missing (%s, %s)', async (statementLetterId, finalLetterId, offered) => {
    serveAll({ detail: DETAIL({ status: 'approved', documents: { statementLetterId, finalLetterId, statementDocumentId: null, acknowledgedAt: null } }) });
    show(routed(), shell(MANAGE), '/payroll/settlements/s1');
    await screen.findByRole('table', { name: 'Settlement lines' });
    expect(screen.queryByRole('button', { name: 'Issue the statement and letter' }) !== null).toBe(offered);
  });

  it('a read-only person and the leaver themselves get no actions', async () => {
    serveAll({ detail: DETAIL({ mine: true }) });
    show(routed(), shell(MANAGE), '/payroll/settlements/s1');
    await screen.findByRole('table', { name: 'Settlement lines' });
    expect(screen.queryByRole('button', { name: 'Calculate' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Close the open item/ })).toBeNull();
  });
});

describe('FR-HRM-ONB-17 FR-HRM-PAY-27 my final settlement', () => {
  it('shows the status, the own net and the documents, and records the acknowledgement', async () => {
    serveAll({
      mine: { items: [{ id: 's1', employmentId: 'e1', employeeNo: 'E-7', status: 'approved', lastWorkingDay: '2026-11-20', currencyCode: 'PKR', netAmount: 193000, approvedAt: '2026-12-01T05:00:00Z', paidAt: null,
        acknowledgedAt: null, canAcknowledge: true, rowVersion: 7, documents: [
          { letterId: 'L1', letterNo: 'LTR-1', letterType: 'settlement_statement', status: 'issued', acknowledgedAt: null },
          { letterId: 'L2', letterNo: 'LTR-2', letterType: 'full_final_letter', status: 'issued', acknowledgedAt: null }] }] },
    });
    show(<MySettlementScreen />, shell(['hrm.final_settlements.read', 'hrm.settlement.acknowledge']));
    expect(await screen.findByText(/193,000\.00/)).toBeTruthy();
    // G24: the letter opens here as it was issued, whoever may open the page of letters.
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: () => 'blob:x', revokeObjectURL: () => undefined }));
    await userEvent.click(screen.getByRole('button', { name: 'Settlement statement LTR-1' }));
    expect(sent.some((c) => c.method === 'GET' && c.url.endsWith('/api/hrm/me/settlement/s1/documents/L1'))).toBe(true);
    await userEvent.click(screen.getByRole('button', { name: 'I acknowledge the statement and letter' }));
    expect(await screen.findByText('Acknowledged.')).toBeTruthy();
    expect(posts().find((p) => p.url.endsWith('/api/hrm/me/settlement/s1/acknowledge'))?.body).toEqual({ rowVersion: 7 });
  });

  it('says so when there is no settlement', async () => {
    serveAll();
    show(<MySettlementScreen />, shell(['hrm.final_settlements.read']));
    expect(await screen.findByText('You have no final settlement.')).toBeTruthy();
  });
});

describe('G24 B99 B101 with the real answer of the server', () => {
  const path = `/payroll/settlements/${FINANCE.id}`;
  const answer = (over: Record<string, unknown> = {}) => serve((method, url) => (method === 'POST' ? json({ status: 'cancelled' }) : url.includes('/api/hrm/settlements/') ? json({ ...FINANCE, ...over }) : json({})));

  it('FR-HRM-PAY-26 the finance approver reads the settlement with its amounts and finds nothing to press', async () => {
    answer();
    show(routed(), shell(['hrm.final_settlements.read', 'wf.workflow_tasks.read']), path);
    expect(await screen.findByRole('table', { name: 'Settlement lines' })).toBeTruthy();
    expect(screen.getByText('Ready to send')).toBeTruthy();
    expect(screen.getByText(/^Closed for this person up to /)).toBeTruthy();
    expect(screen.getAllByRole('button').map((b) => b.textContent)).toEqual(['All settlements']);
  });

  it('FR-XM-32 only who the server lets open the attendance is offered it with the cancelling', async () => {
    answer();
    show(routed(), shell(MANAGE), path);
    await userEvent.click(await screen.findByRole('button', { name: 'Cancel the settlement' }));
    expect(screen.queryByRole('checkbox')).toBeNull();
    cleanup();
    answer({ canOpenAttendance: true });
    show(routed(), shell(MANAGE), path);
    await userEvent.click(await screen.findByRole('button', { name: 'Cancel the settlement' }));
    const dialog = within(await screen.findByRole('dialog'));
    await userEvent.type(dialog.getByRole('textbox'), 'A punch was missing');
    await userEvent.click(dialog.getByRole('checkbox', { name: 'Also open the attendance again' }));
    await userEvent.click(dialog.getByRole('button', { name: 'Cancel the settlement' }));
    expect(posts().at(-1)).toMatchObject({ url: expect.stringMatching(/\/cancel$/) as string, body: { reason: 'A punch was missing', openAttendance: true } });
  });
});

describe('G24 B100 the page of a person who left', () => {
  it('shows the last day, the own settlement with its letters, and asks nothing that is closed to a leaver', async () => {
    serve((_, url) => (url.includes('/api/hrm/me/settlement') ? json(LEAVER) : url.includes('/api/hrm/my/tax-certificates') ? json([]) : json({ title: 'errors.user.leaver_closed' }, 403)));
    const value = shell(['hrm.settlement.acknowledge', 'hrm.pay_results.read', 'hrm.employee_letters.read', 'hrm.employee_letters.acknowledge']);
    show(<LeaverPage />, { ...value, me: { ...value.me, leaverUntil: '2027-02-18' } });
    expect(await screen.findByText(/^You can sign in here up to and including .*18.*2027/)).toBeTruthy();
    expect((await screen.findAllByRole('button', { name: /^(Settlement statement|Full and final settlement letter) / })).length).toBe(2);
    expect(screen.getByText('Approved')).toBeTruthy();
    expect([...new Set(sent.map((c) => `${c.method} ${c.url.replace(/^https?:\/\/[^/]+/u, '')}`))].sort()).toEqual(['GET /api/hrm/me/settlement', 'GET /api/hrm/my/tax-certificates']);
    expect(screen.queryByRole('link')).toBeNull();
  });
});

describe('texts', () => {
  it('every text exists in English and Urdu', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    for (const value of Object.values(ur)) if (/[A-Za-z\u0600-\u06FF]/u.test(value.replace(/\{[^}]*\}/gu, ''))) expect(value).toMatch(/[\u0600-\u06FF]/u);
  });
});
