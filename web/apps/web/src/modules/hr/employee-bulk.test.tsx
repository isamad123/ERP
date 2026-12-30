// Slice S1.87b: one pay group for many employees (FR-HRM-EMP-12, FR-HRM-PAY-01, R-2590 to R-2595): what the page asks of the server, who would change by name, the approval of a second person, the change in parts, and
// what the approver sees.
import { Suspense } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import { COMPANY, json, posts, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import { approvalCardFor } from '../kernel/approval-cards';
import '../hrm';
import EmployeesScreen from './employees';

const MAKER = ['hrm.employments.read', 'hrm.pay_groups.read', 'org.org_units.read', 'hrm.bulk_updates.read', 'hrm.bulk_updates.create', 'hrm.bulk_updates.apply', 'hrm.bulk_update_items.read'];
const GROUP = { id: 'g1', companyId: COMPANY, code: 'MONTHLY', nameI18n: { en: 'Monthly staff' }, frequency: 'monthly', currency: 'PKR', isActive: true };
const batch = (o: Record<string, unknown> = {}) => ({
  id: 'b1', companyId: COMPANY, fieldCode: 'pay_group_id', newValue: 'g1', kind: 'transfer', reasonCode: 'business_need', reason: null, effectiveDate: '2026-12-01', status: 'draft',
  plannedCount: 1, unchangedCount: 0, blockedCount: 1, appliedCount: 0, failedCount: 0, rolledBackCount: 0, changedSinceCount: 0, createdAt: '2026-12-20T08:00:00Z', rowVersion: 1, ...o,
});
const ITEMS = [
  { id: 'i1', bulkUpdateId: 'b1', employmentId: 'e1', status: 'planned', oldValue: null, message: null },
  { id: 'i2', bulkUpdateId: 'b1', employmentId: 'e2', status: 'blocked', oldValue: null, message: 'errors.hrm.bulk.item_before_joining' },
];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function bulkServer(state: { batch: ReturnType<typeof batch> }, extra: (method: string, url: string) => Response | null = () => null) {
  serve((method, url) => {
    const own = extra(method, url);
    if (own) return own;
    if (url.startsWith('/api/hrm/pay-groups')) return json({ items: [GROUP], next: null });
    if (url.startsWith('/api/org/org-units')) return json({ items: [{ id: 'u1', companyId: COMPANY, code: 'FIN', nameI18n: { en: 'Finance' }, isActive: true }], next: null });
    if (method === 'POST' && url === '/api/hrm/bulk-updates') return json({ id: 'b1' }, 201);
    if (url.startsWith('/api/hrm/bulk-updates/b1')) return json(state.batch);
    if (url.startsWith('/api/hrm/bulk-updates')) return json({ items: [batch({ id: 'b0', fieldCode: 'title', newValue: 'Officer' }), state.batch], next: null });
    if (url.startsWith('/api/hrm/bulk-update-items')) return json({ items: ITEMS, next: null });
    if (url.startsWith('/api/hrm/employee-list')) return json({ items: [{ id: 'e1', employeeNo: 'E-0001', person: { firstName: 'Ali', lastName: 'Khan' } }], next: null });
    return json({ items: [], next: null });
  });
}
const open = (permissions: string[], path: string) => show(<Routes><Route path="/people/employees/*" element={<EmployeesScreen />} /></Routes>, shell(permissions), `/people/employees${path}`);
const pick = async (name: RegExp, option: string | RegExp) => {
  const found = await screen.findAllByRole('button', { name });
  const label = (b: HTMLElement) => (b.getAttribute('aria-labelledby') ?? '').split(' ').map((i) => document.getElementById(i)?.textContent ?? '').join(' ') || (b.textContent ?? '');
  await userEvent.click((found.length === 1 ? found[0] : found.find((b) => !/What changes/.test(label(b)))) as HTMLElement);
  await userEvent.click(await screen.findByRole('option', { name: option }));
};

describe('S1.87b FR-HRM-EMP-12 FR-HRM-PAY-01 one pay group for many employees', () => {
  it('asks for a pay group and a day, sends who has no pay group, and shows by name who would change and who cannot with the reason', async () => {
    bulkServer({ batch: batch() });
    open(MAKER, '/bulk');
    await userEvent.click(await screen.findByRole('button', { name: 'Show who would change' }));
    expect(posts()).toHaveLength(0);
    await pick(/Pay group/, /Monthly staff/);
    const from = within(screen.getByRole('group', { name: /^From/ }));
    for (const [part, text] of [['month', '12'], ['day', '1'], ['year', '2026']] as const) { await userEvent.click(from.getByRole('spinbutton', { name: new RegExp(`^${part}`, 'i') })); await userEvent.keyboard(text); }
    await userEvent.click(screen.getByRole('button', { name: 'Show who would change' }));
    const people = await screen.findByRole('table', { name: 'Who is changed' });
    expect(posts()[0]!.body).toEqual({ companyId: COMPANY, field: 'payGroupId', value: 'g1', kind: 'transfer', reasonCode: 'business_need', effectiveDate: '2026-12-01', selection: { mode: 'filter', filter: { withoutPayGroup: true } } });
    expect(within(people).getByRole('row', { name: /Ali Khan.*E-0001.*No pay group.*Will change/ })).toBeTruthy();
    expect(within(people).getByRole('row', { name: /A person you may not see.*Not changed: / })).toBeTruthy();
    expect(screen.getAllByText(/Monthly staff/).length).toBeGreaterThan(0);
  });

  it('never asks for everybody at once: without a unit and without the "no pay group" choice nothing is sent', async () => {
    bulkServer({ batch: batch() });
    open(MAKER, '/bulk');
    await pick(/Pay group/, /Monthly staff/);
    await userEvent.click(screen.getByRole('checkbox', { name: 'Only people without a pay group' }));
    await userEvent.click(screen.getByRole('button', { name: 'Show who would change' }));
    expect(await screen.findByText('Choose a unit, or only people without a pay group.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
  });

  it('G3 B2 changes another field with pickers: the unit, by the people of one unit', async () => {
    bulkServer({ batch: batch() });
    open(MAKER, '/bulk');
    await pick(/What changes/, 'Unit');
    await pick(/New unit/, /Finance/);
    await userEvent.click(screen.getByRole('button', { name: 'Show who would change' }));
    expect(await screen.findByText('Choose a unit or a manager, so that not everybody is changed by accident.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
  });

  it('lists the changes of every field and opens one', async () => {
    bulkServer({ batch: batch({ status: 'applied', plannedCount: 0, appliedCount: 3, blockedCount: 0 }) });
    open(MAKER, '/bulk');
    const list = await screen.findByRole('table', { name: 'Earlier changes' });
    expect(within(list).getAllByRole('row')).toHaveLength(3);
    expect(within(list).getAllByRole('link')[0]?.getAttribute('href')).toBe('/people/employees/bulk/b1');
    expect(within(list).getByText('Applied')).toBeTruthy();
  });

  it('FR-XM-32 sends for approval, applies only what was approved, and goes on until nobody is left', async () => {
    const state = { batch: batch() };
    let left = 120;
    bulkServer(state, (method, url) => {
      if (method !== 'POST') return null;
      if (url.endsWith('/submit')) { state.batch = batch({ status: 'pending_approval' }); return json({ status: 'pending_approval' }, 202); }
      if (url.endsWith('/apply')) { left = Math.max(0, left - 50); if (left === 0) state.batch = batch({ status: 'applied', plannedCount: 0, appliedCount: 120 }); return json({ status: 'applying', remaining: left }); }
      return null;
    });
    open(MAKER, '/bulk/b1');
    await userEvent.click(await screen.findByRole('button', { name: 'Send for approval' }));
    expect(await screen.findByText(/Another HR administrator decides under Approvals/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Apply the change' })).toBeNull();
    cleanup();
    state.batch = batch({ status: 'approved', plannedCount: 120 });
    open(MAKER, '/bulk/b1');
    await userEvent.click(await screen.findByRole('button', { name: 'Apply the change' }));
    expect(await screen.findByRole('button', { name: 'Change back' })).toBeTruthy();
    expect(sent.filter((c) => c.url.endsWith('/apply'))).toHaveLength(3);
  });

  it('shows a refusal in the server words and asks only as often as it takes to try everybody once', async () => {
    const state = { batch: batch({ status: 'approved', plannedCount: 60 }) };
    let refuse = true;
    bulkServer(state, (method, url) => (method === 'POST' && url.endsWith('/apply') ? (refuse ? problem('errors.data.concurrency') : json({ status: 'applying', remaining: 7 })) : null));
    open(MAKER, '/bulk/b1');
    await userEvent.click(await screen.findByRole('button', { name: 'Apply the change' }));
    await waitFor(() => expect(document.querySelector('.erp-banner')).toBeTruthy());
    refuse = false;
    await userEvent.click(screen.getByRole('button', { name: 'Apply the change' }));
    await waitFor(() => expect(sent.filter((c) => c.url.endsWith('/apply'))).toHaveLength(3));
  });

  it('changing back is asked with a day and waits for a second person too', async () => {
    const state = { batch: batch({ status: 'applied', plannedCount: 0, appliedCount: 2 }) };
    bulkServer(state, (method, url) => { if (method !== 'POST' || !url.endsWith('/rollback')) return null; state.batch = batch({ status: 'rollback_pending', appliedCount: 2 }); return json({ status: 'rollback_pending' }, 202); });
    open(MAKER, '/bulk/b1');
    await userEvent.click(await screen.findByRole('button', { name: 'Change back' }));
    await userEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Send for approval' }));
    expect(await screen.findByText('Change back waits for approval')).toBeTruthy();
    expect(posts()[0]!.body).toEqual({ reasonCode: 'business_need' });
  });

  it('R-2635 a way back from a day payroll covers is refused with the first possible day', async () => {
    bulkServer({ batch: batch({ status: 'applied', plannedCount: 0, appliedCount: 2 }) }, (method, url) => (method === 'POST' && url.endsWith('/rollback')
      ? json({ title: 'errors.hrm.pay.group_paid_elsewhere', status: 409, possibleFrom: '2027-02-01' }, 409) : null));
    open(MAKER, '/bulk/b1');
    await userEvent.click(await screen.findByRole('button', { name: 'Change back' }));
    await userEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Send for approval' }));
    expect(await screen.findByText(/already covers days.*First possible day: 1 Feb(ruary)? 2027/)).toBeTruthy();
  });

  it('R-2630 R-2631 R-2632 shows the value a change replaced, the first possible day, and who could not be changed back yet, with the button for another try', async () => {
    const state = { batch: batch({ status: 'rolling_back', plannedCount: 0, appliedCount: 60 }) };
    const items = [
      { id: 'i1', bulkUpdateId: 'b1', employmentId: 'e1', status: 'applied', oldValue: null, replacedAt: '2026-12-21T08:00:00Z', replacedValue: 'g1', message: 'errors.hrm.pay.group_open_run' },
      { id: 'i2', bulkUpdateId: 'b1', employmentId: 'e2', status: 'blocked', oldValue: null, message: 'errors.hrm.pay.group_paid_elsewhere', possibleFrom: '2027-01-01' },
      { id: 'i3', bulkUpdateId: 'b1', employmentId: 'e3', status: 'applied', oldValue: null, message: null },
    ];
    bulkServer(state, (method, url) => {
      if (url.startsWith('/api/hrm/bulk-update-items')) return json({ items, next: null });
      if (method !== 'POST' || !url.endsWith('/rollback')) return null;
      if (posts().length === 2) state.batch = batch({ status: 'rolled_back', plannedCount: 0, rolledBackCount: 60 });
      return json({ status: 'rolling_back', remaining: posts().length === 2 ? 0 : 10 });
    });
    open(MAKER, '/bulk/b1');
    expect(await screen.findByRole('row', { name: /Ali Khan.*Monthly staff.*Not changed back: .*not finished/ })).toBeTruthy();
    expect(screen.getByRole('row', { name: /No pay group.*Not changed: .*First possible day: 1 Jan(uary)? 2027/ })).toBeTruthy();
    expect(screen.getByRole('row', { name: /No pay group Changed$/ })).toBeTruthy();
    expect(screen.getByText(/Some people were not changed/)).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Change everybody back' }));
    await waitFor(() => expect(screen.queryByText(/Some people were not changed/)).toBeNull());
    expect(posts()).toHaveLength(2);
    expect(posts()[0]!.body).toEqual({ limit: 50 });
  });

  it('a reader gets no buttons, and without the permission the page says so and asks nothing', async () => {
    bulkServer({ batch: batch({ status: 'approved' }) });
    open(['hrm.employments.read', 'hrm.bulk_updates.read'], '/bulk/b1');
    await screen.findByText('Approved, not applied yet');
    expect(screen.queryByRole('button', { name: /Apply|Cancel|Send/ })).toBeNull();
    cleanup();
    bulkServer({ batch: batch() });
    open(['hrm.employments.read'], '/bulk');
    expect(await screen.findByText('You may not see these changes.')).toBeTruthy();
    expect(sent.filter((c) => c.url.includes('bulk'))).toHaveLength(0);
  });

  it('R-2594 the approver of the change and of its way back sees the pay group and the people by name', async () => {
    for (const type of ['hrm.bulk_update', 'hrm.bulk_update_rollback']) {
      bulkServer({ batch: batch({ status: type.endsWith('rollback') ? 'rollback_pending' : 'pending_approval' }) });
      const Card = approvalCardFor(type)!;
      show(<Suspense fallback={null}><Card documentType={type} documentId="b1" companyId={COMPANY} instanceId="w1" requesterUserId="u2" /></Suspense>, shell(MAKER));
      expect(await screen.findByRole('row', { name: /Ali Khan.*Will change/ })).toBeTruthy();
      expect(await screen.findByText(/Monthly staff/)).toBeTruthy();
      expect(screen.queryAllByText(/everybody returns to what stands under Before/)).toHaveLength(type.endsWith('rollback') ? 1 : 0);
      cleanup();
    }
  });
});
