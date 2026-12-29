// Slice G4 (FR-HRM-EMP-06, FR-HRM-EMP-18, GHR-02; R-3626, R-3628): HR's page about payment accounts, fed with a real answer of the server (tests/WebAnswers): shares, a second account, one that replaces the
// first in one request, the answer to "somebody else has this account", and a full number that stays in its row only.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import REAL from '../../../../../../tests/WebAnswers/bank-accounts.json';
import { ShellValueProvider } from '../../shell/context';
import { json, posts, sent, serve, shell } from '../hrm/leave-test-kit';
import BankPanel from './employee-bank';

const IBAN = 'PK36SCBL0000001123456702';
const NUMBER = '01123456702';
const bankId = REAL.items[0]!.bankId;
const BANKS = { items: [{ id: bankId, code: 'OWN', nameI18n: { en: 'Own Bank' }, isActive: true }, { id: 'k2', code: 'TWO', nameI18n: { en: 'Second Bank' }, isActive: true }], next: null };
const ONE = { ...REAL, items: [{ ...REAL.items[0]!, id: 'm', splitKind: 'remainder', splitValue: null, validFrom: '2020-01-01', validTo: null, rowVersion: 4 }], pending: [] };
const RIGHTS = ['hrm.employee_bank_accounts.read', 'hrm.employee_bank_accounts.create', 'hrm.employee_bank_accounts.update', 'hrm.employee_bank_accounts.reveal', 'hrm.person_duplicate_cases.update', 'ref.banks.read'];
const SAME = { title: 'errors.hrm.bank_account.possible_duplicates', status: 409, matches: [{ matchKind: 'bank_account', inScope: true, personId: 'p2', personNo: 'P-2', name: 'Sara Khan' }, { matchKind: 'bank_account', inScope: false, personId: null, personNo: null, name: null }] };

let client: QueryClient;
function open(list: unknown = REAL, answer: (body: Record<string, unknown>) => Response = () => json({ status: 'pending', requestId: 'r1' }, 202), rights = RIGHTS) {
  serve((method, url, body) => (url.startsWith('/api/ref/banks') ? json(BANKS) : url.endsWith('/reveal') ? json({ id: 'm', accountNumber: NUMBER, iban: IBAN }) : method === 'POST' ? answer(body!) : json(list)));
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(<MemoryRouter><I18nRoot locale="en"><ToastProvider><QueryClientProvider client={client}><ShellValueProvider value={shell(rights)}>
    <BankPanel employmentId="e1" canWrite={rights.includes(RIGHTS[1]!)} canChange={rights.includes(RIGHTS[2]!)} />
  </ShellValueProvider></QueryClientProvider></ToastProvider></I18nRoot></MemoryRouter>);
}
const caches = () => JSON.stringify([client.getQueryCache().getAll().map((q) => q.state), client.getMutationCache().getAll().map((m) => m.state)]);
const choose = async (label: RegExp, option: RegExp) => { await userEvent.click(await screen.findByRole('button', { name: label })); await userEvent.click(await screen.findByRole('option', { name: option })); };
const type = (label: RegExp, value: string) => fireEvent.change(screen.getByRole('textbox', { name: label }), { target: { value } });
async function add() {
  await userEvent.click(await screen.findByRole('button', { name: 'Add' }));
  await choose(/ Bank$/, /Second Bank/);
  type(/Name on the account/, 'Ali Khan');
  type(/^IBAN/, IBAN);
}

beforeEach(() => vi.spyOn(console, 'error').mockImplementation(() => undefined));
afterEach(() => { cleanup(); vi.useRealTimers(); vi.restoreAllMocks(); vi.unstubAllGlobals(); });

describe('FR-HRM-EMP-06 payment accounts on the employee page', () => {
  it('shows the real answer: each share in words, what ends, and that the employee asked for a change', async () => {
    open();
    const table = await screen.findByRole('table', { name: 'Bank accounts' });
    expect(within(table).getAllByRole('row')).toHaveLength(REAL.items.length + 1);
    expect(within(table).getByText('25 percent of the pay')).toBeTruthy();
    expect(screen.getByText(/One of them is a request of the employee/)).toBeTruthy();
    expect(within(table).getAllByRole('button', { name: 'Change' })).toHaveLength(REAL.items.filter((a) => !a.validTo).length); // what has ended is history
  });

  it('adds a second account for a percentage; the first one keeps the rest', async () => {
    open(ONE);
    await add();
    await choose(/What goes to this account/, /percentage/);
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('Fill this in.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    type(/^Percent/, '30');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]!.body).toEqual({ changes: [{ action: 'add', validFrom: ONE.firstDay, paymentMode: 'bank_transfer', bankId: 'k2', accountTitle: 'Ali Khan', iban: IBAN, splitKind: 'percent', splitValue: '30' }] });
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(await screen.findByText('Sent for approval by a second person.')).toBeTruthy();
  });

  it('replaces the account in one request, and says what happens to the one before', async () => {
    open(ONE);
    await add();
    expect(screen.getByRole('button', { name: /What happens to .*Own Bank/ })).toBeTruthy();
    const save = screen.getByRole('button', { name: 'Save' });
    fireEvent.click(save); fireEvent.click(save); // twice in a hurry: once sent
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect((posts()[0]!.body as { changes: unknown[] }).changes[1]).toEqual({ action: 'end', id: 'm', rowVersion: 4, validTo: ONE.firstDay });
  });

  it('FR-HRM-EMP-18 names who has the same account and sends the answer with the same change', async () => {
    let asked = 0;
    open(ONE, (body) => { asked += 1; return body.duplicates ? json({ status: 'pending' }, 202) : json(SAME, 409); });
    await add();
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('Somebody else has this account')).toBeTruthy();
    expect(screen.getByText('Sara Khan')).toBeTruthy();
    expect(screen.getByText('A person outside your records')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'They are different people' }));
    await waitFor(() => expect(asked).toBe(2));
    const [first, second] = posts().map((p) => p.body as { changes: unknown[]; duplicates?: string });
    expect(second).toEqual({ ...first, duplicates: 'distinct' });
  });

  it('FR-HRM-EMP-18 without the right to decide it, the case can only be sent for review', async () => {
    open(ONE, (body) => (body.duplicates ? json({ status: 'pending' }, 202) : json(SAME, 409)), RIGHTS.filter((r) => !r.startsWith('hrm.person_duplicate')));
    await add();
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Send for review' }));
    expect(screen.queryByRole('button', { name: 'They are different people' })).toBeNull();
    await waitFor(() => expect(posts()[1]!.body).toMatchObject({ duplicates: 'review' }));
  });

  it('R-3714 after somebody else changed the account the form says what, keeps what was typed and goes through on the next press', async () => {
    let list: typeof ONE = ONE;
    serve((method, url, body) => {
      if (url.startsWith('/api/ref/banks')) return json(BANKS);
      if (method !== 'POST') return json(list);
      if ((body as { changes: { rowVersion: number }[] }).changes[0]!.rowVersion === 5) return json({ status: 'pending', requestId: 'r1' }, 202);
      list = { ...ONE, items: [{ ...ONE.items[0]!, accountTitle: 'Ayesha K. Khan', rowVersion: 5 }] };
      return json({ title: 'errors.data.concurrency_conflict', status: 409 }, 409);
    });
    client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(<MemoryRouter><I18nRoot locale="en"><ToastProvider><QueryClientProvider client={client}><ShellValueProvider value={shell(RIGHTS)}><BankPanel employmentId="e1" canWrite canChange /></ShellValueProvider></QueryClientProvider></ToastProvider></I18nRoot></MemoryRouter>);
    await userEvent.click(await screen.findByRole('button', { name: 'Change' }));
    type(/^IBAN/, IBAN);
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    const meanwhile = await within(screen.getByRole('dialog')).findByRole('listitem');
    expect(meanwhile.textContent).toBe('Name on the account: Ayesha K. Khan');
    expect((screen.getByRole('textbox', { name: /^IBAN/ }) as HTMLInputElement).value).toBe(IBAN);
    expect((screen.getByRole('textbox', { name: /Name on the account/ }) as HTMLInputElement).value).toBe('Ayesha K. Khan'); // not touched here: theirs stands
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts()).toHaveLength(2));
    expect((posts()[1]!.body as { changes: unknown[] }).changes[0]).toMatchObject({ id: 'm', rowVersion: 5, iban: IBAN, accountTitle: 'Ayesha K. Khan' });
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('R-3716 names the account that is planned for later and offers the new one until then', async () => {
    open({ ...ONE, items: [{ ...ONE.items[0]!, validTo: '2099-02-01' }, { ...ONE.items[0]!, id: 'p', accountTitle: 'Planned', validFrom: '2099-02-01' }] });
    await add();
    expect(screen.getByText(/Planned.*already gets what is left of the pay from/)).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect((posts()[0]!.body as { changes: unknown[] }).changes).toEqual([expect.objectContaining({ action: 'add', validTo: '2099-02-01' }), expect.objectContaining({ action: 'end', id: 'm' })]);
  });

  it('FR-XM-32 offers no change of the reader\'s own accounts and says where to ask', async () => {
    open({ ...ONE, own: true });
    expect(await screen.findByText(/These are your own accounts\. Ask for a change on My profile/)).toBeTruthy();
    for (const name of ['Add', 'Change', 'End']) expect(screen.queryByRole('button', { name })).toBeNull();
  });

  it('puts the word of the server at the field, and keeps what was typed when no answer came', async () => {
    let fail = true;
    open(ONE, () => { if (fail) return json({ title: 'errors.data.invalid_request', status: 400, errors: { 'changes[0].iban': ['errors.hrm.bank_account.iban_invalid'] } }, 400); throw new TypeError('gone'); });
    await add();
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(screen.getByRole('textbox', { name: /^IBAN/ }).getAttribute('aria-invalid')).toBe('true'));
    fail = false;
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts()).toHaveLength(2));
    expect(((await screen.findByRole('textbox', { name: /^IBAN/ })) as HTMLInputElement).value).toBe(IBAN);
    expect(screen.queryByText('Sent for approval by a second person.')).toBeNull();
    expect(caches()).not.toContain(IBAN); // what is typed is in no cache
  });

  it('GHR-02 R-3628 a full number is in its row only and goes on a press and after the seconds', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    open(ONE);
    fireEvent.click(await screen.findByRole('button', { name: /^Show/ }));
    expect(await screen.findByText(IBAN)).toBeTruthy();
    expect(caches()).not.toContain(IBAN);
    expect(caches()).not.toContain(NUMBER);
    act(() => { vi.advanceTimersByTime(REAL.revealSeconds * 1000 + 500); });
    await waitFor(() => expect(screen.queryByText(IBAN)).toBeNull());
    expect(sent.filter((c) => c.url.endsWith('/reveal'))).toHaveLength(1);
  });
});
