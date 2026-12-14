// The manager portal and the workspaces (slice S1.26b; FR-HRM-SSP-02, -03, -10, GHR-09, FR-XM-32): the team list with paging, the calendar, a request made for a team member (it says it waits for a
// decision and goes to the manager endpoint, never the person's own), the denied and switched-off states, the HR and payroll workspaces with their quick action, the home tiles, and both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/manager.en.json';
import ur from '@erp/i18n/messages/manager.ur.json';
import wsEn from '@erp/i18n/messages/workspace.en.json';
import wsUr from '@erp/i18n/messages/workspace.ur.json';
import { json, posts, problem, sent, serve, shell, show } from './leave-test-kit';
import ManagerScreen from './manager';
import { HrWorkspaceScreen, PayrollWorkspaceScreen } from './workspace';
import { HrWorkspaceWidget } from './workspace-widgets';

const MEMBER = { employmentId: 'e2', employeeNo: 'E-2', name: 'Sara Khan', nameLocal: null, companyId: 'c1', status: 'active', employeeType: 'permanent', joiningDate: '2024-03-01', expectedEndDate: '2027-01-10', probationEnd: null };
const RULES = {
  employmentId: 'e2', employeeNo: 'E-2', kinds: [{ kind: 'contact', mode: 'approval' }, { kind: 'address', mode: 'approval' }, { kind: 'marital_status', mode: 'not_allowed' }],
  contactKinds: ['mobile'], addressKinds: ['current'], relations: [], maritalStatuses: [{ code: 'single', name: { en: 'Single' } }],
};
const CAL = {
  from: '2026-12-01', to: '2026-12-31', people: 3,
  events: [
    { kind: 'holiday', date: '2026-12-25', holidayName: { en: 'Quaid Day', ur: 'قائد ڈے' }, tentative: false },
    { kind: 'leave', date: '2026-12-10', employmentId: 'e2', employeeNo: 'E-2', name: 'Sara Khan' },
    { kind: 'contract_end', date: '2026-12-20', employmentId: 'e3', employeeNo: 'E-3', name: null },
  ],
};
const FUNCTIONS = (off: string[] = []) => json({ items: ['profile', 'change_requests', 'service_requests', 'delegation', 'team', 'team_requests', 'workspace_hr', 'workspace_payroll'].map((code) => ({ code, web: !off.includes(code) })) });
const TEAM_PERM = ['hrm.team.read', 'hrm.team.request'];

function team(overrides: Partial<Record<string, (method: string, url: string) => Response | null>> = {}, members = [MEMBER], total = members.length) {
  serve((method, url) => {
    for (const [part, handler] of Object.entries(overrides)) { if (url.includes(part)) { const answer = handler?.(method, url); if (answer) return answer; } }
    if (url.includes('/api/hrm/me/functions')) return FUNCTIONS();
    if (url.includes('/api/hrm/team/today')) return json({ asOf: '2026-12-14T05:00:00Z', totals: { headcount: 1, scheduled: 1, present: 1, late: 0, absent: 0, onLeave: 0, onDuty: 0, notYetPunched: 0, notDue: 0, notScheduled: 0, noPolicy: 0 }, contractEndsSoon: 0, probationEndsSoon: 0, status: null, page: 1, pageSize: 25, total: 1, items: [] });
    if (url.includes('/api/hrm/team/members')) return json({ page: 1, pageSize: 25, total, items: members });
    if (url.includes('/api/hrm/team/calendar')) return json(CAL);
    if (url.includes('/api/hrm/team/requests')) return json({ items: [{ id: 'r1', type: 'service', kind: 'other', status: 'submitted', employmentId: 'e2', employeeNo: 'E-2', createdAt: '2026-11-20T10:00:00Z', actedBy: 'u1', requestNo: 'SR-2026-00001' }] });
    if (url.includes('/api/hrm/team/service-kinds')) return json({ items: [{ code: 'other', label: { en: 'Other request' }, isLetter: false }] });
    if (url.includes('/change-rules')) return json(RULES);
    if (url.includes('/change-requests') && method === 'POST') return json({ id: 'ch1', status: 'submitted', instanceId: 'w1' }, 202);
    if (url.includes('/service-requests') && method === 'POST') return json({ id: 's1', requestNo: 'SR-2026-00002', status: 'submitted', actedBy: 'u1' }, 201);
    return json({});
  });
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

/** The screen opens on "Today" (slice S1.69a); these tests are about the people tab. */
async function showPeople(value: ReturnType<typeof shell>) {
  show(<ManagerScreen />, value);
  await userEvent.click(await screen.findByRole('tab', { name: 'People' }));
}

const DAY = {
  asOf: '2026-12-14T05:00:00Z', contractEndsSoon: 1, probationEndsSoon: 0, status: null, page: 1, pageSize: 25, total: 2,
  totals: { headcount: 3, scheduled: 3, present: 2, late: 1, absent: 1, onLeave: 0, onDuty: 0, notYetPunched: 0, notDue: 0, notScheduled: 0, noPolicy: 0 },
  items: [
    { employmentId: 'e2', employeeNo: 'E-2', name: 'Sara Khan', status: 'late', shiftStart: '2026-12-14T03:00:00Z', firstPunch: '2026-12-14T03:40:00Z', contractEnd: null, probationEnd: null, contact: { phone: '+92 300 1234567', email: 'sara@example.test' } },
    { employmentId: 'e3', employeeNo: 'E-3', name: null, status: 'absent', shiftStart: '2026-12-14T03:00:00Z', firstPunch: null, contractEnd: '2026-12-31', probationEnd: null, contact: null },
  ],
};

describe('S1.69a FR-HRM-WSP-09 the manager\'s day view', () => {
  it('shows the counts by status, the people with a call and a message link where the server gave a contact, and asks for one status at a time', async () => {
    team({ '/api/hrm/team/today': () => json(DAY) });
    show(<ManagerScreen />, shell(TEAM_PERM));
    expect(await screen.findByText('Sara Khan')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Present (2)' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Absent (1)' })).toBeTruthy();
    const call = screen.getByRole('link', { name: /Call E-2/ });
    expect(call.getAttribute('href')).toBe('tel:+923001234567');
    expect(screen.getByRole('link', { name: /Message E-2/ }).getAttribute('href')).toBe('mailto:sara@example.test');
    expect(screen.queryByRole('link', { name: /Call E-3/ })).toBeNull(); // no contact shown by the server: none offered
    await userEvent.click(screen.getByRole('button', { name: 'Absent (1)' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('/api/hrm/team/today') && c.url.includes('status=absent'))).toBe(true));
  });

  it('shows out of office as a tab of the same page when the person may read delegations', async () => {
    team({ '/api/iam/me/delegations': () => json({ given: [], received: [] }) });
    show(<ManagerScreen />, shell([...TEAM_PERM, 'iam.delegations.read']));
    await userEvent.click(await screen.findByRole('tab', { name: 'Out of office' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('/api/iam/me/delegations'))).toBe(true));
  });
});

describe('FR-HRM-SSP-02 manager portal', () => {
  it('lists the team the server returns, with the contract end, and offers requests only with the request permission', async () => {
    team();
    await showPeople(shell(TEAM_PERM));
    expect(await screen.findByText('Sara Khan')).toBeTruthy();
    expect(screen.getByText('E-2')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'A change' })).toBeTruthy();
    cleanup();
    await showPeople(shell(['hrm.team.read']));
    await screen.findByText('Sara Khan');
    expect(screen.queryByRole('button', { name: 'A change' })).toBeNull();
  });

  it('shows the denied state without the team permission', async () => {
    team();
    show(<ManagerScreen />, shell([]));
    expect(await screen.findByText('You do not have access to this page.')).toBeTruthy();
    expect(sent.some((c) => c.url.includes('/api/hrm/team/members'))).toBe(false);
  });

  it('GHR-10 pages the team: a long team shows the page and moves on with the next button, asking the server for one page at a time', async () => {
    team({}, [MEMBER], 60);
    await showPeople(shell(TEAM_PERM));
    await screen.findByText('Sara Khan');
    expect(screen.getByText('Page 1 of 3')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Next' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('page=2') && c.url.includes('pageSize=25'))).toBe(true));
  });

  it('a change made for a team member says it waits for a decision and goes to the manager endpoint with no person of the caller in it', async () => {
    team();
    await showPeople(shell(TEAM_PERM));
    await userEvent.click(await screen.findByRole('button', { name: 'A change' }));
    expect(await screen.findByText(/always waits for a second person/)).toBeTruthy();
    await userEvent.click(await screen.findByRole('button', { name: /What to change/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Contact detail' }));
    await userEvent.click(screen.getByRole('button', { name: 'Continue' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Number or address/ }), '03001112233');
    await userEvent.click(screen.getByRole('button', { name: /Kind/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Mobile' }));
    await userEvent.click(screen.getByRole('button', { name: 'Send to HR' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/api/hrm/team/e2/change-requests'))).toBe(true));
    expect(posts().every((c) => !c.url.includes('/api/hrm/me/'))).toBe(true);
  });

  it('a service request for a team member is sent to the manager endpoint with the kind and the note', async () => {
    team();
    await showPeople(shell(TEAM_PERM));
    await userEvent.click(await screen.findByRole('button', { name: 'A service' }));
    await userEvent.click(await screen.findByRole('button', { name: /Kind of service/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Other request' }));
    await userEvent.type(screen.getByLabelText('Note for HR'), 'Needed for the bank');
    await userEvent.click(screen.getByRole('button', { name: 'Send request' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/api/hrm/team/e2/service-requests') && c.body?.kind === 'other' && c.body?.note === 'Needed for the bank')).toBe(true));
  });

  it('shows the server refusal in its own words when a request is refused', async () => {
    team({ '/service-requests': (m) => (m === 'POST' ? problem('errors.hrm.team.not_in_scope', 404) : null) });
    await showPeople(shell(TEAM_PERM));
    await userEvent.click(await screen.findByRole('button', { name: 'A service' }));
    await userEvent.click(await screen.findByRole('button', { name: /Kind of service/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Other request' }));
    await userEvent.click(screen.getByRole('button', { name: 'Send request' }));
    expect(await screen.findByRole('alert')).toBeTruthy();
  });

  it('SSP-10 a function switched off for the web shows the switched-off text and loads nothing else', async () => {
    team({ '/api/hrm/me/functions': () => FUNCTIONS(['team']) });
    show(<ManagerScreen />, shell(TEAM_PERM));
    expect(await screen.findByText('This function is switched off for the web by your company.')).toBeTruthy();
    expect(sent.some((c) => c.url.includes('/api/hrm/team/members'))).toBe(false);
  });

  it('the calendar shows holidays, leave and ends grouped by date, and the requests tab marks the ones made on behalf', async () => {
    team();
    await showPeople(shell(TEAM_PERM));
    await userEvent.click(await screen.findByRole('tab', { name: 'Calendar' }));
    expect(await screen.findByText('Quaid Day')).toBeTruthy();
    expect(screen.getByText('On leave')).toBeTruthy();
    expect(screen.getByText('Contract ends')).toBeTruthy();
    await userEvent.click(screen.getByRole('tab', { name: 'Requests made for the team' }));
    expect(await screen.findByText('made on their behalf')).toBeTruthy();
  });
});

const ITEMS = [
  { source: 'service_requests', kind: 'other', id: 'sr1', employeeNo: 'E-2', subject: 'Sara Khan', owner: 'role:hr', ownerUserId: null, mine: false, due: null, status: 'submitted', link: '/me/requests', action: 'start' },
  { source: 'contract_ends', kind: 'contract_end', id: 'e3', employeeNo: 'E-3', subject: null, owner: 'role:hr', ownerUserId: null, mine: false, due: '2026-12-20', status: 'active', link: '/people/employees/e3', action: 'open' },
  { source: 'compliance', kind: 'overdue', id: 'c1', employeeNo: null, subject: '2026-11', owner: 'user', ownerUserId: 'u1', mine: true, due: '2026-12-05', status: 'overdue', link: '/payroll/compliance', action: 'open' },
];

function workspace(items = ITEMS, total = items.length) {
  serve((method, url) => {
    if (url.includes('/api/hrm/me/functions')) return FUNCTIONS();
    if (url.includes('/api/hrm/workspaces/')) return json({ workspace: url.includes('payroll') ? 'payroll' : 'hr', page: 1, pageSize: 25, total, sources: [{ code: 'service_requests', total: 1 }, { code: 'contract_ends', total: 1 }, { code: 'compliance', total: 1 }], items });
    if (url.includes('/api/hrm/service-requests/queue')) return json({ items: [{ id: 'sr1', requestNo: 'SR-1', kind: 'other', status: 'submitted', employmentId: 'e2', employeeNo: 'E-2', note: null, createdAt: '2026-11-20T10:00:00Z', rowVersion: 3 }] });
    if (url.includes('/api/hrm/service-requests/sr1/status') && method === 'POST') return json({ id: 'sr1', status: 'in_progress', rowVersion: 4 });
    return json({});
  });
}

describe('FR-HRM-SSP-03 workspaces', () => {
  it('lists each item with its owner, due date, status and quick action, and shows no amount', async () => {
    workspace();
    show(<HrWorkspaceScreen />, shell(['hrm.workspace.hr']));
    const table = await screen.findByRole('table');
    expect(within(table).getByRole('button', { name: 'Start' })).toBeTruthy();
    expect(within(table).getAllByRole('link', { name: 'Open' }).length).toBe(2);
    expect(within(table).getByText('You')).toBeTruthy(); // a task owned by the signed-in person
    expect(within(table).getAllByText('HR').length).toBeGreaterThan(0);
    expect(screen.getByText('3 waiting')).toBeTruthy();
    expect(table.textContent ?? '').not.toMatch(/PKR|Rs\.?|\d,\d{3}/);
  });

  it('starting a request uses HR\'s own service with the row version it just read', async () => {
    workspace();
    show(<HrWorkspaceScreen />, shell(['hrm.workspace.hr']));
    await userEvent.click(await screen.findByRole('button', { name: 'Start' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/api/hrm/service-requests/sr1/status') && c.body?.status === 'in_progress' && c.body?.rowVersion === 3)).toBe(true));
  });

  it('the source filter asks the server for that source only and a long queue pages', async () => {
    workspace(ITEMS, 80);
    show(<HrWorkspaceScreen />, shell(['hrm.workspace.hr']));
    await screen.findByRole('table');
    expect(screen.getByText('Page 1 of 4')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Show/ }));
    await userEvent.click(await screen.findByRole('option', { name: /Contract ends/ }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('source=contract_ends'))).toBe(true));
  });

  it('the denied state without the workspace permission, the empty state, and the switched-off function', async () => {
    workspace();
    show(<PayrollWorkspaceScreen />, shell(['hrm.workspace.hr']));
    expect(await screen.findByText('You do not have access to this page.')).toBeTruthy();
    cleanup();
    workspace([], 0);
    show(<HrWorkspaceScreen />, shell(['hrm.workspace.hr']));
    expect(await screen.findByText('Nothing is waiting')).toBeTruthy();
    cleanup();
    serve((_m, url) => (url.includes('/api/hrm/me/functions') ? FUNCTIONS(['workspace_hr']) : json({})));
    show(<HrWorkspaceScreen />, shell(['hrm.workspace.hr']));
    expect(await screen.findByText('This function is switched off for the web by your company.')).toBeTruthy();
  });

  it('the home tile shows how many items wait and asks for one item only', async () => {
    workspace();
    show(<ul data-testid="tiles"><HrWorkspaceWidget /></ul>, shell(['hrm.workspace.hr']));
    expect(await screen.findByText('3 items wait in the HR workspace')).toBeTruthy();
    expect(sent.some((c) => c.url.includes('pageSize=1'))).toBe(true);
  });
});

describe('FR-HRM-SSP-08 texts', () => {
  it('every text is in English and Urdu', () => {
    for (const [a, b] of [[en, ur], [wsEn, wsUr]] as const) {
      expect(Object.keys(b).sort()).toEqual(Object.keys(a).sort());
      expect(Object.values(b).every((v) => /\p{Script=Arabic}/u.test(v))).toBe(true);
    }
  });
});
