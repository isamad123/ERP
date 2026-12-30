// Hand-written client of the pay set-up (slice S1.34a; contract "Pay set-up API"): generating the periods of a tax year, changing a
// period's dates before it opens, the payroll calendar and the readiness checklist. Pay groups and their periods are read (and pay
// groups written) through the generated routes by the engine. The server checks every request again; the screens show its
// answers as confirmed, never assumed (spec 13 STA-06). No amount of a pay group is part of these answers (GHR-06).
import type { CompanyAccountChoice } from './payments';
import { requestJson } from './client';
import { everyRow } from './every-page';

const enc = encodeURIComponent;

export type PeriodStatus = 'future' | 'open' | 'processing' | 'closed';
/** Every word the server can answer (PayCalendarService): READINESS_STATUSES is tested against the texts of the page. */
export const READINESS_STATUSES = ['passed', 'failed', 'not_available', 'not_configured'] as const;
export type ReadinessStatus = (typeof READINESS_STATUSES)[number];

export interface GroupOption { id: string; companyId?: string; currencyCode?: string; code: string; nameI18n: Record<string, string>; frequency: 'monthly' | 'semi_monthly' | 'bi_weekly' | 'weekly'; isActive: boolean; earlyReleaseEnabled?: boolean }

export interface CalendarPeriod {
  id: string;
  companyId: string;
  payGroupId: string;
  payGroupCode: string | null;
  periodNo: number;
  taxYear: number;
  startDate: string;
  endDate: string;
  cutOffDate: string;
  paymentDate: string;
  status: PeriodStatus;
  daysToCutOff: number;
  daysToPayment: number;
  rowVersion: number;
}

export interface ReadinessEmployee { employmentId: string; employeeNo: string }
export interface ReadinessItem { code: string; labelKey: string; slice: string; requirement: string; optional?: boolean; status: ReadinessStatus; count: number; employees: ReadinessEmployee[] }
export interface Readiness { periodId: string; payGroupId: string; ready: boolean; summary: { passed: number; failed: number; notAvailable: number }; items: ReadinessItem[] }

export const WEEKDAYS = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'] as const;
export type Weekday = (typeof WEEKDAYS)[number];

/** S1.75b (R-2064): one approved rate of a pay period, or an earlier one it replaced. Rates are decimal text. */
export interface PeriodRate { id: string; rate: string; rateDate: string; sourceKind: 'reference' | 'manual'; source: string | null }
export interface PeriodRateCurrency { currencyCode: string; needed: boolean; current: PeriodRate | null; pending: { requestId: string; mine: boolean } | null; history: PeriodRate[] }
export interface PeriodRates { payPeriodId: string; companyId: string; currencyCode: string; periodStart: string; periodEnd: string; closed: boolean; fixed: boolean; currencies: PeriodRateCurrency[] }
export interface PeriodRateBody { fromCurrency: string; referenceRateId?: string; rate?: string; rateDate?: string; source?: string; reason?: string }

/** S1.75b (R-2069): where the payroll of each pay group stands; totals only with the salary class, in the run's own currency. */
export interface CompanyRun {
  id: string; runNo: string; kind: string; status: string; currencyCode: string; employees: number | null; incomplete: number; blocking: number; warnings: number;
  payments: { batches: number; paid: number } | null; journal: { waiting: number; exported: number } | null; totals: { gross: number | null; net: number | null; employer: number | null } | null;
}
export interface CompanyPayRow {
  companyId: string; payGroupId: string; code: string; nameI18n: Record<string, string>; currencyCode: string; day: string;
  period: { id: string; startDate: string; endDate: string; cutOffDate: string; paymentDate: string; status: PeriodStatus } | null; missingRates: string[]; runs: CompanyRun[];
}

export const payApi = {
  groups: async () => ({ items: await everyRow<GroupOption>('/api/hrm/pay-groups') }),
  /** The company's own bank accounts as a pay group's form offers them (R-3271). */
  bankAccounts: (companyId: string, signal?: AbortSignal) => requestJson<{ accounts: CompanyAccountChoice[] }>('GET', `/api/hrm/pay-groups/bank-accounts?companyId=${enc(companyId)}`, { ...(signal ? { signal } : {}) }),
  calendar: (payGroupId: string | null, taxYear: number | null) => {
    const params = new URLSearchParams();
    if (payGroupId) params.set('payGroupId', payGroupId);
    if (taxYear) params.set('taxYear', String(taxYear));
    const query = params.toString();
    return requestJson<{ items: CalendarPeriod[]; more: boolean }>('GET', `/api/hrm/pay-calendar${query ? `?${query}` : ''}`);
  },
  generate: (payGroupId: string, body: { taxYear: number; weekStartsOn?: Weekday }) =>
    requestJson<{ payGroupId: string; taxYear: number; count: number }>('POST', `/api/hrm/pay-groups/${enc(payGroupId)}/periods/generate`, { body }),
  change: (periodId: string, body: { cutOffDate?: string; paymentDate?: string; rowVersion: number }) =>
    requestJson<{ id: string; rowVersion: number }>('PUT', `/api/hrm/pay-periods/${enc(periodId)}`, { body }),
  removePeriods: (payGroupId: string, taxYear: number) => requestJson<{ count: number }>('POST', `/api/hrm/pay-groups/${enc(payGroupId)}/periods/remove`, { body: { taxYear } }),
  readiness: (periodId: string) => requestJson<Readiness>('GET', `/api/hrm/pay-periods/${enc(periodId)}/readiness`),
  rates: (periodId: string) => requestJson<PeriodRates>('GET', `/api/hrm/pay-periods/${enc(periodId)}/rates`),
  referenceRates: (periodId: string, currency: string) =>
    requestJson<{ items: { id: string; type: string; rateDate: string; rate: string }[] }>('GET', `/api/hrm/pay-periods/${enc(periodId)}/reference-rates?currency=${enc(currency)}`),
  /** The rate goes as the digits typed, never through a float. */
  askRate: (periodId: string, { rate, ...rest }: PeriodRateBody) =>
    requestJson<{ requestId: string }>('POST', `/api/hrm/pay-periods/${enc(periodId)}/rates`, { rawBody: JSON.stringify(rest).replace(/}$/, rate && /^\d+(\.\d+)?$/.test(rate) ? `,"rate":${rate}}` : '}') }),
  companies: (day: string | null) => requestJson<{ companies: number; more: boolean; items: CompanyPayRow[] }>('GET', `/api/hrm/pay/companies${day ? `?day=${enc(day)}` : ''}`),
};
