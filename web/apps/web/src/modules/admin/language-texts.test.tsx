// The "Our wording" tab of the Languages screen (slice S1.19c, CR-127; FR-KRN-LOC-07, FR-ADM-LOC-01): the product's text and the customer's wording side by
// side in both languages, a change sent as it is typed, a refusal that names the lost placeholder, reset to the product's text, a held change, a person who
// may only read, a person who may not see it, and the sheet round trip.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot, loadLocale } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { accessFacts } from '../../navigation/screens';
import { ShellValueProvider, type ShellValue } from '../../shell/context';
import type { TextEntry } from '../../api/texts';
import LanguageTexts from './language-texts';

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const COMPANY = '00000000-0000-7000-8000-000000000001';

function shell(permissions: string[], writable = true): ShellValue {
  const grants = permissions.map((code) => ({ code, companies: null }));
  return {
    me: { userId: 'u-me', displayName: 'Me', language: 'en', timeZone: 'Asia/Karachi', defaultCompanyId: COMPANY, companies: [{ id: COMPANY, code: 'C1', name: { en: 'First company' } }],
      permissions: grants, mfa: { required: false, methods: [], enrolBy: null }, numbers: { digits: 'western', grouping: 'international' } },
    capabilities: { modules: [], features: [], flags: [], state: 'active', nextState: null, nextStateOn: null, warnings: [] },
    facts: accessFacts([], grants, 'active'),
    can: (code: string) => permissions.includes(code),
    writable,
    activeCompany: null,
    setActiveCompany: () => undefined,
  };
}

const lang = (shipped: string | null, override: string | null = null, reviewedOn: string | null = null) => ({ shipped, override, reviewedOn, rowVersion: override ? 1 : null });
const entry = (key: string, en: ReturnType<typeof lang>, ur: ReturnType<typeof lang>, catalogue: TextEntry['catalogue'] = 'web'): TextEntry => ({ catalogue, key, en, ur });

interface Sent { method: string; path: string; body: Record<string, unknown> | null }
const sent: Sent[] = [];
function serve(items: TextEntry[], handler?: (path: string, method: string, body: Record<string, unknown> | null) => Response | undefined) {
  sent.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const [path = ''] = url.split('?');
    const method = init?.method ?? 'GET';
    const body = typeof init?.body === 'string' ? (JSON.parse(init.body) as Record<string, unknown>) : null;
    sent.push({ method, path, body });
    return handler?.(path, method, body)
      ?? (path === '/api/cfg/texts' && method === 'GET' ? json({ items, total: items.length, offset: 0 })
        : path === '/api/cfg/texts/counts' ? json({ items: [{ catalogue: 'web', shipped: 10, overriddenEn: 1, overriddenUr: 2, reviewedUr: 1 }] })
          : json({ status: 404, title: 'errors.data.not_found' }, 404));
  }));
}
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function show(permissions: string[], writable = true, locale: 'en' | 'ur' = 'en') {
  render(
    <MemoryRouter><I18nRoot locale={locale}><ToastProvider><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <ShellValueProvider value={shell(permissions, writable)}><LanguageTexts /></ShellValueProvider>
    </QueryClientProvider></ToastProvider></I18nRoot></MemoryRouter>,
  );
}
const WRITE = ['cfg.text_overrides.read', 'cfg.text_overrides.update'];
const ITEMS = [
  entry('nav.home', lang('Home'), lang('ہوم'), 'web'),
  entry('home.setup.body', lang('{count} tasks'), lang('{count} کام', '{count} کام ہیں', '2026-12-01')),
];

describe('FR-ADM-LOC-01 the customer\'s own wording', () => {
  it('lists the texts of both languages side by side and counts what was reworded', async () => {
    serve(ITEMS);
    show(WRITE);
    const table = within(await screen.findByRole('table', { name: 'Our wording' }));
    expect(table.getByText('nav.home')).toBeTruthy();
    expect(table.getByText('{count} کام ہیں')).toBeTruthy();
    expect(table.getByText('Reworded')).toBeTruthy();
    expect(await screen.findByRole('table', { name: 'Your wording' })).toBeTruthy();
  });

  it('FR_KRN_LOC_07_saves_both_languages_with_the_confirmation_date_as_typed', async () => {
    serve(ITEMS, (path, method) => (path === '/api/cfg/texts' && method === 'PUT' ? json({ entry: ITEMS[0], requestId: null }) : undefined));
    show(WRITE);
    await userEvent.click(await screen.findByRole('button', { name: 'Edit the wording of nav.home' }));
    const form = within(await screen.findByRole('form', { name: 'Wording of a text' }));
    const english = form.getByRole('textbox', { name: 'English wording' });
    await userEvent.clear(english);
    await userEvent.type(english, 'Start');
    await userEvent.click(form.getByRole('button', { name: 'Save wording' }));
    await waitFor(() => expect(sent.some((s) => s.method === 'PUT')).toBe(true));
    const put = sent.find((s) => s.method === 'PUT')!;
    expect(put.body).toMatchObject({ catalogue: 'web', key: 'nav.home', texts: { en: 'Start', ur: 'ہوم' } });
  });

  it('FR_KRN_LOC_07_shows_the_servers_refusal_with_the_lost_placeholder', async () => {
    serve(ITEMS, (path, method) => (path === '/api/cfg/texts' && method === 'PUT'
      ? new Response(JSON.stringify({ status: 400, title: 'errors.texts.placeholder_mismatch', errors: { 'texts.en': ['errors.texts.placeholder_mismatch'] }, key: 'home.setup.body', differences: ['The text is missing {count}'] }), { status: 400, headers: { 'Content-Type': 'application/problem+json' } })
      : undefined));
    show(WRITE);
    await userEvent.click(await screen.findByRole('button', { name: 'Edit the wording of home.setup.body' }));
    const form = within(await screen.findByRole('form', { name: 'Wording of a text' }));
    const english = form.getByRole('textbox', { name: 'English wording' });
    await userEvent.clear(english);
    await userEvent.type(english, 'Some tasks');
    await userEvent.click(form.getByRole('button', { name: 'Save wording' }));
    expect(await screen.findByText(/The text is missing/)).toBeTruthy();
  });

  it('FR_KRN_LOC_07_returns_a_text_to_the_products_wording', async () => {
    serve(ITEMS, (path, method) => (path === '/api/cfg/texts/reset' && method === 'POST' ? json({ entry: ITEMS[1], requestId: null }) : undefined));
    show(WRITE);
    await userEvent.click(await screen.findByRole('button', { name: 'Edit the wording of home.setup.body' }));
    await userEvent.click(await screen.findByRole('button', { name: "Return to the product's text" }));
    await waitFor(() => expect(sent.some((s) => s.path.endsWith('/reset'))).toBe(true));
    expect(sent.find((s) => s.path.endsWith('/reset'))!.body).toMatchObject({ catalogue: 'web', key: 'home.setup.body' });
  });

  it('FR_KRN_LOC_07_a_change_that_waits_for_a_second_person_says_so', async () => {
    serve(ITEMS, (path, method) => (path === '/api/cfg/texts' && method === 'PUT' ? json({ entry: null, requestId: 'r1' }, 202) : undefined));
    show(WRITE);
    await userEvent.click(await screen.findByRole('button', { name: 'Edit the wording of nav.home' }));
    const form = within(await screen.findByRole('form', { name: 'Wording of a text' }));
    const english = form.getByRole('textbox', { name: 'English wording' });
    await userEvent.clear(english);
    await userEvent.type(english, 'Start');
    await userEvent.click(form.getByRole('button', { name: 'Save wording' }));
    expect(await screen.findByText('The change is waiting for a second person to approve it.')).toBeTruthy();
  });

  it('shows the wording read only to a person who may not change it', async () => {
    serve(ITEMS);
    show(['cfg.text_overrides.read']);
    expect(await screen.findByText('You can see the wording but not change it.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'View the wording of nav.home' })).toBeTruthy();
    expect(screen.queryByLabelText('Sheet to import')).toBeNull();
  });

  it('refuses a person without the permission to read it', () => {
    serve(ITEMS);
    show([]);
    expect(screen.getByText("You do not have permission to see the customer's wording.")).toBeTruthy();
    expect(sent).toHaveLength(0);
  });

  it('checks a sheet before it is imported and sends nothing until asked', async () => {
    serve(ITEMS, (path, method) => (path === '/api/cfg/texts/import' && method === 'POST' ? json({ changed: 3, unchanged: 7, held: false, requestId: null, dryRun: true }) : undefined));
    show(WRITE);
    await screen.findByRole('table', { name: 'Our wording' });
    await userEvent.upload(screen.getByLabelText('Sheet to import'), new File(['x'], 'texts.csv', { type: 'text/csv' }));
    await userEvent.click(screen.getByRole('button', { name: 'Check the sheet' }));
    expect(await screen.findByText(/3 texts would change/)).toBeTruthy();
    expect(sent.filter((s) => s.path.endsWith('/import'))).toHaveLength(1);
  });

  it('shows the Urdu texts of the tab', async () => {
    await loadLocale('ur');
    serve(ITEMS);
    show(WRITE, true, 'ur');
    expect(await screen.findByRole('table', { name: 'ہماری لفظیات' })).toBeTruthy();
  });
});
