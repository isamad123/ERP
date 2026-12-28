// The job, restructure and bulk-update screens and the ID card panel of slice S1.73a instalment 2 (FR-HRM-POS-05, -07, EMP-12, -14): the screens send exactly what was entered
// and show a refusal in the server's words; the server decides everything else.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryRouter, RouterProvider } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { setWriteConfirmation } from '../../api/client';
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
    let inForce = false;
    vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
      calls.push(`${init?.method ?? 'GET'} ${url}`);
      if (url.endsWith('/file')) return refuse ? json({ title: 'errors.access.forbidden' }, 403) : new Response('%PDF', { status: 200, headers: { 'content-disposition': 'attachment; filename="card.pdf"' } });
      if (url.startsWith('/api/hrm/id-cards?')) return json({ items: inForce ? [{ id: 'card-1', cardNo: 'IDC-7', issuedOn: '2026-12-01', validTo: null, status: 'issued' }] : [] });
      if (init?.method === 'POST') { inForce = !url.endsWith('/end'); }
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

  it('shows the card in force when the tab is opened, so that it can be ended later, and says when it is not known whether that was done (S1.98, R-3023)', async () => {
    let status = 'issued';
    const bodies: unknown[] = [];
    vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === 'POST') { bodies.push([url, JSON.parse(String(init.body))]); status = 'lost'; return json({}, 502); }
      return json({ items: status === 'issued' ? [{ id: 'card-1', cardNo: 'IDC-7', issuedOn: '2026-12-01', validTo: '2027-12-01', status }] : [] });
    }));
    show(<>{profileTabs().find((x) => x.id === 'id-card')?.render({ employmentId: 'e-1' } as never)}</>);
    expect(await screen.findByText(/Card IDC-7 is in force\. Issued .*2026, valid until .*2027/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Issue a card' })).toBeNull();
    const user = userEvent.setup();
    await user.type(screen.getByLabelText(/^Reason/), 'Left on a bus');
    await user.click(screen.getByRole('button', { name: 'End the card' }));
    expect(await screen.findByText(/it is not known whether this was done/)).toBeTruthy();
    expect(await screen.findByText('No card is in force.')).toBeTruthy();
    expect(bodies).toEqual([['/api/hrm/id-cards/card-1/end', { status: 'lost', reason: 'Left on a bus' }]]);
  });

  it('says that nothing was sent when the person chose not to change production, and never shows a refusal with an empty reason (S1.98, R-3023)', async () => {
    let sent = 0;
    vi.stubGlobal('fetch', vi.fn(async (_url: string, init?: RequestInit) => {
      if (init?.method === 'POST') { sent += 1; return json({ title: 'errors.no.such.text' }, 409); }
      return json({ items: [] });
    }));
    let agree = false;
    setWriteConfirmation(async () => agree);
    try {
      show(<>{profileTabs().find((x) => x.id === 'id-card')?.render({ employmentId: 'e-1' } as never)}</>);
      const user = userEvent.setup();
      const issue = await screen.findByRole('button', { name: 'Issue a card' });
      await user.click(issue);
      expect(await screen.findByText('Not saved: you chose not to change production.')).toBeTruthy();
      expect(sent).toBe(0);
      agree = true;
      await user.click(await screen.findByRole('button', { name: 'Issue a card' }));
      expect(await screen.findByText('The request was refused. Check the entries and try again.')).toBeTruthy();
      expect(sent).toBe(1);
    } finally { setWriteConfirmation(null); }
  });

  it('sends one request when "Issue a card" is pressed twice, and can be pressed again after a refusal (R-3034)', async () => {
    let sent = 0;
    let answer: (r: Response) => void = () => undefined;
    vi.stubGlobal('fetch', vi.fn((_url: string, init?: RequestInit) => {
      if (init?.method !== 'POST') return Promise.resolve(json({ items: [] }));
      sent += 1;
      return new Promise<Response>((resolve) => { answer = resolve; });
    }));
    show(<>{profileTabs().find((x) => x.id === 'id-card')?.render({ employmentId: 'e-1' } as never)}</>);
    const issue = await screen.findByRole('button', { name: 'Issue a card' });
    issue.click();
    issue.click(); // the second press comes before the page could draw anything
    await waitFor(() => expect(sent).toBeGreaterThan(0));
    expect(sent).toBe(1);
    answer(json({ title: 'errors.no.such.text' }, 409));
    expect(await screen.findByText('The request was refused. Check the entries and try again.')).toBeTruthy();
    await userEvent.setup().click(await screen.findByRole('button', { name: 'Issue a card' }));
    await waitFor(() => expect(sent).toBe(2));
    answer(json({ id: 'card-1' }));
  });
});
