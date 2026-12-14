// The HR workspace of slice S1.69b (FR-HRM-WSP-15 to -22): the queue's age and proof state, the workforce tiles (a tile the person has no right to is not drawn), the approvals alert and the phone
// support view, which shows the app version and last sync, never a location, and revokes only with the device-management permission.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { json, posts, serve, shell, show } from './leave-test-kit';
import { HrWorkspaceScreen } from './workspace';

const FUNCTIONS = json({ items: ['profile', 'change_requests', 'service_requests', 'delegation', 'team', 'team_requests', 'workspace_hr', 'workspace_payroll'].map((code) => ({ code, web: true })) });
const ITEMS = [
  { source: 'change_requests', kind: 'address', id: 'c1', employeeNo: 'E-2', subject: 'Sara Khan', owner: 'role:approver', ownerUserId: null, mine: false, due: null, status: 'submitted', link: '/approvals', action: 'open', since: '2026-12-10', detail: 'proof_missing', ageDays: 4 },
  { source: 'leave_requests', kind: 'leave', id: 'l1', employeeNo: 'E-3', subject: null, owner: 'role:approver', ownerUserId: null, mine: false, due: '2026-12-20', status: 'submitted', link: '/approvals', action: 'open', since: '2026-12-14', detail: null, ageDays: 0 },
];
const TILES = {
  headcount: { total: 120, link: '/people/employees' },
  attendance: { asOf: '2026-12-14T05:00:00Z', headcount: 118, present: 100, late: 5, absent: 8, onLeave: 5, onDuty: 0, notYetPunched: 0, link: '/time/dashboard' },
  leave: { waiting: 7, link: '/approvals' }, exceptions: { open: 3, link: '/time/exceptions' }, requests: { service: 2, change: 1 },
};
const SUMMARY = { total: 4, overdue: 2, escalated: 1, delegated: 0, bulkEnabled: false, documentTypes: [], ages: [] };
const DEVICE = { id: 'd1', userId: 'u2', userName: 'Sara', platform: 'android', appVersion: '1.1.4', osVersion: '15', model: 'Pixel', label: null, trustState: 'trusted', riskSignals: [], riskFlaggedAt: null, registeredAt: '2026-11-01T05:00:00Z', lastSeenAt: '2026-12-13T05:00:00Z', lastSyncAt: '2026-12-13T04:30:00Z', clockSkewSeconds: null, trustDecidedAt: null, revokedAt: null, revokedReason: null, wipeRequestedAt: null, wipeConfirmedAt: null, isCurrent: false, pendingTrustRequestId: null };

function hr(tiles: unknown = TILES) {
  serve((method, url) => {
    if (url.includes('/api/hrm/me/functions')) return FUNCTIONS;
    if (url.includes('/api/hrm/workspaces/hr/workforce')) return json(tiles);
    if (url.includes('/api/hrm/workspaces/')) return json({ workspace: 'hr', page: 1, pageSize: 25, total: 2, sources: [{ code: 'change_requests', total: 1 }, { code: 'leave_requests', total: 1 }], items: ITEMS });
    if (url.includes('/api/wf/inbox/summary')) return json(SUMMARY);
    if (url.includes('/api/hrm/employee-list')) return json({ items: [{ id: 'e2', employeeNo: 'E-2', companyId: 'c', personId: 'p', status: 'active' }], next: null, asOf: '2026-12-14' });
    if (url.includes('/api/hrm/employments/e2')) return json({ id: 'e2', userRef: 'u2', employeeNo: 'E-2', status: 'active' });
    if (url.includes('/api/iam/devices/d1/revoke') && method === 'POST') return json(undefined, 204);
    if (url.includes('/api/iam/devices')) return json({ items: [DEVICE], next: null });
    return json({});
  });
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('S1.69b the HR workspace', () => {
  it('shows each waiting item with its age and, for a change that carries proof, whether the proof is there', async () => {
    hr();
    show(<HrWorkspaceScreen />, shell(['hrm.workspace.hr']));
    const table = await screen.findByRole('table');
    expect(within(table).getByText('4 days')).toBeTruthy();
    expect(within(table).getByText('today')).toBeTruthy();
    expect(within(table).getByText('Proof missing')).toBeTruthy();
    expect(within(table).getByText('Leave request')).toBeTruthy();
  });

  it('draws the tiles the server gave and leaves out one it did not (a tile is absent, never zero)', async () => {
    hr({ ...TILES, exceptions: null, requests: null });
    show(<HrWorkspaceScreen />, shell(['hrm.workspace.hr']));
    const tiles = await screen.findByRole('region', { name: 'Your people today' });
    expect(within(tiles).getByRole('link', { name: /120 People/ })).toBeTruthy();
    expect(within(tiles).getByRole('link', { name: /100 Present today/ })).toBeTruthy();
    expect(within(tiles).getByText('5 late, 8 absent, 5 on leave')).toBeTruthy();
    expect(within(tiles).getByRole('link', { name: /7 Leave requests waiting/ })).toBeTruthy();
    expect(within(tiles).queryByText('Open attendance exceptions')).toBeNull();
    expect(within(tiles).queryByText('Requests waiting')).toBeNull();
  });

  it('warns about approvals past their time limit or escalated, with a link to the approvals', async () => {
    hr();
    show(<HrWorkspaceScreen />, shell(['hrm.workspace.hr', 'wf.workflow_tasks.read']));
    expect(await screen.findByText('3 approvals need attention')).toBeTruthy();
    expect(screen.getByText(/2 past their time limit, 1 escalated to you/)).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Open the approvals' }).getAttribute('href')).toBe('/approvals');
  });

  it('the phone support view looks an employee up, shows version and last sync and no location, and revokes only with the manage permission', async () => {
    hr();
    show(<HrWorkspaceScreen />, shell(['hrm.workspace.hr', 'iam.devices.read', 'iam.devices.manage']));
    await userEvent.type(await screen.findByRole('textbox', { name: 'Employee number' }), 'E-2');
    await userEvent.click(screen.getByRole('button', { name: 'Look up' }));
    expect(await screen.findByText('App version 1.1.4')).toBeTruthy();
    expect(screen.getByText(/Last sync/)).toBeTruthy();
    expect(document.body.textContent ?? '').not.toMatch(/latitude|longitude|coordinates/i);
    await userEvent.click(screen.getByRole('button', { name: 'Revoke' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.includes('/api/iam/devices/d1/revoke'))).toBe(true));
  });

  it('shows the phone view to nobody without the device read permission and offers no revoke without the manage permission', async () => {
    hr();
    show(<HrWorkspaceScreen />, shell(['hrm.workspace.hr']));
    await screen.findByRole('table');
    expect(screen.queryByRole('textbox', { name: 'Employee number' })).toBeNull();
    cleanup();
    hr();
    show(<HrWorkspaceScreen />, shell(['hrm.workspace.hr', 'iam.devices.read']));
    await userEvent.type(await screen.findByRole('textbox', { name: 'Employee number' }), 'E-2');
    await userEvent.click(screen.getByRole('button', { name: 'Look up' }));
    await screen.findByText('App version 1.1.4');
    expect(screen.queryByRole('button', { name: 'Revoke' })).toBeNull();
  });
});
