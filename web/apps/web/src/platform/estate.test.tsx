// The console's overview (S1.74d3; FR-ADM-PLT-04, -06, -08): issued licences with revocation, pack versions with their customers, servers, alerts and customers worth moving.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import EstatePage from './estate';
import './console-messages';

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const licence = { customer: 'ACME', version: 2, edition: 'business', status: 'active', effectiveFrom: '2026-01-01', expiresAt: null, issuedAt: '2026-01-01T00:00:00Z', revoked: false, revokedReason: null };
const stat = { customer: 'ACME', cluster: 'pk-1', sizeBytes: 5 * 1024 ** 3, jobsQueued: 4, jobsFailed24h: 0, oldestQueuedMinutes: 31 };
const capacity = {
  measuredAt: '2026-12-26T00:00:00Z', unmeasured: 1, clusters: [{ name: 'pk-1', region: 'pk', databases: 45, maxDatabases: 50, sizeBytes: 90 * 1024 ** 3, jobsQueued: 4, jobsFailed24h: 0 }], largest: [stat], slow: [stat],
  moveCandidates: [{ customer: 'ACME', fromCluster: 'pk-1', reason: 'cluster_nearly_full', sizeBytes: 5 * 1024 ** 3, targets: ['pk-2'] }], alerts: [{ code: 'queue_backlog', subject: 'ACME', count: 4 }],
};
const asked: string[] = [];
function open(status = 200) {
  asked.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    asked.push(`${init?.method ?? 'GET'} ${url}`);
    if (status !== 200) return json({ title: 'errors.unexpected' }, status);
    if (url.includes('/licences')) return json([licence, { ...licence, version: 1, status: 'superseded', revoked: true, revokedReason: 'Key lost' }]);
    if (url.includes('/packs')) return json([{ packId: 'country-pk', kind: 'country', latestVersion: '1.0.1', customers: 1, versions: [{ version: '1.0.1', releasedAt: null, compatibleFrom: '1.0', published: true, customers: ['ACME'] }] }]);
    if (url.includes('/refresh')) return json([{ customer: 'ACME', ok: true }, { customer: 'BETA', ok: false }]);
    return json(capacity);
  }));
  render(<I18nRoot locale="en"><ToastProvider><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><EstatePage /></QueryClientProvider></ToastProvider></I18nRoot>);
}
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('the overview over all customers', () => {
  it('FR-ADM-PLT-04 lists issued licences, says which is revoked and why, and finds one customer', async () => {
    open();
    const table = await screen.findByRole('table', { name: 'Licences' });
    expect(within(table).getByText('Revoked')).toBeTruthy();
    expect(within(table).getByText('Key lost')).toBeTruthy();
    expect(within(table).getAllByText('No end date')).toHaveLength(2);
    const user = userEvent.setup();
    await user.type(screen.getByRole('textbox', { name: 'Customer' }), 'ACME');
    await user.click(screen.getByRole('button', { name: 'Search' }));
    await waitFor(() => expect(asked).toContain('GET /api/platform/licences?customer=ACME'));
  });

  it('FR-ADM-PLT-06 shows which customers run which pack version', async () => {
    open();
    await userEvent.click(screen.getByRole('tab', { name: 'Packs' }));
    const row = (await screen.findByText('country-pk')).closest('tr')!;
    expect(row.textContent).toContain('1: ACME');
    expect(within(row).getByText('Latest')).toBeTruthy();
    expect(await screen.findByText(/^Measured .* UTC\. Customers not measured: 1$/)).toBeTruthy(); // L4, N2: when the figures were taken
  });

  it('FR-ADM-PLT-08 shows servers, what needs attention and where a customer could go, and measures again', async () => {
    open();
    const user = userEvent.setup();
    await user.click(screen.getByRole('tab', { name: 'Capacity' }));
    expect(await screen.findByText('45 of 50')).toBeTruthy();
    expect(screen.getByText(/4 jobs wait too long/)).toBeTruthy();
    expect(within(screen.getByRole('table', { name: 'Customers worth moving' })).getByText('pk-2')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Measure now' }));
    await waitFor(() => expect(asked).toContain('POST /api/platform/capacity/refresh'));
    expect(await screen.findByText(/Customers not measured: BETA$/)).toBeTruthy(); // L3: a customer that could not be measured is named
  });

  it('says that it could not be loaded', async () => {
    open(500);
    expect(await screen.findByText('This could not be loaded. Try again.')).toBeTruthy();
  });
});
