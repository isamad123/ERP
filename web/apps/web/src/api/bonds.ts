// Hand-written client of the training bond service (slice S1.50b item 7; FR-HRM-LND-06). Amounts arrive as exact decimal numbers in the server's JSON and are shown through the formatters; texts
// in answers are server keys. The employee is named by employee number and resolved through the employee list (the same scope the server applies again).
import { requestJson } from './client';
import { employeesApi } from './employees';

const enc = encodeURIComponent;
const base = '/api/hrm/learning/bonds';

export type BondStatus = 'active' | 'fulfilled' | 'recovered' | 'waived';
export type RecoveryRule = 'full' | 'pro_rata';
export interface Bond {
  id: string; employmentId: string; employeeNo: string | null; name: string | null; status: BondStatus; currencyCode: string; amount: number | null; recoveredAmount: number | null; recoveryRule: RecoveryRule;
  obligationFrom: string | null; obligationUntil: string; note: string | null; waiverPending: boolean; waiverReason: string | null; waivedAt: string | null; recoveredOn: string | null; rowVersion: number;
}
export interface BondBody { employmentId: string; amount: string; currencyCode: string; obligationFrom: string; obligationUntil: string; recoveryRule: RecoveryRule; note?: string }
export interface BondRecovery { bondId: string; status: BondStatus; asOf: string; amount: number; currencyCode: string; rule: RecoveryRule; totalMonths: number; servedMonths: number; steps: string[] }

export const bondsApi = {
  list: (filter: { status?: string }, signal?: AbortSignal) =>
    requestJson<{ total: number; bonds: Bond[] }>('GET', `${base}${filter.status ? `?status=${enc(filter.status)}` : ''}`, signal ? { signal } : {}),
  create: (body: BondBody) => requestJson<{ id: string; status: string; rowVersion: number }>('POST', base, { body }),
  recovery: (id: string, lastWorkingDay: string, signal?: AbortSignal) => requestJson<BondRecovery>('GET', `${base}/${enc(id)}/recovery?lastWorkingDay=${enc(lastWorkingDay)}`, signal ? { signal } : {}),
  requestWaiver: (id: string, reason: string, rowVersion: number) => requestJson<{ id: string; instanceId: string }>('POST', `${base}/${enc(id)}/waiver-request`, { body: { reason, rowVersion } }),
  /** The employment of an employee number inside the caller's scope, or null. */
  employmentOf: async (employeeNo: string, signal?: AbortSignal): Promise<string | null> => {
    const page = await employeesApi.list({ employeeNo: employeeNo.trim(), limit: 2 }, signal);
    return page.items.find((e) => e.employeeNo === employeeNo.trim())?.id ?? null;
  },
};
