// The Phones tab of the user record (slice S1.61a; FR-KRN-SYN-01, FR-HRM-MOB-24, MOB-25, MOB-28): the person's phones with their state, flagged risk
// signals and the erase command; each decision asks for a reason, states its effect and sends it; a trust waiting for a second administrator says so;
// without the right to manage, no decision is offered. The installation identifier is never shown (the server never sends it).
import { afterEach, describe, expect, it, vi } from 'vitest';
import PHONES from '../../../../../../tests/WebAnswers/phones.json';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import type { DeviceLine } from '../../api/phones';
import { ShellValueProvider } from '../../shell/context';
import { shell } from './access-test-support';
import { UserPhones } from './users-phones';

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const phone = (id: string, extra: Partial<DeviceLine> = {}): DeviceLine => ({
  id, userId: 'u1', userName: 'Ali Raza', platform: 'android', appVersion: '1.4.0', osVersion: '14', model: 'Pixel 8', label: `Phone ${id}`, trustState: 'trusted', riskSignals: [],
  riskFlaggedAt: null, registeredAt: '2026-12-01T05:00:00Z', lastSeenAt: '2026-12-12T05:00:00Z', lastSyncAt: null, clockSkewSeconds: 3, trustDecidedAt: null, revokedAt: null,
  revokedReason: null, wipeRequestedAt: null, wipeConfirmedAt: null, isCurrent: false, pendingTrustRequestId: null, ...extra,
});

function serve(items: DeviceLine[], posted: { url: string; body: unknown }[], decision?: unknown) {
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if ((init?.method ?? 'GET') !== 'GET') {
      posted.push({ url: url.split('?')[0] ?? url, body: init?.body ? JSON.parse(String(init.body)) : null });
      return decision ? json(decision, 202) : new Response(null, { status: 204 });
    }
    return json({ items, next: null });
  }));
}

function show(canManage = true, language: 'en' | 'ur' = 'en', state: 'active' | 'read_only' | 'locked' = 'active') {
  const value = shell([], state === 'active');
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <I18nRoot locale={language}>
      <QueryClientProvider client={client}>
        <ToastProvider>
          <ShellValueProvider value={{ ...value, capabilities: { ...value.capabilities, state } }}><UserPhones userId="u1" userName="Ali Raza" canManage={canManage} /></ShellValueProvider>
        </ToastProvider>
      </QueryClientProvider>
    </I18nRoot>,
  );
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('S1.61a FR-HRM-MOB-28 the Phones tab', () => {
  it('lists the phones with their state, the flagged signals and the erase command, and offers only the allowed decisions', async () => {
    serve([
      phone('a', { trustState: 'pending', riskSignals: ['rooted'], riskFlaggedAt: '2026-12-12T05:00:00Z' }),
      phone('b', { trustState: 'revoked', revokedAt: '2026-12-10T05:00:00Z', wipeRequestedAt: '2026-12-10T05:00:00Z' }),
    ], []);
    show();
    const first = await screen.findByTestId('phone-a');
    expect(within(first).getByText('Waiting for approval')).toBeTruthy();
    expect(within(first).getByText(/Flagged for review: rooted/)).toBeTruthy();
    expect(within(first).getAllByRole('button').map((b) => b.textContent)).toEqual(['Trust', 'Block', 'Revoke']);
    const revoked = screen.getByTestId('phone-b');
    expect(within(revoked).getByText(/Data erase requested/)).toBeTruthy();
    expect(within(revoked).queryAllByRole('button')).toHaveLength(0); // revoked is final
  });

  it('G22 FR-KRN-SYN-12 FR-HRM-MOB-25 with the real answer of the server a waiting and a blocked phone can be trusted, one whose request waits cannot', async () => {
    serve(PHONES.items as DeviceLine[], []);
    show();
    const offered = async (find: (d: (typeof PHONES.items)[number]) => boolean) => {
      const card = await screen.findByTestId(`phone-${PHONES.items.find(find)?.id}`);
      return { waits: within(card).queryByText('A request to trust it waits for a second administrator') !== null, buttons: within(card).queryAllByRole('button').map((b) => b.textContent) };
    };
    expect(await offered((d) => d.trustState === 'pending' && d.pendingTrustRequestId === null)).toEqual({ waits: false, buttons: ['Trust', 'Block', 'Revoke'] });
    expect(await offered((d) => d.trustState === 'blocked')).toEqual({ waits: false, buttons: ['Trust', 'Revoke'] });
    expect(await offered((d) => d.pendingTrustRequestId !== null)).toEqual({ waits: true, buttons: ['Block', 'Revoke'] });
    expect(await offered((d) => d.trustState === 'revoked')).toEqual({ waits: false, buttons: [] });
  });

  it('revoking asks for a reason, states that the data is erased and sends the decision', async () => {
    const posted: { url: string; body: unknown }[] = [];
    serve([phone('a')], posted);
    show();
    await userEvent.click(within(await screen.findByTestId('phone-a')).getByRole('button', { name: 'Revoke' }));
    const dialog = await screen.findByRole('alertdialog');
    expect(within(dialog).getByText(/erases its data when it is opened and next reaches the server/)).toBeTruthy();
    await userEvent.type(within(dialog).getByRole('textbox'), 'stolen');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Revoke and erase' }));
    await waitFor(() => expect(posted).toEqual([{ url: '/api/iam/devices/a/revoke', body: { reason: 'stolen' } }]));
  });

  it('S1.99: with a read-only licence a phone can be blocked and revoked but not trusted; with a locked one nothing is offered', async () => {
    serve([phone('a', { trustState: 'pending' })], []);
    show(true, 'en', 'read_only');
    expect(within(await screen.findByTestId('phone-a')).getAllByRole('button').map((b) => b.textContent)).toEqual(['Block', 'Revoke']);
    cleanup();
    show(true, 'en', 'locked');
    expect(within(await screen.findByTestId('phone-a')).queryAllByRole('button')).toHaveLength(0);
  });

  it('a trust that waits for a second administrator says so', async () => {
    serve([phone('a', { trustState: 'pending' })], [], { outcome: 'pending', requestId: 'r1' });
    show();
    await userEvent.click(within(await screen.findByTestId('phone-a')).getByRole('button', { name: 'Trust' }));
    const dialog = await screen.findByRole('alertdialog');
    await userEvent.type(within(dialog).getByRole('textbox'), 'known phone');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Trust' }));
    expect(await screen.findByText('Waiting for a second administrator.')).toBeTruthy();
  });

  it('without the right to manage no decision is offered; an empty list says how phones appear; Urdu texts are there', async () => {
    serve([phone('a', { trustState: 'pending' })], []);
    show(false);
    expect(within(await screen.findByTestId('phone-a')).queryAllByRole('button')).toHaveLength(0);
    cleanup();
    serve([], []);
    show(true, 'ur');
    expect(await screen.findByText('کوئی فون رجسٹر نہیں')).toBeTruthy();
  });
});
