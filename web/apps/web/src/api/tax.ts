// Hand-written client of the income tax services of slice S1.36b (FR-HRM-PAY-19 to PAY-22, GHR-06, GHR-08): the employee's own declarations, the verifier's queue and line decisions,
// previous-employer income of an employment, the statutory table versions, the read-only preview of new table or rule versions over a run, and the plain-language figures of one result's
// income tax. Money is an exact decimal: amounts arrive as decimal strings (read back as strings even if a number is sent) and are written as JSON numbers from validated decimal text,
// never through a floating-point number. No statutory value is supplied here: tables come from a validated country pack or from the customer.
import { sendText } from './client';
import { everyRow } from './every-page';

const enc = encodeURIComponent;

export type DeclarationStatus = 'draft' | 'submitted' | 'verified' | 'rejected';
export type LineStatus = 'pending' | 'verified' | 'rejected';

export interface DeclarationLine {
  id: string; kind: string; declaredAmount: string | null; verifiedAmount: string | null; status: LineStatus; reason: string | null; decidedAt: string | null; fileIds: string[];
  /** S1.54c G3: the count a per-unit credit is for (children, for example), declared and verified; null when the kind takes none or amounts are hidden. */
  declaredUnits?: number | null; verifiedUnits?: number | null;
}
export interface Declaration {
  id: string; companyId?: string; employmentId?: string; employeeNo?: string | null; taxYear: number; status: DeclarationStatus; submittedAt: string | null; decidedAt: string | null;
  rejectReason: string | null; instanceId?: string | null; rowVersion: number; amountsShown?: boolean; canDecide?: boolean; lines: DeclarationLine[];
}
export interface MyDeclarations { employmentId: string; employeeNo: string | null; companyId: string; currentTaxYear: number | null; creditKinds: string[]; unitKinds?: string[]; declarations: Declaration[] }
export interface DeclarationLineBody { id?: string; kind: string; declaredAmount: string; fileIds: string[]; units?: number }
export interface Submitted { id: string; status: DeclarationStatus; instanceId: string; lines: number; rowVersion: number }

export interface QueueRow {
  id: string; companyId: string; employmentId: string; employeeNo: string | null; taxYear: number; status: DeclarationStatus; submittedAt: string | null; decidedAt: string | null;
  pending: number; verified: number; rejected: number;
}
export interface QueuePage { total: number; page: number; pageSize: number; items: QueueRow[] }
export interface LineDecisionBody { decision: 'verify' | 'reject'; verifiedAmount?: string; reason?: string; verifiedUnits?: number }

export interface PreviousIncome { id: string; taxYear: number; employerName: string; taxableIncome: string | null; taxDeducted: string | null; fileId: string | null; rowVersion: number }
export interface PreviousIncomeView { employmentId: string; amountsShown: boolean; pending: { requestId: string; requestedAt: string; mine: boolean }[]; items: PreviousIncome[] }
export interface PreviousIncomeBody {
  action: 'add' | 'change' | 'remove'; id?: string; taxYear: number; employerName: string; taxableIncome?: string; taxDeducted?: string; fileId?: string; rowVersion?: number;
}
export interface HeldAnswer { id?: string; status: 'applied' | 'pending'; requestId?: string; action?: string }

export type TableKind = 'slab' | 'rate' | 'ceiling' | 'lookup';
export const TABLE_KINDS: readonly TableKind[] = ['slab', 'rate', 'ceiling', 'lookup'];
export interface TableRow { seq: number; lowerBound: string | null; upperBound: string | null; fixedAmount: string | null; rate: string | null; key: string | null; currencyCode: string | null }
export interface TableVersion {
  id: string; code: string; kind: string; companyId: string | null; source: 'pack' | 'tenant' | string; packVersion: string | null; validFrom: string; validTo: string | null;
  description: Record<string, string>; fixedReason: null | 'effective' | 'used by a pay run' | string; rows: TableRow[];
  /** No calculated run reaches the first day of this newest version: it can be corrected or taken away from that day, by two people (G7, R-3764). */
  correctable: boolean; rowVersion: number;
}
export interface TableRowBody { seq: number; lowerBound?: string; upperBound?: string; fixedAmount?: string; rate?: string; key?: string; currencyCode?: string }
export interface TableBody { code: string; kind: string; companyId?: string; validFrom: string; description: { en: string; ur?: string }; rows: TableRowBody[]; acceptWarnings?: boolean }
/** Something in a table that may be a mistake (G24, R-3857): the server text that says what, and the amounts or the row it is about. */
export interface TableWarning { code: string; textKey: string; value: string; seq: number }

export interface PreviewEmployee { employmentId: string; employeeNo: string | null; oldTax: string | null; newTax: string | null; difference: string | null; oldProblem: string | null; newProblem: string | null }
export interface PreviewAnswer {
  runId: string; runNo: string; currencyCode: string; versions: { id: string; kind: 'table' | 'tax_rule'; code: string; validFrom: string | null }[]; employees: PreviewEmployee[]; truncated: boolean;
  totals: { employees: number; oldTax: string | null; newTax: string | null; difference: string | null };
}
export interface RunOption { id: string; runNo: string; companyId: string; status: string }

export interface TaxBreakdown {
  thisPeriodRegular: string | null; thisPeriodInMonth: string | null; thisPeriodAveraged: string | null; thisPeriodSeparate: string | null; thisPeriodExempt: string | null;
  earlierTaxable: string | null; earlierSeparateIncome: string | null; previousIncome: string | null; previousTax: string | null; projected: string | null; periodsLeft: number | null; exemptByCap?: string | null;
  creditsAgainstIncome: string | null; annualIncome: string | null; creditsAgainstTax: string | null; annualTax: string | null; averagedExtraTax: string | null; taxDeducted: string | null;
  separateTax: string | null; amount: string | null; trueUp: null | 'year_end' | 'leaver' | string; refund: boolean;
}
export interface TaxExplanation {
  resultId: string; payRunId: string; employmentId: string; taxYear: number | null; amount: string | null; problem: string | null; rule: string | null; ruleVersionId: string | null;
  projection: string | null; tables: { code: string; versionId: string; validFrom: string; kind: string }[] | null; breakdown: TaxBreakdown | null;
}

// Every member of these answers and bodies that is money, a bound or a rate: read as text, written as a JSON number with the digits typed.
const DECIMAL_MEMBERS = [
  'declaredAmount', 'verifiedAmount', 'taxableIncome', 'taxDeducted', 'lowerBound', 'upperBound', 'fixedAmount', 'rate', 'oldTax', 'newTax', 'difference', 'amount',
  'thisPeriodRegular', 'thisPeriodInMonth', 'thisPeriodAveraged', 'thisPeriodSeparate', 'thisPeriodExempt', 'earlierTaxable', 'earlierSeparateIncome', 'previousIncome', 'previousTax',
  'projected', 'creditsAgainstIncome', 'annualIncome', 'creditsAgainstTax', 'annualTax', 'averagedExtraTax', 'separateTax',
];
const READ = new RegExp(`"(${DECIMAL_MEMBERS.join('|')})"\\s*:\\s*(-?\\d+(?:\\.\\d+)?(?:[eE][+-]?\\d+)?)`, 'g');
const WRITE_MARK = /\{"__dec":"(-?\d+(?:\.\d+)?)"\}/g;

/** Reads an answer's text with its decimal members as strings (exact digits). */
export function exactJson<T>(text: string): T {
  return JSON.parse(text.replace(READ, (_m, key: string, number: string) => `"${key}":"${number}"`)) as T;
}

/** Writes a body with its decimal members as JSON numbers with the digits typed (validated before: digits and one point). */
export function decimalJson(body: unknown): string {
  return JSON.stringify(body, (key, value: unknown) => (DECIMAL_MEMBERS.includes(key) && typeof value === 'string' && /^-?\d+(\.\d+)?$/.test(value) ? { __dec: value } : value)).replace(WRITE_MARK, '$1');
}

const get = async <T>(path: string, signal?: AbortSignal): Promise<T> => exactJson<T>(await sendText('GET', path, undefined, signal));
const write = async <T>(method: string, path: string, body: unknown, signal?: AbortSignal): Promise<T> => exactJson<T>((await sendText(method, path, decimalJson(body), signal)) || '{}');
const query = (values: Record<string, string | number | undefined>) => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== '').map(([k, v]) => `${k}=${enc(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

export const taxApi = {
  mine: (signal?: AbortSignal) => get<MyDeclarations>('/api/hrm/me/tax-declarations', signal),
  /** Saves the pending lines of the year (first save creates the declaration, 201); pending lines left out are removed, decided lines are never sent. */
  save: (taxYear: number, lines: DeclarationLineBody[], employmentId?: string) =>
    write<Declaration>('PUT', `/api/hrm/me/tax-declarations/${taxYear}`, { ...(employmentId ? { employmentId } : {}), lines }),
  submit: (taxYear: number, employmentId?: string) => write<Submitted>('POST', `/api/hrm/me/tax-declarations/${taxYear}/submit${query({ employmentId })}`, {}),
  queue: (filter: { status?: string; taxYear?: number; page?: number; pageSize?: number }, signal?: AbortSignal) => get<QueuePage>(`/api/hrm/tax-declaration-queue${query(filter)}`, signal),
  declaration: (id: string, signal?: AbortSignal) => get<Declaration>(`/api/hrm/tax-declaration-views/${enc(id)}`, signal),
  decide: (id: string, lineId: string, body: LineDecisionBody) => write<Declaration>('POST', `/api/hrm/tax-declarations/${enc(id)}/lines/${enc(lineId)}/decide`, body),
  previous: (employmentId: string, signal?: AbortSignal) => get<PreviousIncomeView>(`/api/hrm/employments/${enc(employmentId)}/previous-employer-income`, signal),
  changePrevious: (employmentId: string, body: PreviousIncomeBody) => write<HeldAnswer>('POST', `/api/hrm/employments/${enc(employmentId)}/previous-employer-income`, body),
  tables: (code?: string, signal?: AbortSignal) => get<{ items: TableVersion[] }>(`/api/hrm/pay/tax/tables${query({ code })}`, signal),
  addTable: (body: TableBody) => write<HeldAnswer>('POST', '/api/hrm/pay/tax/tables', body),
  correctTable: (id: string, body: { reason: string; rowVersion: number } & ({ takeAway: true } | { description: { en: string; ur?: string }; rows: TableRowBody[]; acceptWarnings?: boolean })) =>
    write<HeldAnswer>('POST', `/api/hrm/pay/tax/tables/${enc(id)}/correct`, body),
  /** The versions of the income tax rules by name, for the preview (gap part G2). */
  rules: (signal?: AbortSignal) => get<{ items: { versionId: string; code: string; version: number; status: string; validFrom: string }[] }>('/api/hrm/pay/tax/rules', signal),
  preview: (body: { runId: string; versionIds: string[]; employmentIds?: string[] }) => write<PreviewAnswer>('POST', '/api/hrm/pay/tax/preview', body),
  explanation: (resultId: string, signal?: AbortSignal) => get<TaxExplanation>(`/api/hrm/pay-results/${enc(resultId)}/tax-explanation`, signal),
  /** The calculated runs the person may read (the generated list of the run table, in their data scope), newest first as the server orders them. */
  runs: async (signal?: AbortSignal): Promise<RunOption[]> =>
    (await everyRow<RunOption>('/api/hrm/pay-runs?sort=-runNo', signal)).filter((r) => r.status !== 'cancelled' && r.status !== 'created' && r.status !== 'inputs_imported'),
};
