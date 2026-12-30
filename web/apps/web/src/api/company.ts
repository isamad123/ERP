// Hand-written client of the company set-up pages (slice S1.97; FR-KRN-ORG-05, ORG-07, DOC-04): fiscal calendars with their years and periods, ownership between companies, the files due for review, the
// files under legal hold and the rules of keeping. A percentage travels as the digits typed.
import { fromJson, toJson, type FormValues } from '@erp/engine';
import type { CompanyRelationship, FiscalCalendar, FiscalPeriod } from '@erp/generated/api/org';
import type { RetentionRule, RetentionRuleWrite } from '@erp/generated/api/doc';
import { problemOf, requestJson, send, sendText } from './client';

const enc = encodeURIComponent;
const DECIMALS: ReadonlySet<string> = new Set(['ownershipPercent']);
const exact = async <T,>(method: string, path: string, body?: unknown, signal?: AbortSignal): Promise<T> =>
  fromJson<T>(await sendText(method, path, body === undefined ? undefined : toJson(body as FormValues, DECIMALS), signal) || '{}', DECIMALS);

/** Every page of a generated list; these are set-up data, never people. */
async function all<T>(path: string, signal?: AbortSignal): Promise<T[]> {
  const rows: T[] = [];
  let after: string | null = null;
  do {
    const page: { items: T[]; next: string | null } = await exact('GET', `${path}${path.includes('?') ? '&' : '?'}limit=200${after ? `&after=${enc(after)}` : ''}`, undefined, signal);
    rows.push(...page.items);
    after = page.next;
  } while (after);
  return rows;
}

export type { FiscalCalendar, FiscalPeriod, RetentionRule, RetentionRuleWrite };
export type PeriodStatus = FiscalPeriod['status'];
export type Ownership = Omit<CompanyRelationship, 'ownershipPercent'> & { ownershipPercent: string };
export interface AnyFile { fileId: string; ownerType: string; ownerId: string; fileName: string; documentType: string | null }
/** `ruleOlder`: the rule was saved before the file had its type, so nothing happens to the file by itself until the rule is saved again (R-3309). */
export interface DueFile extends AnyFile { dueOn: string; ruleOlder?: boolean }
export interface HeldFile extends AnyFile { reason: string }

const files = '/api/doc/attachments';
export const companyApi = {
  calendars: (companyId: string, signal?: AbortSignal) => all<FiscalCalendar>(`/api/org/fiscal-calendars?companyId=${enc(companyId)}`, signal),
  addCalendar: (body: { companyId: string; code: string; name: Record<string, string>; pattern: string; startMonth: number; adjustmentPeriods: number }) => requestJson<{ id: string }>('POST', '/api/org/fiscal-calendars', { body }),
  periods: (calendarId: string, signal?: AbortSignal) => all<FiscalPeriod>(`/api/org/fiscal-periods?calendarId=${enc(calendarId)}`, signal),
  addYear: (calendarId: string, body: { fiscalYear: number; startsOn: string; fiftyThreeWeeks: boolean }) => requestJson<unknown>('POST', `/api/org/fiscal-calendars/${enc(calendarId)}/years`, { body }),
  movePeriod: (id: string, body: { status: PeriodStatus; reason: string | null; rowVersion: number }) => requestJson<unknown>('POST', `/api/org/fiscal-periods/${enc(id)}/status`, { body }),

  ownership: (signal?: AbortSignal) => all<Ownership>('/api/org/company-relationships', signal),
  addOwnership: (body: { parentCompanyId: string; subsidiaryCompanyId: string; ownershipPercent: string; validFrom: string; validTo: string | null }) => exact<unknown>('POST', '/api/org/company-relationships', body),
  changeOwnership: (id: string, body: { ownershipPercent: string | null; validTo: string | null; rowVersion: number }) => exact<unknown>('PUT', `/api/org/company-relationships/${enc(id)}`, body),

  due: (signal?: AbortSignal) => requestJson<DueFile[]>('GET', `${files}/retention-review`, { signal }),
  held: (signal?: AbortSignal) => requestJson<HeldFile[]>('GET', `${files}/legal-holds`, { signal }),
  /** Files by a part of their name that the person may read and that nobody holds; `more` when there are others beyond the newest. */
  find: (name: string, signal?: AbortSignal) => requestJson<{ files: AnyFile[]; more: boolean }>('GET', `${files}/holdable?name=${enc(name)}`, { signal }),
  hold: (fileId: string, hold: boolean, reason: string | null) => requestJson<unknown>('PUT', `${files}/${enc(fileId)}/legal-hold`, { body: { hold, reason } }),
  /** The file itself, for whoever may read its record; the server refuses everybody else. */
  content: async (fileId: string): Promise<Blob> => {
    const response = await send('GET', `${files}/${enc(fileId)}/content`);
    if (!response.ok) throw await problemOf(response);
    return await response.blob();
  },
  rules: (signal?: AbortSignal) => all<RetentionRule>('/api/doc/retention-rules', signal),
};
