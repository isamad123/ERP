// The job, restructure and bulk-update screens and the ID card panel of slice S1.73a instalment 2 (FR-HRM-POS-05, -07, EMP-12, -14): the screens send exactly what was entered
// and show a refusal in the server's words; the server decides everything else.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryRouter, RouterProvider } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { accessFacts } from '../../navigation/screens';
import { ShellValueProvider, type ShellValue } from '../../shell/context';
import PositionToolsScreen from './positions-tools';
import { profileTabs } from './profile-tabs';
import './employee-card-tab';

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const COMPANY = '00000000-0000-7000-8000-000000000001';

function shell(): ShellValue {
  const company = { id: COMPANY, code: 'C1', name: { en: 'First company' } };
  return {
    me: { userId: 'u-me', displayName: 'Me', language: 'en', timeZone: 'Asia/Karachi', defaultCompanyId: COMPANY, companies: [company],
      permissions: [], mfa: { required: false, methods: [], enrolBy: null }, numbers: { digits: 'western', grouping: 'international' } },
    capabilities: { modules: [], features: [], flags: [], state: 'active', nextState: null, nextStateOn: null, warnings: [] },
    facts: accessFacts([], [], 'active'),
    can: () => true,
    writable: true,
    activeCompany: company,
    setActiveCompany: () => undefined,
  };
}

function show(element: React.ReactNode) {
  const router = createMemoryRouter([{ path: '/', element }], { initialEntries: ['/'] });
  render(
    <I18nRoot locale="en"><ToastProvider><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <ShellValueProvider value={shell()}><RouterProvider router={router} /></ShellValueProvider>
    </QueryClientProvider></ToastProvider></I18nRoot>,
  );
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-POS-07 the job catalogue screen', () => {
  it('sends the code and title of a new job for the active company and shows the server refusal', async () => {
    const calls: { url: string; body: string | undefined }[] = [];
    vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
      calls.push({ url: String(url), body: init?.body as string | undefined });
      if (init?.method === 'POST') return json({ title: 'errors.hrm.job.code_taken', status: 409, errors: ['errors.hrm.job.code_taken'] }, 409);
      return json({ items: [] });
    }));
    show(<PositionToolsScreen />);
    const user = userEvent.setup();
    await user.type(await screen.findByLabelText(/Code/), 'ENG-1');
    await user.type(screen.getByLabelText(/Job title/), 'Engineer');
    await user.click(screen.getByRole('button', { name: 'Create' }));
    await waitFor(() => { expect(calls.some((c) => c.url.endsWith('/api/hrm/jobs') && c.body?.includes('"jobCode":"ENG-1"') && c.body.includes(COMPANY))).toBe(true); });
    expect(await screen.findByRole('alert')).toBeTruthy();
  });
});

describe('FR-HRM-EMP-14 the ID card panel is a registered profile tab', () => {
  it('is offered with the permission that shows it', () => {
    const tab = profileTabs().find((t) => t.id === 'id-card');
    expect(tab?.permission).toBe('hrm.id_cards.read');
  });
});

describe('FR-HRM-EMP-14 the ID card of the employee', () => {
  it('fetches the card file with the session of the person, and shows the refusal of the server (S1.98, R-2967)', async () => {
    const calls: string[] = [];
    let refuse = false;
    vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
      calls.push(`${init?.method ?? 'GET'} ${url}`);
      if (url.endsWith('/file')) return refuse ? json({ title: 'errors.access.forbidden' }, 403) : new Response('%PDF', { status: 200, headers: { 'content-disposition': 'attachment; filename="card.pdf"' } });
      return json({ id: 'card-1' });
    }));
    const made = vi.fn(() => 'blob:card');
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: made, revokeObjectURL: () => undefined }));
    const tab = profileTabs().find((x) => x.id === 'id-card');
    show(<>{tab?.render({ employmentId: 'e-1' } as never)}</>);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Issue a card' }));
    const file = await screen.findByRole('button', { name: 'Download the card' });
    await user.click(file);
    await waitFor(() => expect(made).toHaveBeenCalledTimes(1));
    expect(calls.at(-1)).toBe('GET /api/hrm/id-cards/card-1/file');
    refuse = true;
    await user.click(file);
    expect(await screen.findByRole('alert')).toBeTruthy();
  });
});
