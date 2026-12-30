// The employee portal screens (slice S1.26a; FR-HRM-SSP-01, -07, -12, FR-HRM-EMP-08, FR-HRM-ROL-05): my profile with the masked identifiers and the change dialog that says whether a change applies at
// once or waits for HR, my change requests (a returned one shows the reason and can be withdrawn), my service requests with the form and the cancel, HR's queue (a reason is required to reject),
// out of office (create and revoke), the home tiles, the denied states and the texts in both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/portal.en.json';
import ur from '@erp/i18n/messages/portal.ur.json';
import { json, problem, sent, serve, shell, show } from './leave-test-kit';
import MyProfileScreen from './me-profile';
import MyRequestsScreen from './me-requests';
import MyDelegationScreen from './me-delegation';
import { MyRequestsWidget, TeamEndsWidget } from './me-widgets';

const PROFILE = {
  employmentId: 'e1', employeeNo: 'E-1', companyId: 'c1', status: 'active', employeeType: 'permanent', joiningDate: '2024-03-01', confirmationDate: null, expectedEndDate: null,
  person: { id: 'p1', personNo: 'P-1', firstName: 'Ali', middleName: null, lastName: 'Khan', nameLocal: null, gender: 'male', dateOfBirth: '1990-05-01', maritalStatus: 'single', nationalityCode: 'PK' },
  contacts: [{ id: 'k1', kind: 'mobile', value: '03001234567', isPrimary: true }],
  addresses: [{ id: 'a1', kind: 'current', address: { line1: '12 Garden Road', city: 'Karachi' }, validFrom: '2024-03-01' }],
  relations: [{ id: 'r1', relation: 'spouse', fullName: 'Sara Khan', phone: '03111111111', dateOfBirth: null, isDependent: false, isEmergencyContact: true }],
  identifiers: [{ id: 'i1', kind: 'cnic', countryCode: 'PK', last4: '4567', expiryDate: null }],
};
const RULES = {
  kinds: [{ kind: 'contact', mode: 'direct' }, { kind: 'emergency_contact', mode: 'direct' }, { kind: 'address', mode: 'approval' }, { kind: 'dependent', mode: 'approval' }, { kind: 'marital_status', mode: 'not_allowed' }],
  contactKinds: ['mobile', 'phone', 'email_personal'], addressKinds: ['permanent', 'current'], relations: [{ code: 'spouse', name: { en: 'Spouse' } }, { code: 'child', name: { en: 'Child' } }], maritalStatuses: [{ code: 'single', name: { en: 'Single' } }],
};
const change = (o: Record<string, unknown> = {}) => ({ id: 'ch1', kind: 'address', entityId: null, status: 'submitted', proposed: { kind: 'current' }, summary: 'kind: current; address: 1 New Road', createdAt: '2026-11-20T10:00:00Z', instanceId: 'w1', returned: false, returnReason: null, rowVersion: 1, ...o });
const service = (o: Record<string, unknown> = {}) => ({ id: 's1', requestNo: 'SR-2026-00001', kind: 'salary_certificate', status: 'in_progress', note: 'For the bank', reason: null, letterId: 'l1', createdAt: '2026-11-20T10:00:00Z', canCancel: true, rowVersion: 1, ...o });
const KINDS = [
  { code: 'salary_certificate', label: { en: 'Salary certificate', ur: 'تنخواہ کا سرٹیفکیٹ' }, isLetter: true },
  { code: 'other', label: { en: 'Other request' }, isLetter: false },
];
const PERM = ['hrm.persons.read', 'hrm.change_requests.read', 'hrm.change_requests.create', 'hrm.service_requests.read', 'hrm.service_requests.create'];

function portal(overrides: Partial<Record<string, (method: string, url: string) => Response | null>> = {}, changes: unknown[] = [], services: unknown[] = []) {
  serve((method, url) => {
    for (const [part, handler] of Object.entries(overrides)) { if (url.includes(part)) { const answer = handler?.(method, url); if (answer) return answer; } }
    if (url.includes('/api/hrm/me/employments')) return json({ items: [{ id: 'e1', employeeNo: 'E-1', companyId: 'c1', status: 'active', isPrimary: true }] });
    if (url.includes('/api/hrm/me/profile')) return json(PROFILE);
    if (url.includes('/api/hrm/me/bank-accounts')) return json({ employmentId: 'e1', revealSeconds: 15, items: [], upcoming: [], firstDay: '2026-12-01', mayAsk: false, request: null });
    if (url.includes('/api/hrm/me/change-rules')) return json(RULES);
    if (url.endsWith('/api/hrm/me/change-requests') && method === 'POST') return json({ id: 'ch9', status: url.includes('x') ? 'applied' : 'applied', instanceId: null }, 201);
    if (url.includes('/api/hrm/me/change-requests')) return json({ items: changes });
    if (url.includes('/api/hrm/me/service-kinds')) return json({ items: KINDS });
    if (url.includes('/api/hrm/me/service-requests') && method === 'GET') return json({ items: services });
    if (url.endsWith('/api/hrm/me/service-requests') && method === 'POST') return json({ id: 's9', requestNo: 'SR-2026-00009', status: 'submitted' }, 201);
    if (url.includes('/api/hrm/service-requests/queue')) return json({ items: [] });
    return json({});
  });
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-SSP-01 my profile', () => {
  it('shows my own record with identifiers masked to their last digits and no salary', async () => {
    portal();
    show(<MyProfileScreen />, shell(PERM));
    expect(await screen.findByRole('region', { name: 'Personal details' })).toBeTruthy();
    expect(screen.getByText('03001234567')).toBeTruthy();
    expect(screen.getByText('•••• 4567')).toBeTruthy();
    expect(screen.getByText('12 Garden Road, Karachi')).toBeTruthy();
    expect(screen.queryByText(/salary/i)).toBeNull();
    expect(sent.every((c) => !c.url.includes('employmentId'))).toBe(true); // one employment: the server finds it from the sign-in
  });

  it('shows the denied state without the read permission and no change buttons without the create permission', async () => {
    portal();
    show(<MyProfileScreen />, shell([]));
    expect(await screen.findByText('You do not have access to this page.')).toBeTruthy();
    cleanup();
    show(<MyProfileScreen />, shell(['hrm.persons.read', 'hrm.change_requests.read']));
    await screen.findByRole('region', { name: 'Personal details' });
    expect(screen.queryByRole('button', { name: 'New address' })).toBeNull();
  });
});

describe('FR-HRM-EMP-08 change requests', () => {
  it('a direct change says it applies at once and is sent with its kind and values', async () => {
    portal();
    show(<MyProfileScreen />, shell(PERM));
    await userEvent.click(await screen.findByRole('button', { name: 'Add a contact' }));
    expect(await screen.findByText('This change applies at once and is recorded.')).toBeTruthy();
    await userEvent.type(screen.getByRole('textbox', { name: /Number or address/ }), '03007654321');
    await userEvent.click(screen.getByRole('button', { name: /Kind/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Mobile' }));
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/me/change-requests'))).toBe(true));
    expect(sent.find((c) => c.method === 'POST')!.body).toMatchObject({ kind: 'contact', proposed: { kind: 'mobile', value: '03007654321' } });
  });

  it('an address change says it goes to HR, and a kind the rules do not allow offers no button', async () => {
    portal();
    show(<MyProfileScreen />, shell(PERM));
    await userEvent.click(await screen.findByRole('button', { name: 'New address' }));
    expect(await screen.findByText('This change goes to HR and applies when they approve it.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Send to HR' })).toBeTruthy();
    cleanup();
    show(<MyProfileScreen />, shell(PERM));
    await screen.findByRole('region', { name: 'Personal details' });
    expect(screen.queryByRole('button', { name: 'Change marital status' })).toBeNull();
  });

  it("the server's refusal is shown in the dialog and the dialog stays open", async () => {
    portal({ '/api/hrm/me/change-requests': (m) => (m === 'POST' ? problem('errors.hrm.ssp.row_gone', 409) : null) });
    show(<MyProfileScreen />, shell(PERM));
    await userEvent.click(await screen.findByRole('button', { name: 'Add a contact' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Number or address/ }), '03001112222');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST')).toBe(true));
    expect(await screen.findByText(/The record you want to change no longer exists/)).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Save' })).toBeTruthy();
  });

  it('lists my change requests with their state; a returned one shows the reason and a waiting one is withdrawn through the kernel', async () => {
    portal({}, [change({ returned: true, returnReason: 'Add the postal code' }), change({ id: 'ch2', status: 'applied', instanceId: null, kind: 'contact' })]);
    show(<MyProfileScreen />, shell(PERM));
    const region = await screen.findByRole('region', { name: 'My change requests' });
    expect(await within(region).findByText('HR returned this for correction: Add the postal code')).toBeTruthy();
    expect(within(region).getByText('Applied')).toBeTruthy();
    await userEvent.click(within(region).getByRole('button', { name: 'Withdraw' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/wf/instances/w1/withdraw'))).toBe(true));
    expect(within(region).getAllByRole('button', { name: 'Withdraw' })).toHaveLength(1); // the applied one cannot be withdrawn
  });
});

describe('FR-HRM-SSP-12 service requests', () => {
  it('lists my requests with their status and cancels one that is waiting', async () => {
    portal({}, [], [service(), service({ id: 's2', requestNo: 'SR-2026-00002', status: 'fulfilled', canCancel: false })]);
    show(<MyRequestsScreen />, shell(PERM));
    const region = await screen.findByRole('region', { name: 'My service requests' });
    expect(await within(region).findByText('In progress')).toBeTruthy();
    expect(within(region).getByText('Done')).toBeTruthy();
    expect(within(region).getByText('Your letter is ready under My letters.')).toBeTruthy();
    await userEvent.click(within(region).getByRole('button', { name: 'Cancel request' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/me/service-requests/s1/cancel'))).toBe(true));
  });

  it('asks for a request: a letter kind says a letter is made, and the kind and note are sent', async () => {
    portal();
    show(<MyRequestsScreen />, shell(PERM));
    await userEvent.click(await screen.findByRole('button', { name: 'New request' }));
    const send = await screen.findByRole('button', { name: 'Send request' });
    expect((send as HTMLButtonElement).disabled).toBe(true);
    await userEvent.click(screen.getByRole('button', { name: /What do you need/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Salary certificate' }));
    expect(await screen.findByText('A letter is made for you. You are told when it is ready.')).toBeTruthy();
    await userEvent.type(screen.getByRole('textbox', { name: /Note for HR/ }), 'For the bank');
    await userEvent.click(send);
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/me/service-requests'))).toBe(true));
    expect(sent.find((c) => c.method === 'POST')!.body).toMatchObject({ kind: 'salary_certificate', note: 'For the bank' });
  });

  it('shows the empty state, and HR sees the queue where a rejection needs a reason', async () => {
    portal({ '/api/hrm/service-requests/queue': () => json({ items: [{ id: 'q1', requestNo: 'SR-2026-00007', kind: 'other', status: 'submitted', employmentId: 'e2', employeeNo: 'E-2', note: 'Proof please', createdAt: '2026-11-20T10:00:00Z', rowVersion: 2 }] }) });
    show(<MyRequestsScreen />, shell([...PERM, 'hrm.service_requests.handle']));
    expect(await screen.findByText('No requests')).toBeTruthy();
    const queue = await screen.findByRole('region', { name: 'Requests waiting for HR' });
    await userEvent.click(within(queue).getByRole('button', { name: 'Reject' }));
    const dialog = await screen.findByRole('dialog');
    const reject = within(dialog).getByRole('button', { name: 'Reject' });
    expect((reject as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason for the employee/ }), 'Not possible');
    await userEvent.click(reject);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/service-requests/q1/status'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/q1/status'))!.body).toEqual({ status: 'rejected', reason: 'Not possible', rowVersion: 2 });
  });

  it('shows no queue to a person who may not work it, and the denied state', async () => {
    portal();
    show(<MyRequestsScreen />, shell(PERM));
    await screen.findByText('No requests');
    expect(screen.queryByRole('region', { name: 'Requests waiting for HR' })).toBeNull();
    cleanup();
    show(<MyRequestsScreen />, shell([]));
    expect(await screen.findByText('You do not have access to this page.')).toBeTruthy();
  });
});

describe('FR-HRM-SSP-07 out of office', () => {
  const delegation = (o: Record<string, unknown> = {}) => ({ id: 'd1', fromUserId: 'u1', toUserId: 'u2', toUserName: 'Sara Ahmed', from: '2026-12-01', to: '2026-12-10', validFrom: '2026-11-30T19:00:00Z', validTo: '2026-12-10T19:00:00Z', documentTypes: [], companyIds: [], reason: 'Leave', status: 'active', inForce: true, rowVersion: 1, ...o });
  const serveDelegations = (given: unknown[], received: unknown[] = []) => serve((method, url) => {
    if (url.includes('/api/iam/people-lookup')) return json([{ id: 'u2', displayName: 'Sara Ahmed', username: 'sara' }]);
    if (url.includes('/api/iam/me/delegations') && method === 'GET') return json({ given, received });
    return json(delegation(), 201);
  });
  const PERMS = ['iam.delegations.read', 'iam.delegations.create', 'iam.delegations.update'];

  it('lists what I handed over and what was handed to me, with the state of each', async () => {
    serveDelegations([delegation()], [delegation({ id: 'd2', fromUserId: 'u2', fromUserName: 'Sara Ahmed', toUserId: 'u1', toUserName: 'Me Myself', status: 'revoked', inForce: false })]);
    show(<MyDelegationScreen />, shell(PERMS));
    const given = await screen.findByRole('region', { name: 'I handed over' });
    expect(await within(given).findByText('Sara Ahmed')).toBeTruthy();
    expect(within(given).getByText('Active')).toBeTruthy();
    const received = screen.getByRole('region', { name: 'Handed over to me' });
    expect(within(received).getByText('Revoked')).toBeTruthy();
  });

  it('revokes one that has not ended, with a reason', async () => {
    serveDelegations([delegation()]);
    show(<MyDelegationScreen />, shell(PERMS));
    await userEvent.click(await screen.findByRole('button', { name: 'Revoke' }));
    const dialog = await screen.findByRole('dialog');
    const revoke = within(dialog).getByRole('button', { name: 'Revoke' });
    expect((revoke as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Back early');
    await userEvent.click(revoke);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/iam/me/delegations/d1/revoke'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/revoke'))!.body).toEqual({ reason: 'Back early' });
  });

  it('shows the denied state and the empty state', async () => {
    serveDelegations([]);
    show(<MyDelegationScreen />, shell(PERMS));
    expect(await screen.findByText('You have not handed your approvals to anyone.')).toBeTruthy();
    cleanup();
    show(<MyDelegationScreen />, shell([]));
    expect(await screen.findByText('You do not have access to this page.')).toBeTruthy();
  });
});

describe('FR-HRM-SSP-01 home tiles', () => {
  const home = (o: Record<string, unknown> = {}) => ({ employmentId: 'e1', employeeNo: 'E-1', firstName: 'Ali', today: '2026-12-01', openChangeRequests: 1, openServiceRequests: 2, ownBirthday: null, ownContractEnd: null, teamContractEnds: [], ...o });

  it('shows my open requests and, for a manager, the contracts of the team that end soon', async () => {
    serve(() => json(home({ teamContractEnds: [{ employmentId: 'e2', employeeNo: 'E-2', name: 'Sara Ahmed', date: '2026-12-20' }] })));
    show(<ul><MyRequestsWidget /><TeamEndsWidget /></ul>, shell(PERM));
    expect(await screen.findByText('3 requests of yours are open')).toBeTruthy();
    expect(await screen.findByText('1 contract in your team ends soon')).toBeTruthy();
    expect(screen.getByText('Sara Ahmed')).toBeTruthy();
  });

  it('shows no tile to a person with no employment or nothing to show', async () => {
    serve(() => problem('errors.hrm.me.no_employment', 404));
    show(<ul data-testid="tiles"><MyRequestsWidget /><TeamEndsWidget /></ul>, shell(PERM));
    await vi.waitFor(() => expect(sent.length).toBeGreaterThan(0));
    expect(within(screen.getByTestId('tiles')).queryAllByRole('listitem')).toHaveLength(0);
  });
});

describe('FR-HRM-SSP-08 texts', () => {
  it('every text is in English and Urdu', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    expect(Object.values(ur).every((v) => /\p{Script=Arabic}/u.test(v))).toBe(true);
  });
});
