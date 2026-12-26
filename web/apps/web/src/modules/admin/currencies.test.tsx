// Currencies and rates (S1.74d2, FR-ADM-LOC-03): the exact rate that was typed is sent, an expectation is said by a person and never assumed, a refused file writes nothing, the gaps are shown.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import CurrenciesScreen from './currencies';
import { json, shell, show } from './access-test-support';

const READ = ['ref.currencies.read', 'ref.exchange_rates.read'];
const ALL = [...READ, 'ref.currencies.manage', 'ref.exchange_rates.manage'];
const CURRENCIES = [{ code: 'PKR', name: { en: 'Pakistani rupee' }, symbol: 'Rs', decimals: 2, roundingIncrement: null, isActive: true }, { code: 'USD', name: { en: 'US dollar' }, symbol: '$', decimals: 2, roundingIncrement: null, isActive: true }];
const TYPES = [{ id: 't1', code: 'closing', nameI18n: { en: 'Closing' }, expectedInterval: null, expectedWeekdays: null, calendarId: null, isActive: true }];

interface Sent { method: string; url: string; body: string }
function serve(answers: Record<string, () => Response> = {}) {
  const sent: Sent[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const path = url.split('?')[0] ?? '';
    const method = init?.method ?? 'GET';
    if (method !== 'GET') sent.push({ method, url: path, body: typeof init?.body === 'string' ? init.body : '' });
    const own = answers[`${method} ${path}`];
    if (own) return own();
    if (method !== 'GET') return json({});
    if (path === '/api/ref/currencies') return json(CURRENCIES);
    if (path === '/api/ref/exchange-rate-types') return json({ items: TYPES, next: null });
    if (path === '/api/ref/calendars') return json({ items: [{ id: 'k1', nameI18n: { en: 'Bank days' } }], next: null });
    if (path === '/api/ref/exchange-rates') return json({ items: [{ id: 'r1', rowVersion: 1, rateTypeId: 't1', fromCurrency: 'USD', toCurrency: 'PKR', rateDate: '2026-03-02', rate: 280.5, source: 'manual', supersededAt: null }], next: null });
    if (path.includes('views')) return json([]);
    return json({ items: [], next: null });
  }));
  return sent;
}
const open = (tab: string, permissions = ALL) => show('/settings/currencies', `/settings/currencies?tab=${tab}`, <CurrenciesScreen />, shell(permissions));
const pick = async (user: ReturnType<typeof userEvent.setup>, label: RegExp, option: string) => {
  await user.click(await screen.findByRole('button', { name: label }));
  await user.click(await screen.findByRole('option', { name: option }));
};

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-ADM-LOC-03 currencies and exchange rates', () => {
  it('lists the currencies, and offers no change to a person who may only read', async () => {
    serve();
    open('currencies', READ);
    expect(await screen.findByText('Pakistani rupee')).toBeTruthy();
    expect(screen.queryByRole('button', { name: /New currency|^Change/ })).toBeNull();
  });

  it('assumes no expectation: a working day needs its weekdays and a calendar, chosen by a person', async () => {
    const sent = serve();
    open('types');
    const user = userEvent.setup();
    expect(await screen.findByText('Not said')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Change closing' }));
    await pick(user, /A rate is expected/, 'Every working day');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('Choose the working days and a holiday calendar.')).toBeTruthy();
    expect(sent).toHaveLength(0);
    await user.click(screen.getByRole('checkbox', { name: 'Monday' }));
    await user.click(screen.getByRole('checkbox', { name: 'Friday' }));
    await pick(user, /Holiday calendar/, 'Bank days');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(JSON.parse(sent[0]?.body ?? '')).toEqual({ name: { en: 'Closing' }, isActive: true, expectedInterval: 'working_day', expectedWeekdays: [1, 5], calendarId: 'k1' });
  });

  it('corrects a rate with a new one for the same day and sends the number exactly as it was typed', async () => {
    const sent = serve();
    open('rates');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /USD PKR 2026-03-02/ }));
    const dialog = await screen.findByRole('dialog', { name: 'New rate' });
    await user.type(within(dialog).getByRole('textbox', { name: /^Rate/ }), '123456789.0123456789');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]?.body).toBe('{"rateTypeId":"t1","fromCurrency":"USD","toCurrency":"PKR","rateDate":"2026-03-02","rate":123456789.0123456789}');
  });

  it('names the refused rows of a file, which then writes nothing', async () => {
    serve({ 'POST /api/ref/exchange-rates/import': () => json({ title: 'errors.org.rate_file', problems: [{ row: 3, error: 'errors.org.currency_unknown' }] }, 400) });
    open('rates');
    const user = userEvent.setup();
    await user.upload(await screen.findByLabelText('Rates from a file'), new File(['x'], 'rates.csv', { type: 'text/csv' }));
    await user.click(screen.getByRole('button', { name: 'Import' }));
    expect(await screen.findByText(/Nothing was imported/)).toBeTruthy();
    expect(screen.getByText(/Row 3:/)).toBeTruthy();
  });

  it('shows the days without a rate, and says when a type is not checked', async () => {
    let checked = false;
    serve({ 'GET /api/ref/exchange-rate-gaps': () => json({ types: [{ id: 't1', code: 'closing', name: { en: 'Closing' }, checked, pairs: checked ? [{ fromCurrency: 'USD', toCurrency: 'PKR', expected: 6, missing: 3, gaps: [{ from: '2026-03-03', to: '2026-03-03' }, { from: '2026-03-06', to: '2026-03-09' }] }] : [] }] }) });
    open('gaps');
    const user = userEvent.setup();
    await pick(user, /Rate type/, 'Closing');
    await user.click(screen.getByRole('button', { name: 'Show' }));
    expect(await screen.findByText(/does not say how often/)).toBeTruthy();
    cleanup();
    checked = true;
    open('gaps');
    await pick(user, /Rate type/, 'Closing');
    await user.click(screen.getByRole('button', { name: 'Show' }));
    const row = (await screen.findByText('USD – PKR')).closest('tr');
    expect(within(row as HTMLElement).getByText(/ to /)).toBeTruthy();
  });
});
