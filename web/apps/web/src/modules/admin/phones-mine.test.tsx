// "My phones" (S1.99; FR-KRN-SYN-01, FR-HRM-MOB-28, R-3043): one's own phones, and removing one after the page said what that does and what it cannot do.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { DeviceLine } from '../../api/phones';
import MyPhonesScreen from './phones-mine';
import { json, shell, show } from './access-test-support';

const phone = (o: Partial<DeviceLine> = {}) => ({ id: 'p1', label: null, model: 'Pixel 9', platform: 'android', appVersion: '1.1.0', trustState: 'trusted', registeredAt: '2026-12-01T05:00:00Z', lastSeenAt: '2026-12-20T05:00:00Z', wipeConfirmedAt: null, ...o }) as DeviceLine;
let sent: { method: string; url: string; body: unknown }[] = [];
let reads = 0;
function serve(rows: () => DeviceLine[] | Response, write: () => Response | Promise<Response> = () => json({})) {
  sent = [];
  reads = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if ((init?.method ?? 'GET') === 'GET') { reads++; const a = rows(); return a instanceof Response ? a : json(a); }
    sent.push({ method: init?.method ?? '', url, body: init?.body ? JSON.parse(String(init.body)) : null });
    return write();
  }));
}
const open = (state: 'active' | 'read_only' | 'locked' = 'active') => { const s = shell(['iam.self.manage'], state === 'active'); show('/', '/', <MyPhonesScreen />, { ...s, capabilities: { ...s.capabilities, state } }); };
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('S1.99 FR-KRN-SYN-01 my phones', () => {
  it('lists the phones and removes one only after saying what removing does and what it cannot do', async () => {
    let rows = [phone({ id: 'p0', model: 'Old phone', trustState: 'revoked' }), phone()];
    serve(() => rows);
    open();
    const items = await screen.findAllByRole('listitem');
    expect(items[0]?.textContent).toContain('Pixel 9'); // phones in use first
    expect(screen.getByText('Removed. The app has not confirmed yet that it erased its data.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Remove Old phone' })).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Remove Pixel 9' }));
    const dialog = screen.getByRole('alertdialog');
    expect(within(dialog).getByText(/when it is opened there and next reaches the server/)).toBeTruthy();
    expect(within(dialog).getByText(/Until then the data stays on the phone/)).toBeTruthy();
    expect(sent).toEqual([]);
    rows = [phone({ trustState: 'revoked' })];
    await userEvent.click(within(dialog).getByRole('button', { name: 'Remove' }));
    await waitFor(() => expect(sent).toEqual([{ method: 'POST', url: '/api/iam/me/devices/p1/revoke', body: { reason: null } }]));
    expect(await screen.findByText('Pixel 9 is removed.')).toBeTruthy();
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Remove Pixel 9' })).toBeNull());
  });

  it('a lost answer is told as not known and the list is read again', async () => {
    serve(() => [phone()], () => Promise.reject(new TypeError('cut')));
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Remove Pixel 9' }));
    const before = reads;
    await userEvent.click(within(screen.getByRole('alertdialog')).getByRole('button', { name: 'Remove' }));
    expect(await screen.findByText(/not known whether the phone was removed/)).toBeTruthy();
    await waitFor(() => expect(reads).toBeGreaterThan(before));
  });

  it('when the answer was lost and the list shows the phone as removed, the question says so and only closes', async () => {
    let rows = [phone()];
    serve(() => rows, () => { rows = [phone({ trustState: 'revoked' })]; return Promise.reject(new TypeError('cut')); });
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Remove Pixel 9' }));
    const dialog = screen.getByRole('alertdialog');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Remove' }));
    expect(await within(dialog).findByText('Pixel 9 is removed.')).toBeTruthy();
    expect(within(dialog).queryByText(/not known/)).toBeNull();
    expect(within(dialog).queryByRole('button', { name: 'Remove' })).toBeNull();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Close' }));
    expect(screen.queryByRole('alertdialog')).toBeNull();
  });

  it('says an empty list, a failed read and a read-only customer', async () => {
    serve(() => []);
    open();
    expect(await screen.findByText('A phone appears here after you sign in to the app on it.')).toBeTruthy();
    cleanup();
    serve(() => new Response('{}', { status: 500 }));
    open();
    expect(await screen.findByRole('button', { name: /again/i })).toBeTruthy();
    cleanup();
    serve(() => [phone()]);
    open('read_only'); // a lost phone can still be removed
    expect((await screen.findByRole('button', { name: 'Remove Pixel 9' }) as HTMLButtonElement).disabled).toBe(false);
    cleanup();
    open('locked');
    expect((await screen.findByRole('button', { name: 'Remove Pixel 9' }) as HTMLButtonElement).disabled).toBe(true);
  });
});
