// The console's push relay page (slice S1.77a Build item 3; R-771, R-778): the relay's status says plainly when a setting is not set (the relay refuses),
// the licences show their counts, limits and last refusal, a licence's page shows its keys, 14 days as a table and 7 days of outcomes; the actions are offered
// only with platform.push_relay.manage, an unblock waits for a second admin on the requests page, and refusals are shown in the server's words.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import type { PushRelayDetail, PushRelayLicence, PushRelayOverview, PushRelayWindow } from './api';
import { SessionContext, type SessionValue } from './ConsoleApp';
import PushRelayPage from './push-relay';
import './console-messages';

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const licence = (extra: Partial<PushRelayLicence> = {}): PushRelayLicence => ({
  id: 'l1', licenceCode: 'ACME-ONPREM', status: 'active', licenceVersion: 3, mobileApps: true, licenceEndsOn: '2027-06-30', licenceCheckedAt: '2026-12-14T04:00:00Z',
  ratePerMinute: null, ratePerDay: null, limitPerMinute: 60, limitPerDay: 5000, blockedAt: null, blockedBy: null, blockReason: null, activeKeys: 1, sentToday: 42,
  refusedToday: 3, lastRefusalCode: 'rate_limited', lastRefusalAt: '2026-12-14T05:00:00Z', lastUsedAt: '2026-12-14T05:30:00Z', ...extra,
});

const win = (extra: Partial<PushRelayWindow> = {}): PushRelayWindow => ({
  id: 'w1', licenceCode: 'NEWCO-ONPREM', state: 'open', openedAt: '2026-12-14T06:00:00Z', closesAt: '2026-12-15T06:00:00Z', openedBy: 'ops@vendor.example',
  reason: 'New server', usedAt: null, usedKeyId: null, closedAt: null, closedBy: null, ...extra,
});

const overview = (extra: Partial<PushRelayOverview> = {}): PushRelayOverview => ({
  enabled: true, providerConfigured: true, ratePerMinute: 60, ratePerDay: 5000, nonceWindowSeconds: 300, deliveryRetentionDays: 30, licences: [licence()], openWindows: [], ...extra,
});

const detail = (extra: Partial<PushRelayDetail> = {}, l: Partial<PushRelayLicence> = {}): PushRelayDetail => ({
  licence: licence(l),
  installations: [
    { id: 'k1', keyId: 'key-new', state: 'active', fingerprint: 'ab12cd', registeredAt: '2026-12-01T00:00:00Z', replacesKeyId: 'key-old', retiresAt: null, revokedAt: null,
      revokedBy: null, revokeReason: null, lastUsedAt: '2026-12-14T05:30:00Z' },
    { id: 'k0', keyId: 'key-old', state: 'revoked', fingerprint: 'ff00ee', registeredAt: '2026-06-01T00:00:00Z', replacesKeyId: null, retiresAt: null, revokedAt: '2026-12-02T00:00:00Z',
      revokedBy: 'ops@vendor.example', revokeReason: 'leaked', lastUsedAt: null },
  ],
  days: [{ day: '2026-12-13', sent: 40, refused: 1 }, { day: '2026-12-14', sent: 42, refused: 3 }],
  outcomes: [{ outcome: 'delivered', count: 80 }, { outcome: 'unregistered', count: 2 }],
  openUnblockRequestId: null,
  windows: [],
  ...extra,
});

interface Sent { method: string; path: string; body: Record<string, unknown> | null }
const sent: Sent[] = [];

function serve(answers: { overview?: Response | PushRelayOverview; detail?: Response | PushRelayDetail; post?: Response }) {
  sent.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    sent.push({ method, path, body: typeof init?.body === 'string' ? JSON.parse(init.body) as Record<string, unknown> : null });
    const reply = (value: Response | object | undefined) => (value instanceof Response ? value : json(value ?? {}));
    if (method === 'POST') return reply(answers.post ?? json({ detail: null, requestId: null }));
    if (path === '/api/platform/push-relay') return reply(answers.overview);
    if (path.startsWith('/api/platform/push-relay/licences/')) return reply(answers.detail);
    return json({ title: 'errors.platform.not_found' }, 404);
  }));
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function show(path: string, permissions: string[]) {
  const session: SessionValue = {
    status: 'signedIn', ended: false, signedIn: async () => undefined, signOut: async () => undefined,
    me: { id: 'p1', email: 'p1@vendor.example', displayName: 'P One', role: 'platform_admin', permissions, idleTimeoutMinutes: 15 },
    can: (permission: string) => permissions.includes(permission),
  };
  return render(
    <MemoryRouter initialEntries={[path]}><I18nRoot locale="en"><ToastProvider><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <SessionContext.Provider value={session}>
        <Routes>
          <Route path="/push-relay" element={<PushRelayPage />} />
          <Route path="/push-relay/:id" element={<PushRelayPage />} />
        </Routes>
      </SessionContext.Provider>
    </QueryClientProvider></ToastProvider></I18nRoot></MemoryRouter>,
  );
}

const READ = ['platform.push_relay.read'];
const MANAGE = ['platform.push_relay.read', 'platform.push_relay.manage'];

describe('the push relay page', () => {
  it('lists the licences with their counts, limits in force and last refusal, and says the relay is ready', async () => {
    serve({ overview: overview() });
    show('/push-relay', READ);
    const table = await screen.findByRole('table', { name: 'Licences using the relay' });
    const row = within(table).getByRole('row', { name: /ACME-ONPREM/ });
    expect(within(row).getByText('Active')).toBeTruthy();
    expect(within(row).getByText('Version 3')).toBeTruthy();
    expect(within(row).getByText('42 sent, 3 refused')).toBeTruthy();
    expect(within(row).getByText('Per minute: 60')).toBeTruthy();
    expect(within(row).getByText('Over the limit')).toBeTruthy();
    expect(within(row).getByRole('link', { name: 'Open licence ACME-ONPREM' }).getAttribute('href')).toBe('/push-relay/l1');
    expect(screen.getByText('The relay is switched on, has a notification provider and every setting is set.')).toBeTruthy();
  });

  it('warns that the relay refuses when it is off, has no provider or a setting is not set, and shows a limit not set as such', async () => {
    serve({ overview: overview({ enabled: false, providerConfigured: false, ratePerDay: null, licences: [licence({ limitPerDay: null })] }) });
    show('/push-relay', READ);
    expect(await screen.findByText('The relay refuses notifications')).toBeTruthy();
    expect(screen.getByText('The relay is switched off on this host.')).toBeTruthy();
    expect(screen.getByText('No notification provider is set up on this host.')).toBeTruthy();
    expect(screen.getByText('Notifications per day for each licence: not set, the relay refuses.')).toBeTruthy();
    expect(screen.getAllByText('Not set, the relay refuses').length).toBeGreaterThan(0);
    expect(screen.getByText('Per day: Not set, the relay refuses')).toBeTruthy();
  });

  it('shows an empty state, and a refusal for a role without the page', async () => {
    serve({ overview: overview({ licences: [] }) });
    show('/push-relay', READ);
    expect(await screen.findByText('No licence has registered with the relay yet.')).toBeTruthy();
    cleanup();
    serve({ overview: json({ title: 'errors.platform.forbidden' }, 403) });
    show('/push-relay', READ);
    expect(await screen.findByText('Your platform role does not show the push relay.')).toBeTruthy();
  });

  it('shows a licence with its keys, 14 days as a table and outcomes, and no action without manage', async () => {
    serve({ detail: detail() });
    show('/push-relay/l1', READ);
    expect(await screen.findByRole('heading', { level: 1, name: 'ACME-ONPREM' })).toBeTruthy();
    const keys = screen.getByRole('table', { name: 'Installation keys' });
    expect(within(keys).getByText('Active')).toBeTruthy();
    expect(within(keys).getByText('Revoked')).toBeTruthy();
    expect(within(keys).getByText('leaked')).toBeTruthy();
    const days = screen.getByRole('table', { name: 'Notifications sent and refused each day of the last 14 days (UTC days)' });
    expect(within(days).getAllByRole('row')).toHaveLength(3);
    expect(within(days).getByRole('rowheader', { name: '14 December 2026' })).toBeTruthy();
    const outcomes = screen.getByRole('table', { name: 'Delivery records of the last 7 days by outcome' });
    expect(within(outcomes).getByText('The app is no longer on the phone')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Block' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Change limits' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Revoke/ })).toBeNull();
  });

  it('blocks a licence with a reason when the person may manage the relay', async () => {
    const user = userEvent.setup();
    serve({ detail: detail() });
    show('/push-relay/l1', MANAGE);
    await user.click(await screen.findByRole('button', { name: 'Block' }));
    const dialog = await screen.findByRole('dialog', { name: 'Block licence ACME-ONPREM' });
    const submit = within(dialog).getByRole('button', { name: 'Block the licence' });
    expect(submit.hasAttribute('disabled') || submit.getAttribute('aria-disabled') === 'true' || submit.hasAttribute('data-disabled')).toBe(true);
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Abuse reported');
    await user.click(submit);
    await waitFor(() => expect(sent.some((s) => s.method === 'POST')).toBe(true));
    expect(sent.find((s) => s.method === 'POST')).toEqual({ method: 'POST', path: '/api/platform/push-relay/licences/l1/block', body: { reason: 'Abuse reported' } });
  });

  it('shows the refusal in the server words', async () => {
    const user = userEvent.setup();
    serve({ detail: detail(), post: json({ status: 409, title: 'errors.platform.push_relay.already_blocked' }, 409) });
    show('/push-relay/l1', MANAGE);
    await user.click(await screen.findByRole('button', { name: 'Block' }));
    const dialog = await screen.findByRole('dialog');
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Again');
    await user.click(within(dialog).getByRole('button', { name: 'Block the licence' }));
    expect(await within(dialog).findByText('This licence is already blocked.')).toBeTruthy();
  });

  it('shows a blocked licence whose unblock waits for a second admin, with the way to the requests page and no second request', async () => {
    serve({ detail: detail({ openUnblockRequestId: 'r1' }, { status: 'blocked', blockedAt: '2026-12-14T06:00:00Z', blockedBy: 'ops@vendor.example', blockReason: 'Abuse reported' }) });
    show('/push-relay/l1', MANAGE);
    expect(await screen.findByText('This licence is blocked')).toBeTruthy();
    expect(screen.getByText('Abuse reported')).toBeTruthy();
    expect(screen.getByText(/An unblock is waiting for a second platform administrator/)).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Open the requests' }).getAttribute('href')).toBe('/requests');
    expect(screen.queryByRole('button', { name: 'Ask for unblock' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Block' })).toBeNull();
  });

  it('asks for the unblock of a blocked licence', async () => {
    const user = userEvent.setup();
    serve({ detail: detail({}, { status: 'blocked', blockedAt: '2026-12-14T06:00:00Z', blockedBy: 'ops@vendor.example', blockReason: 'Abuse' }), post: json({ detail: null, requestId: 'r9' }, 201) });
    show('/push-relay/l1', MANAGE);
    await user.click(await screen.findByRole('button', { name: 'Ask for unblock' }));
    const dialog = await screen.findByRole('dialog', { name: 'Ask to unblock licence ACME-ONPREM' });
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Customer fixed it');
    await user.click(within(dialog).getByRole('button', { name: 'Send the request' }));
    await waitFor(() => expect(sent.find((s) => s.method === 'POST')?.path).toBe('/api/platform/push-relay/licences/l1/unblock-request'));
  });

  it('checks raised limits before sending and sends an empty field as the relay setting', async () => {
    const user = userEvent.setup();
    serve({ detail: detail() });
    show('/push-relay/l1', MANAGE);
    await user.click(await screen.findByRole('button', { name: 'Change limits' }));
    const dialog = await screen.findByRole('dialog', { name: 'Limits of licence ACME-ONPREM' });
    await user.type(within(dialog).getByRole('textbox', { name: 'Limit per minute' }), '500');
    await user.type(within(dialog).getByRole('textbox', { name: 'Limit per day' }), '100');
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Busy season');
    expect(within(dialog).getByText('The limit per minute may not be above the limit per day.')).toBeTruthy();
    await user.clear(within(dialog).getByRole('textbox', { name: 'Limit per day' }));
    await user.click(within(dialog).getByRole('button', { name: 'Save the limits' }));
    await waitFor(() => expect(sent.find((s) => s.method === 'POST')).toEqual({
      method: 'POST', path: '/api/platform/push-relay/licences/l1/limits', body: { ratePerMinute: 500, ratePerDay: null, reason: 'Busy season' },
    }));
  });

  it('revokes a key that is not revoked yet', async () => {
    const user = userEvent.setup();
    serve({ detail: detail() });
    show('/push-relay/l1', MANAGE);
    expect(await screen.findByRole('button', { name: 'Revoke key key-new' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Revoke key key-old' })).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Revoke key key-new' }));
    const dialog = await screen.findByRole('dialog', { name: 'Revoke key key-new' });
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Leaked');
    await user.click(within(dialog).getByRole('button', { name: 'Revoke the key' }));
    await waitFor(() => expect(sent.find((s) => s.method === 'POST')?.path).toBe('/api/platform/push-relay/keys/k1/revoke'));
  });

  it('says a licence that is not registered is not there', async () => {
    serve({ detail: json({ title: 'errors.platform.not_found' }, 404) });
    show('/push-relay/nope', READ);
    expect((await screen.findAllByText('This licence or key is not registered with the relay.')).length).toBeGreaterThan(0);
    expect(screen.getByRole('button', { name: 'Back to the push relay' })).toBeTruthy();
  });

  it('lists the open registration windows and explains them; a reader gets no open or close action', async () => {
    serve({ overview: overview({ openWindows: [win()] }) });
    show('/push-relay', READ);
    const table = await screen.findByRole('table', { name: 'Open registration windows' });
    const row = within(table).getByRole('row', { name: /NEWCO-ONPREM/ });
    expect(within(row).getByText('Open')).toBeTruthy();
    expect(within(row).getByText('New server')).toBeTruthy();
    expect(within(row).getByText(/ops@vendor.example on/)).toBeTruthy();
    expect(screen.getByText(/only while a registration window is open, and a window admits one key/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Open a registration window' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Close the registration window/ })).toBeNull();
  });

  it('says when no window is open', async () => {
    serve({ overview: overview() });
    show('/push-relay', MANAGE);
    expect(await screen.findByText('No registration window is open.')).toBeTruthy();
  });

  it('opens a window for a typed licence code, checking 1 to 72 hours first', async () => {
    const user = userEvent.setup();
    serve({ overview: overview(), post: json({ detail: null, requestId: null, window: win() }, 201) });
    show('/push-relay', MANAGE);
    await user.click(await screen.findByRole('button', { name: 'Open a registration window' }));
    const dialog = await screen.findByRole('dialog', { name: 'Open a registration window' });
    await user.type(within(dialog).getByRole('textbox', { name: /Licence code/ }), 'NEWCO-ONPREM');
    const hours = within(dialog).getByRole('textbox', { name: /Open for \(hours\)/ });
    await user.clear(hours);
    await user.type(hours, '73');
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'New server');
    expect(within(dialog).getByText('Enter a whole number from 1 to 72.')).toBeTruthy();
    await user.clear(hours);
    await user.type(hours, '48');
    await user.click(within(dialog).getByRole('button', { name: 'Open the window' }));
    await waitFor(() => expect(sent.find((s) => s.method === 'POST')).toEqual({
      method: 'POST', path: '/api/platform/push-relay/windows', body: { licenceCode: 'NEWCO-ONPREM', hours: 48, reason: 'New server' },
    }));
  });

  it('says plainly that a window is already open for the licence', async () => {
    const user = userEvent.setup();
    serve({ detail: detail(), post: json({ status: 409, title: 'errors.platform.request_already_open' }, 409) });
    show('/push-relay/l1', MANAGE);
    await user.click(await screen.findByRole('button', { name: 'Open a registration window' }));
    const dialog = await screen.findByRole('dialog', { name: 'Open a registration window' });
    expect((within(dialog).getByRole('textbox', { name: /Licence code/ }) as HTMLInputElement).value).toBe('ACME-ONPREM');
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Key revoked');
    await user.click(within(dialog).getByRole('button', { name: 'Open the window' }));
    expect(await within(dialog).findByText('A registration window is already open for this licence. Close it first or let it be used.')).toBeTruthy();
  });

  it('shows a licence\'s windows with the key that used one, and closes an open one', async () => {
    const user = userEvent.setup();
    serve({ detail: detail({ windows: [
      win({ id: 'w3', licenceCode: 'ACME-ONPREM' }),
      win({ id: 'w2', licenceCode: 'ACME-ONPREM', state: 'used', usedAt: '2026-12-10T07:00:00Z', usedKeyId: 'key-new' }),
      win({ id: 'w1', licenceCode: 'ACME-ONPREM', state: 'closed', closedAt: '2026-12-09T07:00:00Z', closedBy: 'boss@vendor.example' }),
    ] }) });
    show('/push-relay/l1', MANAGE);
    const table = await screen.findByRole('table', { name: 'Registration windows of licence ACME-ONPREM' });
    expect(within(table).getAllByRole('row')).toHaveLength(4);
    expect(within(table).getByText('Used')).toBeTruthy();
    expect(within(table).getByText('key-new')).toBeTruthy();
    expect(within(table).getByText(/Closed by boss@vendor.example on/)).toBeTruthy();
    const close = within(table).getAllByRole('button', { name: 'Close the registration window of licence ACME-ONPREM' });
    expect(close).toHaveLength(1);
    await user.click(close[0]!);
    const dialog = await screen.findByRole('dialog', { name: 'Close the registration window of licence ACME-ONPREM' });
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Not needed');
    await user.click(within(dialog).getByRole('button', { name: 'Close the window' }));
    await waitFor(() => expect(sent.find((s) => s.method === 'POST')).toEqual({ method: 'POST', path: '/api/platform/push-relay/windows/w3/close', body: { reason: 'Not needed' } }));
  });

  it('shows a licence\'s windows to a reader without open or close', async () => {
    serve({ detail: detail({ windows: [win({ licenceCode: 'ACME-ONPREM' })] }) });
    show('/push-relay/l1', READ);
    expect(await screen.findByRole('table', { name: 'Registration windows of licence ACME-ONPREM' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Open a registration window' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Close the registration window/ })).toBeNull();
  });
});
