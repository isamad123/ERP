// The console's test environments (part G31, lines A37 and A38; FR-KRN-TEN-05): why a copy was not made is told in words with the tables and columns, never a value; a copy whose making was cut off
// can be retired; what another person is doing at this moment is said, not hidden behind a key.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import EnvironmentsPage from './environments';
import './console-messages';

vi.mock('./ConsoleApp', () => ({ useConsoleSession: () => ({ can: () => true, me: { id: 'me' } }) }));

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const row = { code: 'acme-uat', customerCode: 'acme', envType: 'uat', status: 'retired', databaseName: 'erp_e_acme_uat', hosts: [], sourceTakenAt: null, maskedAt: null, profileVersions: null, expiresAt: null, allowlistCount: 1, createdAt: '2026-12-28T10:00:00Z' };
const steps = ['register', 'backup', 'restore', 'rehome', 'keys', 'mask', 'admin', 'activate'];
const failed = { kind: 'environment', code: 'acme-uat', status: 'failed', steps, done: steps.slice(0, 5), current: null, failedStep: 'mask', error: 'errors.platform.environment.masking_found', startedAt: '2026-12-28T10:00:00Z', endedAt: '2026-12-28T10:05:00Z', smoke: null, places: ['hrm.courses.url', 'org.org_units.name_i18n'] };

function open(rows: unknown[], progress: Response, retire: Response = new Response(null, { status: 204 }), locale: 'en' | 'ur' = 'en') {
  const asked: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    asked.push(`${init?.method ?? 'GET'} ${url}`);
    return url.includes('/progress') ? progress.clone() : url.includes('/retire') ? retire.clone() : json({ items: rows });
  }));
  render(<I18nRoot locale={locale}><ToastProvider><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><EnvironmentsPage /></QueryClientProvider></ToastProvider></I18nRoot>);
  return asked;
}
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('test environments', () => {
  it('FR-KRN-TEN-05 G31 says why a copy was not made and in which columns, for the latest attempt only', async () => {
    open([{ ...row }, { ...row, createdAt: '2026-12-01T10:00:00Z' }], json(failed));
    const why = await screen.findAllByRole('button', { name: 'Progress of acme-uat' });
    expect(why).toHaveLength(1);
    await userEvent.click(why[0]!);
    const alert = await screen.findByRole('alert');
    expect(alert.textContent).toContain("a real person's name, address or number still stood in these columns");
    expect(alert.textContent).not.toContain('errors.');
    expect(within(within(alert).getByRole('list')).getAllByRole('listitem').map((x) => x.textContent)).toEqual(['hrm.courses.url', 'org.org_units.name_i18n']);
  });

  it('FR-KRN-TEN-05 G31 says so when the console no longer knows how the attempt went', async () => {
    open([row], json({ title: 'errors.platform.not_found' }, 404));
    await userEvent.click(await screen.findByRole('button', { name: 'Progress of acme-uat' }));
    expect(await screen.findByText(/no longer knows how it went/)).toBeTruthy();
  });

  it('FR-KRN-TEN-05 G31 offers to retire a copy that was cut off and tells that it is being made', async () => {
    const asked = open([{ ...row, status: 'creating' }], json(failed), json({ title: 'errors.platform.environment.busy' }, 409));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Retire acme-uat' }));
    const dialog = await screen.findByRole('alertdialog');
    await user.type(within(dialog).getByRole('textbox'), 'the console was restarted');
    await user.click(within(dialog).getByRole('button', { name: 'Retire' }));
    await waitFor(() => expect(asked).toContain('POST /api/platform/environments/acme-uat/retire'));
    expect(await within(dialog).findByText(/being made or removed at this moment/)).toBeTruthy();
  });

  it('FR-KRN-LOC-03 G31 tells the reason in Urdu too', async () => {
    open([row], json(failed), undefined, 'ur');
    await userEvent.click(await screen.findByRole('button', { name: 'acme-uat کی پیش رفت' }));
    expect((await screen.findByRole('alert')).textContent).toContain('ماسکنگ کے بعد بھی');
  });
});
