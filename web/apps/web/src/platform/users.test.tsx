// The console's people (part G31, review R-3592; FR-ADM-PLT-10): no new link is offered for the second administrator that the installation made while a link from this person would leave nobody able to
// approve; the page says where the link comes from instead.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import UsersPage from './users';
import './console-messages';

vi.mock('./ConsoleApp', () => ({ useConsoleSession: () => ({ can: () => true, me: { id: 'me' } }) }));

const person = { id: 'u2', email: 'second@vendor.test', displayName: 'Second Admin', role: 'platform_admin', status: 'active', activated: false, locked: false, lastSignInAt: null };

function open(user: object, locale: 'en' | 'ur' = 'en') {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify([user]), { status: 200, headers: { 'Content-Type': 'application/json' } })));
  render(<I18nRoot locale={locale}><ToastProvider><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><UsersPage /></QueryClientProvider></ToastProvider></I18nRoot>);
}
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('platform users', () => {
  it('FR-ADM-PLT-10 G31 offers no new link for the second administrator of the installation and says where it comes from', async () => {
    open({ ...person, linkOnServer: true });
    const row = (await screen.findByText('second@vendor.test')).closest('tr')!;
    expect(row.textContent).toContain('A new link comes from the server');
    await userEvent.click(within(row).getByRole('button'));
    expect((await screen.findAllByRole('menuitem')).map((x) => x.textContent)).not.toContain('Send a new link');
    expect(screen.queryByRole('menuitem', { name: /link/i })).toBeNull();
  });

  it('FR-ADM-PLT-10 offers it for everybody else who has not signed in yet', async () => {
    open({ ...person, linkOnServer: false });
    const row = (await screen.findByText('second@vendor.test')).closest('tr')!;
    expect(row.textContent).not.toContain('comes from the server');
    await userEvent.click(within(row).getByRole('button'));
    expect(await screen.findByRole('menuitem', { name: /link/i })).toBeTruthy();
  });

  it('FR-KRN-LOC-03 G31 says it in Urdu too', async () => {
    open({ ...person, linkOnServer: true }, 'ur');
    expect(await screen.findByText(/نیا لنک سرور سے بنتا ہے/)).toBeTruthy();
  });
});
