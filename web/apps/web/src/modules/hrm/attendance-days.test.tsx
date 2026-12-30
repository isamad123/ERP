// The attendance day, overtime and deduction screens (slice S1.89a; FR-HRM-ATT-10, ATT-12, ATT-13): the result of a day and why in words, a claim, a sent
// back claim, a waiver, and the state of one's requests.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { accessFacts } from '../../navigation/screens';
import { ShellValueProvider, type ShellValue } from '../../shell/context';
import LEFT from '../../../../../../tests/WebAnswers/penalties-left.json';
import DaysScreen from './attendance-days';
import OvertimeScreen from './attendance-overtime';
import PenaltiesScreen from './attendance-penalties';

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const COMPANY = '00000000-0000-7000-8000-000000000001';

function shell(permissions: string[], writable = true): ShellValue {
  const grants = permissions.map((code) => ({ code, companies: null }));
  return {
    me: { userId: 'u-me', displayName: 'Me', language: 'en', timeZone: 'Asia/Karachi', defaultCompanyId: COMPANY, companies: [{ id: COMPANY, code: 'C1', name: { en: 'First company' } }],
      permissions: grants, mfa: { required: false, methods: [], enrolBy: null }, numbers: { digits: 'western', grouping: 'international' } },
    capabilities: { modules: [], features: [], flags: [], state: 'active', nextState: null, nextStateOn: null, warnings: [] },
    facts: accessFacts([], grants, 'active'),
    can: (code: string) => permissions.includes(code),
    writable,
    activeCompany: null,
    setActiveCompany: () => undefined,
  };
}

const sent: { method: string; url: string; body: unknown }[] = [];

function serve(handler: (method: string, url: string, body: unknown) => Response) {
  sent.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const body = typeof init?.body === 'string' ? JSON.parse(init.body) : init?.body ?? undefined;
    sent.push({ method: init?.method ?? 'GET', url, body });
    return handler(init?.method ?? 'GET', url, body);
  }));
}

function show(element: React.ReactNode, value: ShellValue, at = '/', path = '*') {
  render(
    <MemoryRouter initialEntries={[at]}>
      <I18nRoot locale="en">
        <ToastProvider>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <ShellValueProvider value={value}><Routes><Route path={path} element={element} /></Routes></ShellValueProvider>
          </QueryClientProvider>
        </ToastProvider>
      </I18nRoot>
    </MemoryRouter>,
  );
}

afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.unstubAllGlobals();
});



const MINE = { items: [{ id: 'e1', employeeNo: 'E-1', companyId: COMPANY, status: 'active', isPrimary: true }] };
const DAY = {
  id: 'a1', workDate: '2026-11-18', result: 'late', dayType: 'working', firstIn: '2026-11-18T04:22:00Z', lastOut: '2026-11-18T13:00:00Z', workedMinutes: 480, lateMinutes: 22, earlyMinutes: 0, overtimeMinutes: 0,
  explanation: { rule: 'late', key: 'hrm.att.explain.late', params: { late: 22, start: '09:00', firstIn: '09:22', grace: 10 }, steps: [{ key: 'hrm.att.step.roster_day', params: { dayType: 'hrm.att.value.working' } }] },
};
const ENTRY = { id: 'o1', employmentId: 'e1', workDate: '2026-11-18', dayType: 'working', minutes: 90, approvedMinutes: null, requestedMinutes: null, status: 'calculated', workflowInstanceId: null, updatedBy: 'u-x' };
const PENALTY = {
  id: 'p1', employmentId: 'e1', workDate: '2026-11-18', kind: 'late', minutes: 22, occurrence: 4, action: 'leave', leaveQuantity: 1, status: 'applied', workflowInstanceId: null, waiverReason: null,
  explanation: { key: 'hrm.att.penalty.warning', params: { kind: 'hrm.att.value.late', minutes: 22, occurrence: 4, allowed: 3 } },
};

function api({ entries = [] as unknown[], penalties = [] as unknown[], requests = [] as unknown[], post = undefined as undefined | (() => Response), left = () => json({ items: [], waiting: [] }) } = {}) {
  serve((method, url) => {
    if (method === 'POST') return post ? post() : json({ id: 'new' }, 202);
    if (url.includes('/me/employments')) return json(MINE);
    if (url.includes('/my-requests')) return json(url.includes('rejected') ? [] : requests);
    if (url.includes('/explain')) return json({ current: null, preview: { status: 'skipped', reason: 'hrm.att.skip.no_policy', result: null, explanation: null } });
    if (url.includes('/attendance-days')) return json({ employmentId: 'e1', from: '2026-11-01', to: '2026-11-19', days: [DAY] });
    if (url.includes('/overtime-entries')) return json({ items: entries, next: null });
    if (url.includes('/attendance-penalties/left')) return left();
    if (url.includes('/attendance-penalties')) return json({ items: penalties, next: null });
    return json({}, 404);
  });
}

const posts = () => sent.filter((s) => s.method === 'POST');

describe('FR-HRM-ATT-10 attendance days', () => {
  it('FR-HRM-ATT-10 shows the result and why in words, and why a day is not worked out', async () => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(new Date('2026-11-19T08:00:00Z'));
    api();
    show(<DaysScreen />, shell(['hrm.attendance_days.read']));
    await userEvent.click(await screen.findByRole('button', { name: /Why, .*18.*2026/ }));
    expect(await screen.findByText('Late 22 minutes: shift starts 09:00, first punch 09:22, grace 10.')).toBeTruthy();
    expect(screen.getByText('The published roster makes the day a working day.')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Why, .*17.*2026/ }));
    expect(await screen.findByText('No attendance policy applies; ask HR.')).toBeTruthy();
    expect(screen.queryByLabelText('Person')).toBeNull();
  });

  it('FR-HRM-ATT-10 is told plainly without the permission, and reads nothing of the days', async () => {
    api();
    show(<DaysScreen />, shell([]));
    expect(await screen.findByText('Not available to you')).toBeTruthy();
    expect(sent.some((s) => s.url.includes('/attendance-days'))).toBe(false);
  });
});

describe('FR-HRM-ATT-12 overtime', () => {
  const ALL = ['hrm.overtime_entries.read', 'hrm.overtime_entries.submit'];

  it('FR-HRM-ATT-12 claims worked overtime with a reason', async () => {
    api({ entries: [ENTRY] });
    show(<OvertimeScreen />, shell(ALL), '/time/overtime', '/time/overtime/*');
    await userEvent.click(await screen.findByRole('button', { name: 'Claim' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'Month end');
    await userEvent.click(screen.getByRole('button', { name: 'Send request' }));
    await screen.findByText('The request was sent for approval.');
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/attendance/overtime-entries/o1/claim', body: { reason: 'Month end' } });
  });

  it('FR-HRM-ATT-12 a sent back claim can be sent again or withdrawn; a refusal is told in the server\'s words', async () => {
    api({ entries: [{ ...ENTRY, status: 'submitted', workflowInstanceId: 'w1' }], requests: [{ id: 'w1', status: 'returned' }], post: () => json({ title: 'errors.hrm.attendance.penalty.not_waivable' }, 409) });
    show(<OvertimeScreen />, shell(ALL), '/time/overtime', '/time/overtime/*');
    expect(await screen.findByText('Sent back to you')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Withdraw' })).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Send again' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'Again');
    await userEvent.click(screen.getByRole('button', { name: 'Send request' }));
    expect((await screen.findByRole('alert')).textContent).toContain('Only a penalty in force can be waived.');
  });
});

describe('FR-HRM-ATT-13 deductions', () => {
  it('FR-HRM-ATT-13 shows the month with why, and asks for a waiver', async () => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(new Date('2026-11-19T08:00:00Z'));
    api({ penalties: [PENALTY] });
    show(<PenaltiesScreen />, shell(['hrm.attendance_penalties.read', 'hrm.attendance_penalties.waive']), '/time/penalties', '/time/penalties/*');
    await userEvent.click(await screen.findByRole('button', { name: /Why, / }));
    expect(await screen.findByText('Warning: coming late by 22 minutes is number 4 this month, more than the 3 allowed.')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Ask for a waiver' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'Road closed');
    await userEvent.click(screen.getByRole('button', { name: 'Send request' }));
    await screen.findByText('The request was sent for approval.');
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/attendance/penalties/p1/waiver', body: { reason: 'Road closed' } });
  });

  it('FR-HRM-ATT-13 a waiting waiver is not asked twice', async () => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(new Date('2026-11-19T08:00:00Z'));
    api({ penalties: [{ ...PENALTY, workflowInstanceId: 'w1' }], requests: [{ id: 'w1', status: 'running' }] });
    show(<PenaltiesScreen />, shell(['hrm.attendance_penalties.read', 'hrm.attendance_penalties.waive']), '/time/penalties', '/time/penalties/*');
    expect(await screen.findByText('Waiver waiting for approval')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Ask for a waiver' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Withdraw' })).toBeTruthy();
  });

  it('G7 FR-HRM-ATT-13 a deduction given back since the month was closed says so and is not asked for again; what is not known is said', async () => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(new Date('2026-11-19T08:00:00Z'));
    const [given] = LEFT.items;
    const mine = { ...PENALTY, id: given!.penaltyId };
    const RIGHTS = shell(['hrm.attendance_penalties.read', 'hrm.attendance_penalties.waive']);
    api({ penalties: [mine], left: () => json(LEFT) });
    show(<PenaltiesScreen />, RIGHTS, '/time/penalties', '/time/penalties/*');
    expect(await screen.findByText('Given back since the month was closed')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Ask for a waiver' })).toBeNull();
    cleanup();
    api({ penalties: [mine], left: () => json({ items: [{ ...given!, minutesLeft: 5 }], waiting: [] }) });
    show(<PenaltiesScreen />, RIGHTS, '/time/penalties', '/time/penalties/*');
    expect(await screen.findByText('Lowered to 5 minutes since the month was closed')).toBeTruthy();
    cleanup();
    api({ penalties: [mine], left: () => json({ title: 'errors.server' }, 500) });
    show(<PenaltiesScreen />, RIGHTS, '/time/penalties', '/time/penalties/*');
    expect(await screen.findByText(/^Whether it was given back since is not known\./)).toBeTruthy();
  });
});
