// Currencies, rate types, rates and the gap report (S1.74d2, FR-ADM-LOC-03). A rate is never changed: a new one for the same day replaces it.
import { problemOf, requestJson, send } from './client';
import type { Names } from './workflow';

export interface Currency { code: string; name: Names; symbol: string; decimals: number; roundingIncrement: number | null; isActive: boolean }
export interface RateType { id: string; code: string; nameI18n: Names; expectedInterval: string | null; expectedWeekdays: string | null; calendarId: string | null; isActive: boolean }
export interface RateTypeChange { name: Names; isActive: boolean; expectedInterval: string | null; expectedWeekdays: number[] | null; calendarId: string | null }
export interface GapReport { types: { id: string; code: string; name: Names; checked: boolean; pairs: { fromCurrency: string; toCurrency: string; expected: number; missing: number; gaps: { from: string; to: string }[] }[] }[] }
interface Page<T> { items: T[] }

export const currenciesApi = {
  currencies: () => requestJson<Currency[]>('GET', '/api/ref/currencies'),
  saveCurrency: (code: string | null, body: Currency) => requestJson<unknown>(code ? 'PUT' : 'POST', `/api/ref/currencies${code ? `/${code}` : ''}`, { body }),
  types: async () => (await requestJson<Page<RateType>>('GET', '/api/ref/exchange-rate-types?limit=200&sort=code')).items,
  addType: (code: string, name: Names) => requestJson<unknown>('POST', '/api/ref/exchange-rate-types', { body: { code, name } }),
  changeType: (id: string, body: RateTypeChange) => requestJson<unknown>('PUT', `/api/ref/exchange-rate-types/${id}`, { body }),
  calendars: async () => (await requestJson<Page<{ id: string; nameI18n: Names }>>('GET', '/api/ref/calendars?limit=200')).items,
  /** The rate travels as it was typed: a number of this program would lose its last places. */
  addRate: ({ rate, ...body }: { rateTypeId: string; fromCurrency: string; toCurrency: string; rateDate: string; rate: string }) =>
    requestJson<unknown>('POST', '/api/ref/exchange-rates', { rawBody: `${JSON.stringify(body).slice(0, -1)},"rate":${rate}}` }),
  importRates: async (file: File) => {
    const form = new FormData();
    form.append('file', file);
    const response = await send('POST', '/api/ref/exchange-rates/import', { form });
    if (response.ok) return { imported: ((await response.json()) as { imported: number }).imported, problems: [] };
    const problems = ((await response.clone().json().catch(() => ({}))) as { problems?: { row: number; error: string }[] }).problems ?? [];
    if (problems.length > 0) return { imported: 0, problems };
    throw await problemOf(response);
  },
  gaps: (type: string, from: string, to: string) => requestJson<GapReport>('GET', `/api/ref/exchange-rate-gaps?rateTypeId=${type}&from=${from}&to=${to}`),
};
