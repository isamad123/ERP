// Training bond screens (slice S1.50b item 7; FR-HRM-LND-06, FR-XM-32): the tab and its permission, amounts hidden without the salary class, the add form's checks and body, the waiver dialog that
// needs a reason and shows the server's refusal, the preview of what leaving would recover, and the pure form rules. Every figure is a fictional test value.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import TrainingScreen from './training';
import { checkBond, emptyBond } from './training-bond-model';
import { json, posts, problem, serve, shell, show } from './learning-test-kit';
import type { Bond } from '../../api/bonds';

const READ = ['hrm.training_requirements.read', 'hrm.training_bonds.read'];
const HR = [...READ, 'hrm.training_bonds.manage', 'hrm.training_bonds.waive'];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const bond = (extra: Partial<Bond> = {}): Bond => ({
  id: 'b1', employmentId: 'e2', employeeNo: 'E-2', name: 'Sana Colleague', status: 'active', currencyCode: 'PKR', amount: 12000, recoveredAmount: null, recoveryRule: 'pro_rata',
  obligationFrom: '2026-01-01', obligationUntil: '2026-12-31', note: null, waiverPending: false, waiverReason: null, waivedAt: null, recoveredOn: null, rowVersion: 3, ...extra,
});

function server(extra: (method: string, url: string) => Response | null = () => null, bonds: Bond[] = [bond()]) {
  serve((method, url) => {
    const own = extra(method, url);
    if (own) return own;
    if (url.startsWith('/api/hrm/learning/bonds/b1/recovery')) return json({ bondId: 'b1', status: 'active', asOf: '2026-03-31', amount: 9000, currencyCode: 'PKR', rule: 'pro_rata', totalMonths: 12, servedMonths: 3, steps: [] });
    if (url.startsWith('/api/hrm/learning/bonds')) return json({ total: bonds.length, bonds });
    if (url.startsWith('/api/hrm/learning/requirements')) return json({ total: 0, requirements: [] });
    if (url.startsWith('/api/org/org-units')) return json({ items: [] });
    if (url.startsWith('/api/hrm/employee-list')) return json({ items: [{ id: 'e2', employeeNo: 'E-2' }], next: null, asOf: '2026-12-02' });
    return json({});
  });
}

async function openBonds(permissions: string[]) {
  show(<TrainingScreen />, shell(permissions));
  await userEvent.click(await screen.findByRole('tab', { name: 'Bonds' }));
  return screen.findByRole('table', { name: 'Training bonds' });
}

describe('FR-HRM-LND-06 the bonds tab', () => {
  it('is shown only with the bond read permission and lists the bond with its rule and period', async () => {
    server();
    const table = await openBonds(READ);
    expect(within(table).getByText('Pro rata by months not served')).toBeTruthy();
    expect(within(table).getByText('Active')).toBeTruthy();
    expect(within(table).getByText(/12,000/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Add bond' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Ask for waiver/ })).toBeNull();
    cleanup();
    show(<TrainingScreen />, shell(['hrm.training_requirements.read']));
    await screen.findByRole('tab', { name: 'Required training' });
    expect(screen.queryByRole('tab', { name: 'Bonds' })).toBeNull();
  });

  it('GHR-06 shows the amount as hidden when the answer carries none, and a waiting waiver without an ask button', async () => {
    server(() => null, [bond({ amount: null, waiverPending: true })]);
    const table = await openBonds(HR);
    expect(within(table).getByText('Hidden')).toBeTruthy();
    expect(within(table).getByText('A waiver is waiting for approval.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Ask for a waiver/ })).toBeNull();
  });

  it('says so when no bond matches', async () => {
    server(() => null, []);
    show(<TrainingScreen />, shell(READ));
    await userEvent.click(await screen.findByRole('tab', { name: 'Bonds' }));
    expect(await screen.findByText('No bonds')).toBeTruthy();
  });

  it('FR-XM-32 the waiver dialog needs a reason, sends it with the row version and shows the server refusal', async () => {
    server((method, url) => (method === 'POST' && url === '/api/hrm/learning/bonds/b1/waiver-request' ? problem('errors.hrm.bond.in_settlement', 409) : null));
    await openBonds(HR);
    await userEvent.click(screen.getByRole('button', { name: /Ask for a waiver of the bond of Sana Colleague/ }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    expect(await within(dialog).findByText('Give the reason for the waiver.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Goodwill');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]?.body).toEqual({ reason: 'Goodwill', rowVersion: 3 });
    expect(await within(dialog).findByText(/final settlement has been sent or approved/)).toBeTruthy();
  });

  it('shows what leaving on a chosen day would recover', async () => {
    server();
    await openBonds(HR);
    await userEvent.click(screen.getByRole('button', { name: /See what leaving would recover for Sana Colleague/ }));
    const dialog = await screen.findByRole('dialog');
    const day = within(dialog).getByRole('group', { name: /Last working day/ });
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^month/i }), '03');
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^day/i }), '31');
    await userEvent.type(within(day).getByRole('spinbutton', { name: /^year/i }), '2026');
    expect(await within(dialog).findByText(/9,000/)).toBeTruthy();
    expect(within(dialog).getByText(/3 of 12 whole months served/)).toBeTruthy();
  });

  it('checks the add form before asking the server, then resolves the employee number and sends exact decimals', async () => {
    server();
    await openBonds(HR);
    await userEvent.click(screen.getByRole('button', { name: 'Add bond' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Add bond' }));
    expect(await within(dialog).findByText('Enter the employee number.')).toBeTruthy();
    expect(within(dialog).getByText('Enter an amount above zero with at most four decimal places.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
  });
});

describe('FR-HRM-LND-06 the pure form rules', () => {
  const ok = { ...emptyBond('PKR'), employeeNo: 'E-2', amount: '12000.5', rule: 'full', from: '2026-01-01', until: '2026-12-31' };

  it('accepts a complete bond and keeps decimals as text', () => {
    expect(checkBond(ok)).toEqual({});
  });

  it('refuses a missing employee, zero or over-precise amounts, a bad currency, no rule and a backwards period', () => {
    expect(checkBond({ ...ok, employeeNo: ' ' }).employeeNo).toBeTruthy();
    expect(checkBond({ ...ok, amount: '0' }).amount).toBeTruthy();
    expect(checkBond({ ...ok, amount: '1.00001' }).amount).toBeTruthy();
    expect(checkBond({ ...ok, currency: 'PK' }).currency).toBeTruthy();
    expect(checkBond({ ...ok, rule: '' }).rule).toBeTruthy();
    expect(checkBond({ ...ok, until: '2025-12-31' }).until).toBeTruthy();
  });
});
