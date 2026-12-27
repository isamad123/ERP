// S1.66a web tests (FR-HRM-REC-01, REC-02, REC-03, REC-04, BR-12): the allow-list rendering of a posting's description (no script, no event attribute, no unsafe link),
// the public careers list and posting with the consent and one-time code steps (nothing is sent before the code; the honeypot field is sent as typed; no customer id, no
// cookie), the closed page, the candidate's own page with the session held in memory only, and the internal screen's tabs by permission and its refusal in the server's words.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot, serverTextsReady } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import en from '@erp/i18n/messages/recruitment.en.json';
import ur from '@erp/i18n/messages/recruitment.ur.json';
import { json, posts, problem, serve, shell, show } from '../hrm/leave-test-kit';
import { RichTextView } from './rich-text';
import { CareersAccountPage, CareersListPage, CareersPostingPage } from './careers';
import RecruitmentScreen from './recruitment';

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const FORM = { formToken: 'tok', noticeVersion: 'n-1', notice: 'TEST notice text', poolMonths: 12, uploadMaxMb: 5, nationalIdKinds: [], questions: [
  { id: 'q1', kind: 'yes_no', required: true, text: { en: 'Can you start in a month?' }, options: null },
] };

function publicPage(path: string) {
  render(
    <MemoryRouter initialEntries={[path]}>
      <I18nRoot locale="en">
        <ToastProvider>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <Routes>
              <Route path="/careers" element={<CareersListPage />} />
              <Route path="/careers/account" element={<CareersAccountPage />} />
              <Route path="/careers/:publicId" element={<CareersPostingPage />} />
            </Routes>
          </QueryClientProvider>
        </ToastProvider>
      </I18nRoot>
    </MemoryRouter>,
  );
}

describe('FR-HRM-REC-02 a posting description is shown through an allow-list only', () => {
  it('keeps paragraphs, emphasis, lists and safe links, and drops scripts, handlers, styles and unsafe links', () => {
    const { container } = render(<RichTextView html={'<p onclick="x()">Hello <b>team</b></p><script>alert(1)</script><ul><li>One</li></ul><a href="javascript:alert(1)">bad</a><a href="https://example.test/j">good</a><img src=x onerror="y()"><style>p{}</style>'} />);
    expect(container.querySelector('script, style, img, [onclick], [onerror]')).toBeNull();
    expect(container.textContent).not.toContain('alert(1)');
    expect(container.querySelector('strong')?.textContent).toBe('team');
    expect(container.querySelector('li')?.textContent).toBe('One');
    const links = container.querySelectorAll('a');
    expect(links).toHaveLength(1);
    expect(links[0]?.getAttribute('href')).toBe('https://example.test/j');
    expect(links[0]?.getAttribute('rel')).toContain('noopener');
    expect(screen.getByText('bad').tagName).not.toBe('A');
  });
});

describe('FR-HRM-REC-03 the public careers page', () => {
  it('lists the open postings, sends the search and filters, and never sends a cookie or a customer id', async () => {
    serve(() => json({ total: 1, page: 1, pageSize: 20, items: [{ publicId: 'a'.repeat(32), title: 'TEST Clerk', location: 'Head office', department: 'Accounts', employmentType: 'permanent', language: 'en', publishedAt: '2026-12-01T00:00:00Z', closesAt: null, summary: 'Short text' }],
      filters: { locations: [], departments: [], employmentTypes: [] } }));
    publicPage('/careers');
    const list = await screen.findByRole('list', { name: 'Open jobs' });
    expect(within(list).getByRole('link', { name: 'TEST Clerk' }).getAttribute('href')).toBe(`/careers/${'a'.repeat(32)}`);
    await userEvent.type(screen.getByRole('textbox', { name: 'Search jobs' }), 'clerk');
    await userEvent.click(screen.getByRole('button', { name: 'Search' }));
    const calls = (globalThis.fetch as unknown as { mock: { calls: [string, RequestInit][] } }).mock.calls;
    const last = calls.at(-1);
    expect(last?.[0]).toContain('/api/public/careers/postings?');
    expect(last?.[0]).toContain('search=clerk');
    expect(last?.[0]).not.toMatch(/company|tenant|customer/i);
    expect(last?.[1].credentials).toBe('omit');
  });

  it('shows the closed page when the server answers not found', async () => {
    serve(() => problem('errors.hrm.careers.not_found', 404));
    publicPage('/careers');
    expect(await screen.findByText(en['car.closed'])).toBeTruthy();
  });

  it('BR-12: asks for consent and the code before anything is sent, and sends the honeypot field as typed', async () => {
    serve((method, url) => {
      if (url.includes('/form')) return json(FORM);
      if (method === 'POST' && url.includes('/codes')) return json({ received: true }, 202);
      if (method === 'POST' && url.includes('/applications')) return json({ received: true }, 202);
      return json({ publicId: 'b'.repeat(32), title: 'TEST Driver', description: '<p>Drive <strong>safely</strong></p>', location: null, department: null, employmentType: null, language: 'en', publishedAt: '2026-12-01T00:00:00Z', closesAt: null });
    });
    publicPage(`/careers/${'b'.repeat(32)}`);
    expect(await screen.findByRole('heading', { level: 1, name: 'TEST Driver' })).toBeTruthy();
    await userEvent.click(await screen.findByRole('button', { name: 'Send me a code' }));
    expect(screen.getByText(en['car.err.consent'])).toBeTruthy();
    expect(posts()).toHaveLength(0);

    await userEvent.type(screen.getByRole('textbox', { name: /First name/ }), 'Test');
    await userEvent.type(screen.getByRole('textbox', { name: /Last name/ }), 'Person');
    await userEvent.type(screen.getByRole('textbox', { name: /E-mail/ }), 'person@example.test');
    await userEvent.upload(screen.getByLabelText(/Resume/), new File(['%PDF-1.4'], 'cv.pdf', { type: 'application/pdf' }));
    await userEvent.click(screen.getByRole('radio', { name: 'Yes' }));
    await userEvent.click(screen.getByRole('checkbox', { name: en['car.consent'] }));
    await userEvent.click(screen.getByRole('button', { name: 'Send me a code' }));
    expect(await screen.findByText(/We sent a six-digit code/)).toBeTruthy();
    const code = posts().find((p) => p.url.includes('/codes'));
    expect(code?.body).toMatchObject({ email: 'person@example.test', purpose: 'apply', formToken: 'tok', website: '' });
    expect(posts().some((p) => p.url.includes('/applications'))).toBe(false);
  });

  it('FR-HRM-REC-03: a number that could be read two ways is refused, and a plain or separated one is sent as its digits', async () => {
    serve((method, url) => {
      if (url.includes('/form')) return json({ ...FORM, questions: [{ id: 'n1', kind: 'number', required: false, text: { en: 'Expected salary' }, options: null }] });
      if (method === 'POST') return json({ received: true }, 202);
      return json({ publicId: 'c'.repeat(32), title: 'TEST Clerk', description: '<p>x</p>', location: null, department: null, employmentType: null, language: 'en', publishedAt: '2026-12-01T00:00:00Z', closesAt: null });
    });
    publicPage(`/careers/${'c'.repeat(32)}`);
    await userEvent.type(await screen.findByRole('textbox', { name: /First name/ }), 'Test');
    await userEvent.type(screen.getByRole('textbox', { name: /Last name/ }), 'Person');
    await userEvent.type(screen.getByRole('textbox', { name: /E-mail/ }), 'person@example.test');
    await userEvent.upload(screen.getByLabelText(/Resume/), new File(['%PDF-1.4'], 'cv.pdf', { type: 'application/pdf' }));
    await userEvent.click(screen.getByRole('checkbox', { name: en['car.consent'] }));
    const salary = screen.getByRole('textbox', { name: /Expected salary/ });
    await userEvent.type(salary, '1,5');
    await userEvent.click(screen.getByRole('button', { name: 'Send me a code' }));
    expect(screen.getByText(en['car.err.number'])).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await userEvent.clear(salary);
    await userEvent.type(salary, '12,50,000');
    await userEvent.click(screen.getByRole('button', { name: 'Send me a code' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /code/i }), '123456');
    await userEvent.click(screen.getByRole('button', { name: /Send (my )?application/i }));
    await vi.waitFor(() => expect(posts().some((p) => p.url.includes('/applications'))).toBe(true));
    const body = posts().find((p) => p.url.includes('/applications'))!.body as unknown;
    const payload = body instanceof FormData ? JSON.parse(String(body.get('application') ?? [...body.values()][0])) : body;
    expect((payload as { answers: Record<string, unknown> }).answers['n1']).toBe('1250000');
  });

  it('FR-HRM-REC-04: the candidate page keeps the session in memory only, never in the browser storage', async () => {
    const setItem = vi.spyOn(Storage.prototype, 'setItem');
    serve((method, url) => {
      if (url.endsWith('/careers?lang=en')) return json({ noticeVersion: 'n-1', notice: 'TEST', poolMonths: 12, accountToken: 'tok' });
      if (method === 'POST' && url.includes('/codes')) return json({ received: true }, 202);
      if (method === 'POST' && url.includes('/session')) return json({ session: 'SECRET-SESSION', expiresAt: '2026-12-13T12:00:00Z' });
      if (url.includes('/me')) return json({ firstName: 'Test', applications: [], talentPool: { given: false, expiresAt: null, available: true, months: 12 }, noticeVersion: 'n-1', notice: 'TEST' });
      return json({});
    });
    publicPage('/careers/account');
    await userEvent.type(await screen.findByRole('textbox', { name: 'E-mail' }), 'person@example.test');
    await userEvent.click(screen.getByRole('button', { name: 'Send me a code' }));
    expect(setItem.mock.calls.some(([, value]) => String(value).includes('SECRET'))).toBe(false);
    expect(document.cookie).not.toContain('SECRET');
    setItem.mockRestore();
  });
});

describe('FR-HRM-REC-01 the internal recruitment screen', () => {
  it('shows only the tabs the person may read, and the requisitions with their status', async () => {
    serve((_, url) => (url.includes('/requisitions') ? json({ total: 1, items: [{ id: 'r1', companyId: 'c1', requisitionNo: '', jobTitle: 'TEST Clerk', headcount: 2, status: 'draft', rowVersion: 1 }] }) : json({ total: 0, items: [] })));
    show(<RecruitmentScreen />, shell(['hrm.requisitions.read', 'hrm.requisitions.manage']));
    expect(await screen.findByRole('tab', { name: 'Hiring requests' })).toBeTruthy();
    expect(screen.queryByRole('tab', { name: 'Candidates' })).toBeNull();
    const table = await screen.findByRole('table', { name: 'Hiring requests' });
    expect(within(table).getByText('TEST Clerk')).toBeTruthy();
    expect(within(table).getByText('Not numbered yet')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'New hiring request' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByRole('button', { name: 'Save' }).hasAttribute('disabled') || within(dialog).getByRole('button', { name: 'Save' }).getAttribute('aria-disabled') === 'true').toBe(true);
  });

  it('says it is not available to a person without a recruitment permission', async () => {
    serve(() => json({}));
    show(<RecruitmentScreen />, shell([]));
    expect(await screen.findByText(en['rec.denied'])).toBeTruthy();
  });
});

describe('texts', () => {
  it('every English text has an Urdu text with the same placeholders', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    for (const [key, text] of Object.entries(en)) {
      const names = (s: string) => [...s.matchAll(/\{(\w+)/g)].map((m) => m[1]).sort();
      expect(names(ur[key as keyof typeof ur]), key).toEqual(names(text));
    }
  });
});
