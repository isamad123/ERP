// S1.100 item 1 (FR-HRM-SSP-01, FR-HRM-EMP-06): the person's own accounts on "My profile". Masked numbers; one in full on a press, gone after the server's seconds, on leaving, when the window is not looked
// at and never kept in a cache, a title, an address or storage; a refusal in the server's words; nobody else's account. G4 (FR-HRM-MOB-62): the request to change them, fed with the real answers of the server.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { ShellValueProvider } from '../../shell/context';
import REAL from '../../../../../../tests/WebAnswers/my-bank.json';
import WAITING from '../../../../../../tests/WebAnswers/my-bank-waiting.json';
import { json, posts, problem, sent, serve, shell } from './leave-test-kit';
import { MyBankAccounts } from './me-bank';

const IBAN = 'PK36SCBL0000001123456702';
const NUMBER = '01123456702';
const ACCOUNT = { id: 'b1', paymentMode: 'bank_transfer', bankId: 'k1', accountTitle: 'Ali Khan', accountNumber: '***6702', iban: '***6702', splitKind: 'remainder', splitValue: null, validFrom: '2024-03-01', validTo: null, rowVersion: 3 };
const BANKS = { items: [{ id: 'k1', code: 'SCB', nameI18n: { en: 'Standard Bank' }, isActive: false }], next: null };

let client: QueryClient;
const ui = (permissions: string[]) => (
  <MemoryRouter><I18nRoot locale="en"><ToastProvider><QueryClientProvider client={client}><ShellValueProvider value={shell(permissions)}>
    <MyBankAccounts employmentId={undefined} />
  </ShellValueProvider></QueryClientProvider></ToastProvider></I18nRoot></MemoryRouter>
);
function open(reveal: () => Response | Promise<Response>, items: unknown[] = [ACCOUNT], permissions = ['hrm.persons.read', 'ref.banks.read'], more: Record<string, unknown> = {}, post: () => Response = () => json({ status: 'pending', requestId: 'r1' }, 202)) {
  serve((method, url) => (method === 'POST' ? post() : url.endsWith('/reveal') ? (reveal() as Response) : url.includes('/api/hrm/me/bank-accounts') ? json({ ...REAL, revealSeconds: 20, items, upcoming: [], request: null, mayAsk: false, ...more }) : url.includes('/api/ref/banks') ? json(BANKS) : json({}, 404)));
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(ui(permissions));
}
const full = () => json({ id: 'b1', accountNumber: NUMBER, iban: IBAN });
/** The number is nowhere: not on the page, not in any cache, title, address or storage. */
function forgotten() {
  const kept = JSON.stringify([client.getQueryCache().getAll().map((q) => q.state), client.getMutationCache().getAll().map((m) => m.state)]);
  for (const where of [document.body.innerHTML, kept, document.title, window.location.href, JSON.stringify({ ...localStorage }), JSON.stringify({ ...sessionStorage })]) {
    expect(where).not.toContain(IBAN);
    expect(where).not.toContain(NUMBER);
  }
}
const show = async () => { fireEvent.click(await screen.findByRole('button', { name: 'Show the full number' })); await screen.findByText(IBAN); await act(async () => { await Promise.resolve(); }); }; // the clock of the page has started

afterEach(() => { cleanup(); vi.useRealTimers(); vi.restoreAllMocks(); vi.unstubAllGlobals(); });

describe('FR-HRM-SSP-01 FR-HRM-EMP-06 my own bank accounts', () => {
  it('shows them masked with the bank and says whom to ask for a change', async () => {
    open(full);
    expect(await screen.findByText('Standard Bank')).toBeTruthy();
    expect(screen.getAllByText('***6702')).toHaveLength(2);
    expect(screen.getByText(/hidden again after 20 seconds/)).toBeTruthy();
    expect(screen.getByText('You cannot change an account here. Ask HR or payroll in your company.')).toBeTruthy();
    expect(sent.some((c) => c.url.endsWith('/reveal'))).toBe(false); // nothing is revealed (and logged) by opening the page
  });

  it('shows one number on a press and forgets it after the seconds the server names', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    open(full);
    await show();
    expect(screen.getByText(NUMBER)).toBeTruthy();
    act(() => { vi.advanceTimersByTime(19_000); });
    expect(screen.queryByText(IBAN)).toBeTruthy();
    act(() => { vi.advanceTimersByTime(1_500); });
    forgotten();
    expect(screen.getAllByText('***6702')).toHaveLength(2);
    expect(sent.filter((c) => c.url.endsWith('/reveal'))).toHaveLength(1);
  });

  it('forgets it on a press, when the window is not looked at and when the page is left', async () => {
    const page = open(full);
    await show();
    fireEvent.click(screen.getByRole('button', { name: 'Hide the full number' }));
    forgotten();
    await show();
    vi.spyOn(document, 'hidden', 'get').mockReturnValue(true);
    act(() => { document.dispatchEvent(new Event('visibilitychange')); });
    forgotten();
    vi.restoreAllMocks();
    await show();
    page.unmount();
    forgotten();
  });

  it('does not show an answer that comes when nobody looks any more', async () => {
    let answer: (r: Response) => void = () => undefined;
    open(() => new Promise<Response>((resolve) => { answer = resolve; }));
    fireEvent.click(await screen.findByRole('button', { name: 'Show the full number' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/reveal'))).toBe(true));
    vi.spyOn(document, 'hidden', 'get').mockReturnValue(true);
    act(() => { document.dispatchEvent(new Event('visibilitychange')); });
    await act(async () => { answer(full()); await Promise.resolve(); });
    forgotten();
    expect(await screen.findByRole('button', { name: 'Show the full number' })).toBeTruthy();
  });

  it("says a refusal in the server's words and offers no number of an account that has none", async () => {
    open(() => problem('errors.hrm.bank_account.unreadable', 409));
    fireEvent.click(await screen.findByRole('button', { name: 'Show the full number' }));
    expect((await screen.findByRole('alert')).textContent).toMatch(/\w+/);
    expect(screen.getByRole('alert').textContent).not.toContain('errors.');
    cleanup();
    open(full, [{ ...ACCOUNT, paymentMode: 'cash', bankId: null, accountNumber: null, iban: null }], ['hrm.persons.read']);
    expect(await screen.findByText('Cash')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Show the full number' })).toBeNull();
    expect(sent.some((c) => c.url.includes('/api/ref/banks'))).toBe(false); // the names of banks are asked only with that right
  });

  it('says that no account is recorded, and that a list could not be read', async () => {
    open(full, []);
    expect(await screen.findByText('No account is recorded for you today.')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.data.not_found', 404));
    client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(ui(['hrm.persons.read']));
    expect(await screen.findByRole('button', { name: 'Try again' })).toBeTruthy();
  });

  it('R-3167 a refusal without a text of its own is told as one, with its key', async () => {
    open(() => problem('errors.hrm.bank_account.brand_new_rule', 403));
    fireEvent.click(await screen.findByRole('button', { name: 'Show the full number' }));
    expect((await screen.findByRole('alert')).textContent).toBe('The server refused this (errors.hrm.bank_account.brand_new_rule).');
  });
});

describe('FR-HRM-MOB-62 I ask for a change of my own bank account', () => {
  const RIGHTS = ['hrm.persons.read', 'ref.banks.read', 'hrm.change_requests.create'];

  it('shows the real answer: the shares, what starts later and what came of the last request', async () => {
    open(full, REAL.items, RIGHTS, { upcoming: REAL.upcoming, request: REAL.request, mayAsk: true });
    expect(await screen.findByText('25 percent of the pay')).toBeTruthy();
    expect(screen.getByRole('heading', { name: 'Starts later' })).toBeTruthy();
    expect(screen.getByText(/Your request of .* was approved/)).toBeTruthy();
    expect(screen.queryByText('You cannot change an account here. Ask HR or payroll in your company.')).toBeNull();
    expect(screen.getAllByRole('button', { name: 'Ask to stop it' })).toHaveLength(1); // the account with a share; the rest of the pay has to go somewhere
  });

  it('sends the whole change as one request and keeps what was typed nowhere', async () => {
    open(full, [ACCOUNT], RIGHTS, { mayAsk: true });
    await userEvent.click(await screen.findByRole('button', { name: 'Ask for a new account' }));
    const dialog = screen.getByRole('dialog');
    expect(within(dialog).queryByRole('textbox', { name: /Order of payment/ })).toBeNull();
    await userEvent.click(within(dialog).getByRole('button', { name: / How it is paid$/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Cash' }));
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Send the request' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/me/bank-accounts/requests', body: { changes: [
      { action: 'add', validFrom: REAL.firstDay, paymentMode: 'cash', splitKind: 'remainder' }, { action: 'end', id: 'b1', rowVersion: 3, validTo: REAL.firstDay }] } });
    expect(await screen.findByText('Your request is sent. Nothing changes until it is approved.')).toBeTruthy();
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('a typed number is in no cache, title, address or storage, and an unknown outcome is said as one', async () => {
    open(full, [ACCOUNT], RIGHTS, { mayAsk: true }, () => { throw new TypeError('gone'); });
    await userEvent.click(await screen.findByRole('button', { name: 'Ask to change it' }));
    fireEvent.change(screen.getByRole('textbox', { name: /^IBAN/ }), { target: { value: IBAN } });
    await userEvent.click(screen.getByRole('button', { name: 'Send the request' }));
    await waitFor(() => expect(posts()[0]?.body).toMatchObject({ changes: [{ action: 'change', id: 'b1', iban: IBAN, clearAccountNumber: true }] }));
    await screen.findAllByRole('alert');
    expect((screen.getByRole('textbox', { name: /^IBAN/ }) as HTMLInputElement).value).toBe(IBAN); // it stays in the open form
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    forgotten();
  });

  it('while a request waits nothing else can be asked, and it can be taken back', async () => {
    open(full, WAITING.items, RIGHTS, { request: WAITING.request, mayAsk: true });
    expect(await screen.findByText(/waits for approval/)).toBeTruthy();
    expect(screen.getByText(new RegExp(`\\*{4}${WAITING.request.changes[0]!.last4}`))).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Ask for a new account' })).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Take the request back' }));
    await waitFor(() => expect(posts()[0]?.url).toBe(`/api/hrm/me/bank-accounts/requests/${WAITING.request.id}/withdraw`));
  });

  it('reads why it was refused and may ask again', async () => {
    open(full, [ACCOUNT], RIGHTS, { request: { ...WAITING.request, status: 'rejected', decidedAt: WAITING.request.requestedAt, reason: 'The title is not your name.' }, mayAsk: true });
    expect(await screen.findByText(/The title is not your name\./)).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Ask for a new account' })).toBeTruthy();
  });
});
