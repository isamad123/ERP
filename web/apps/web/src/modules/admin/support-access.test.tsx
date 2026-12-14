// The vendor support access screen (slice S1.63b; FR-ADM-SEC-09, FR-KRN-TEN-12): requests wait for a decision with their areas, reason and length; approve and
// reject are offered only for a request, revoke only for an open grant, each asking first with its effect; a request whose signed instruction did not check
// offers no approval; a reader sees no button that decides.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { accessFacts } from '../../navigation/screens';
import { ShellValueProvider, type ShellValue } from '../../shell/context';
import type { SupportGrantView } from '../../api/support-access';
import SupportAccessScreen from './support-access';

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const COMPANY = '00000000-0000-7000-8000-000000000001';

function shell(permissions: string[]): ShellValue {
  const grants = permissions.map((code) => ({ code, companies: null }));
  return {
    me: { userId: 'u-me', displayName: 'Me', language: 'en', timeZone: 'Asia/Karachi', defaultCompanyId: COMPANY, companies: [{ id: COMPANY, code: 'C1', name: { en: 'First company' } }],
      permissions: grants, mfa: { required: false, methods: [], enrolBy: null }, numbers: { digits: 'western', grouping: 'international' } },
    capabilities: { modules: [], features: [], flags: [], state: 'active', nextState: null, nextStateOn: null, warnings: [] },
    facts: accessFacts([], grants, 'active'),
    can: (code: string) => permissions.includes(code),
    writable: true,
    activeCompany: null,
    setActiveCompany: () => undefined,
  };
}

const grant = (extra: Partial<SupportGrantView> = {}): SupportGrantView => ({
  id: 'g1', grantRef: 'g1', vendorName: 'Ayesha (vendor support)', areas: ['configuration', 'hrm'], reason: 'Pay group set-up looks wrong', durationMinutes: 120,
  requestedAt: '2026-12-13T05:00:00Z', status: 'requested', decidedBy: null, decidedByName: null, decidedAt: null, decisionNote: null, expiresAt: null, revokedAt: null,
  lastUsedAt: null, instructionVerified: true, ...extra,
});

interface Sent { method: string; path: string; body: Record<string, unknown> | null }
const sent: Sent[] = [];

function serve(items: SupportGrantView[]) {
  sent.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const [path = ''] = url.split('?');
    const method = init?.method ?? 'GET';
    sent.push({ method, path, body: typeof init?.body === 'string' ? JSON.parse(init.body) : null });
    if (path === '/api/iam/support-grants' && method === 'GET') return json({ items });
    if (method === 'POST') return json(grant({ status: 'approved' }));
    return json({ status: 404, title: 'errors.data.not_found' }, 404);
  }));
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function show(permissions: string[]) {
  return render(
    <MemoryRouter initialEntries={['/settings/support-access']}><I18nRoot locale="en"><ToastProvider><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <ShellValueProvider value={shell(permissions)}><SupportAccessScreen /></ShellValueProvider>
    </QueryClientProvider></ToastProvider></I18nRoot></MemoryRouter>,
  );
}

describe('the vendor support access screen', () => {
  it('FR_ADM_SEC_09_offers_approve_and_reject_for_a_request_and_revoke_for_an_open_grant', async () => {
    serve([grant(), grant({ id: 'g2', grantRef: 'g2', vendorName: 'Bilal (vendor support)', status: 'approved', expiresAt: '2026-12-13T09:00:00Z' }),
      grant({ id: 'g3', grantRef: 'g3', vendorName: 'Old request', status: 'rejected' })]);
    show(['iam.support_grants.read', 'iam.support_grants.decide']);
    const table = within(await screen.findByRole('table'));
    expect(table.getByText('Waiting for you')).toBeTruthy();
    expect(table.getAllByText('Human resources (read only, no salary or restricted fields)')).toHaveLength(3);
    expect(table.getAllByText('2 hours')).toHaveLength(3);
    expect(table.getByRole('button', { name: 'Approve the request of Ayesha (vendor support)' })).toBeTruthy();
    expect(table.getByRole('button', { name: 'Reject the request of Ayesha (vendor support)' })).toBeTruthy();
    expect(table.getByRole('button', { name: 'Revoke the access of Bilal (vendor support)' })).toBeTruthy();
    expect(table.queryByRole('button', { name: /Old request/ })).toBeNull();
  });

  it('FR_ADM_SEC_09_approving_states_its_effect_first_and_sends_the_decision', async () => {
    serve([grant()]);
    const user = userEvent.setup();
    show(['iam.support_grants.read', 'iam.support_grants.decide']);
    await user.click(await screen.findByRole('button', { name: 'Approve the request of Ayesha (vendor support)' }));
    const dialog = within(await screen.findByRole('alertdialog'));
    expect(dialog.getByText(/may read Configuration .* for 2 hours, starting now/)).toBeTruthy();
    await user.click(dialog.getByRole('button', { name: 'Approve' }));
    await waitFor(() => expect(sent.find((s) => s.method === 'POST')).toBeTruthy());
    expect(sent.find((s) => s.method === 'POST')).toEqual({ method: 'POST', path: '/api/iam/support-grants/g1/approve', body: { note: null } });
  });

  it('FR_KRN_TEN_12_an_unchecked_request_cannot_be_approved_and_a_reader_decides_nothing', async () => {
    serve([grant({ instructionVerified: false }), grant({ id: 'g2', grantRef: 'g2', vendorName: 'Bilal (vendor support)', status: 'approved' })]);
    show(['iam.support_grants.read', 'iam.support_grants.decide']);
    const table = within(await screen.findByRole('table'));
    expect(table.getByText(/could not be checked/)).toBeTruthy();
    expect(table.queryByRole('button', { name: /^Approve/ })).toBeNull();
    expect(table.getByRole('button', { name: /^Reject/ })).toBeTruthy();
    cleanup();
    serve([grant(), grant({ id: 'g2', grantRef: 'g2', vendorName: 'Bilal (vendor support)', status: 'approved' })]);
    show(['iam.support_grants.read']);
    const readOnly = within(await screen.findByRole('table'));
    expect(readOnly.queryAllByRole('button')).toHaveLength(0);
  });
});
