// The keys page (S1.74d3; FR-ADM-SEC-04): versions and dates, never a key; a new key is asked with a reason where the installation allows it, and its progress is shown.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import KeysScreen from './access-keys';
import type { KeyRotation, KeysPage } from '../../api/access-keys';
import { json, shell, show } from './access-test-support';

const page = (extra: Partial<KeysPage> = {}): KeysPage => ({
  at: '2026-12-26T00:00:00Z', rotationDays: 365, fieldKeyRotationAllowed: true, fieldKeyRotation: null,
  keys: [{ purpose: 'field_values', version: 'v1', since: '2025-01-01T00:00:00Z', rotationDue: '2026-01-01T00:00:00Z', overdue: true, rotatedBy: 'tenant_admin', count: null },
    { purpose: 'audit_person_keys', version: 'per person', since: null, rotationDue: null, overdue: false, rotatedBy: 'not_rotated', count: 12 }], ...extra,
});
const rotation = (extra: Partial<KeyRotation> = {}): KeyRotation => ({ requestId: 'r1', requestStatus: 'approved', requestedAt: '2026-12-26T00:00:00Z', jobStatus: 'running', progressPct: 41.7, fromVersion: 1, toVersion: 2,
  reencrypted: null, keptLocked: null, keptUnreadable: null, columnsNotCovered: [], errorKey: null, nextTryAt: null, ...extra });

const sent: { url: string; body: unknown }[] = [];
function serve(answer: KeysPage) {
  sent.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (init?.method === 'POST') { sent.push({ url, body: JSON.parse(String(init.body)) }); return json({ status: 'pending' }, 202); }
    return json(answer);
  }));
}
const open = (permissions = ['iam.keys.read', 'iam.keys.rotate']) => show('/', '/', <KeysScreen />, shell(permissions));
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-ADM-SEC-04 encryption and keys', () => {
  it('shows what each key protects, that one is overdue, and sends the request for a new one with its reason', async () => {
    serve(page());
    open();
    const row = (await screen.findByText(/Protected field values/)).closest('tr')!;
    expect(within(row).getByText('v1')).toBeTruthy();
    expect(within(row).getByText('Overdue')).toBeTruthy();
    expect(screen.getByText('12 keys')).toBeTruthy();
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Ask for a new key' }));
    const dialog = screen.getByRole('alertdialog');
    expect(within(dialog).getByText(/A second administrator must approve/)).toBeTruthy();
    await user.type(within(dialog).getByRole('textbox'), 'Yearly change');
    await user.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    expect(await screen.findByText(/Nothing changes until a second person approves it/)).toBeTruthy();
    expect(sent).toEqual([{ url: '/api/iam/keys/field-key/rotation', body: { reason: 'Yearly change' } }]);
  });

  it('follows a running change and offers no second one; what kept the older key is said when it is finished', async () => {
    serve(page({ fieldKeyRotation: rotation() }));
    open();
    expect(await screen.findByText('41% done')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Ask for a new key' })).toBeNull();
    cleanup();
    serve(page({ fieldKeyRotation: rotation({ jobStatus: 'succeeded', reencrypted: 900, keptLocked: 2, keptUnreadable: 1 }) }));
    open();
    expect(await screen.findByText(/900 values have the new key. 2 values keep the older key./)).toBeTruthy();
    expect(screen.getByText(/1 value could not be opened/)).toBeTruthy();
  });

  it('M6: says that it waits to try again and why, and why it failed', async () => {
    serve(page({ fieldKeyRotation: rotation({ jobStatus: 'queued', errorKey: 'errors.keys.hosts_not_ready', nextTryAt: '2026-12-26T05:00:00Z' }) }));
    open();
    expect(await screen.findByText('Waiting to try again')).toBeTruthy();
    expect(screen.getByText(/Not every server holds the new key version yet.*Next try:/)).toBeTruthy();
    cleanup();
    serve(page({ fieldKeyRotation: rotation({ jobStatus: 'failed', errorKey: 'errors.keys.rotation_stopped' }) }));
    open();
    expect(await screen.findByText('Failed')).toBeTruthy();
    expect(document.querySelector('.erp-banner')!.textContent).not.toContain('errors.');
  });

  it('offers nothing where the provider hosts, without the right to change, and shows nothing without the right to read', async () => {
    serve(page({ fieldKeyRotationAllowed: false }));
    open();
    expect(await screen.findByText(/Your provider hosts this installation/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Ask for a new key' })).toBeNull();
    cleanup();
    serve(page());
    open(['iam.keys.read']);
    await screen.findByText('v1');
    expect(screen.queryByRole('button', { name: 'Ask for a new key' })).toBeNull();
    cleanup();
    open([]);
    expect(screen.queryByText('v1')).toBeNull();
  });
});
