// Translations of master data names (slice S1.74c, FR-KRN-LOC-05): the missing counts, a name saved with its row version, a person who may only
// read, a person who may not see it, the sheet checked before it is applied, and Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { accessFacts } from '../../navigation/screens';
import { ShellValueProvider, type ShellValue } from '../../shell/context';
import TranslationsScreen from './translations';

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

interface Sent { method: string; url: string; body: unknown }
const sent: Sent[] = [];
function serve() {
  sent.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const [path = ''] = url.split('?');
    const method = init?.method ?? 'GET';
    sent.push({ method, url, body: typeof init?.body === 'string' ? JSON.parse(init.body) : init?.body });
    if (path === '/api/cfg/translations/tables') return json([{ code: 'hrm.grades', rows: 2, missing: { ur: 1 } }]);
    if (path === '/api/cfg/translations/rows') return json({ languages: ['ur'], total: 1, rows: [{ id: 'g1', values: { en: 'Manager' }, rowVersion: 3 }] });
    if (path === '/api/cfg/translations/rows/g1') return json({ id: 'g1' });
    if (path === '/api/cfg/translations/import') return url.includes('dryRun=true') ? json({ changed: 2 }) : json({ title: 'errors.translation.file', status: 400, problems: [{ row: 3, error: 'errors.translation.row_unknown' }] }, 400);
    return json({ status: 404, title: 'errors.data.not_found' }, 404);
  }));
}
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function show(permissions: string[], writable = true, locale: 'en' | 'ur' = 'en') {
  render(
    <MemoryRouter><I18nRoot locale={locale}><ToastProvider><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <ShellValueProvider value={shell(permissions, writable)}><TranslationsScreen /></ShellValueProvider>
    </QueryClientProvider></ToastProvider></I18nRoot></MemoryRouter>,
  );
}
const WRITE = ['cfg.translations.read', 'cfg.translations.update'];

describe('FR-KRN-LOC-05 translations of master data names', () => {
  it('shows what is missing and saves a name with its row version', async () => {
    serve();
    show(WRITE);
    expect((await screen.findAllByText(/Grades \(1 missing\)/)).length).toBeGreaterThan(0);
    const field = await screen.findByRole('textbox', { name: 'Name of Manager' });
    const save = screen.getByRole('button', { name: 'Save the name of Manager' });
    expect(save.hasAttribute('disabled')).toBe(true);
    await userEvent.type(field, 'مینیجر');
    await userEvent.click(save);
    await waitFor(() => expect(sent.some((s) => s.method === 'PUT')).toBe(true));
    const put = sent.find((s) => s.method === 'PUT')!;
    expect(put.url).toBe('/api/cfg/translations/rows/g1?table=hrm.grades');
    expect(put.body).toEqual({ values: { ur: 'مینیجر' }, rowVersion: 3 });
  });

  it('lets a person who may only read see but not change', async () => {
    serve();
    show(['cfg.translations.read']);
    const table = within(await screen.findByRole('table', { name: 'Translations of names' }));
    expect(table.getByRole('textbox', { name: 'Name of Manager' }).hasAttribute('readonly')).toBe(true);
    expect(screen.queryByRole('button', { name: 'Save the name of Manager' })).toBeNull();
    expect(screen.queryByLabelText('Load a translated file')).toBeNull();
  });

  it('refuses a person without the permission and asks the server nothing', () => {
    serve();
    show([]);
    expect(screen.getByText('You may not translate master data.')).toBeTruthy();
    expect(sent).toHaveLength(0);
  });

  it('checks a sheet before it applies it and lists the refused rows', async () => {
    serve();
    show(WRITE);
    const file = new File(['table,id,ur\n'], 'translations.csv', { type: 'text/csv' });
    await userEvent.upload(await screen.findByLabelText('Load a translated file'), file);
    await userEvent.click(screen.getByRole('button', { name: 'Check the file' }));
    expect(await screen.findByText('2 names would change.')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Apply the changes' }));
    expect(await screen.findByText('Row 3: The record in this row does not exist.')).toBeTruthy();
  });

  it('works in Urdu', async () => {
    serve();
    show(WRITE, true, 'ur');
    expect(await screen.findByRole('table', { name: 'ناموں کے تراجم' })).toBeTruthy();
  });
});
