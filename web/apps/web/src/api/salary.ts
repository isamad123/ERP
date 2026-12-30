// Hand-written client of the salary pages (slice S1.86; FR-HRM-PAY-02 to -07, GHR-06): pay components with their versions, salary structures, an employee's salary and the one-time pay inputs.
// Every amount, percentage and number of units travels as the digits the server wrote or the person typed, never through a floating-point number. An amount the person may not read is absent.
import { fromJson, toJson, type FormValues } from '@erp/engine';
import { sendText } from './client';

const enc = encodeURIComponent;
const DECIMALS: ReadonlySet<string> = new Set(['amount', 'percent', 'units', 'grossAmount', 'defaultAmount', 'defaultPercent',
  'minimum', 'midpoint', 'maximum', 'salary', 'compaRatio', 'rangePenetration']);

async function call<T>(method: string, path: string, options: { body?: unknown; signal?: AbortSignal | undefined } = {}): Promise<T> {
  const text = await sendText(method, path, options.body === undefined ? undefined : toJson(options.body as FormValues, DECIMALS), options.signal);
  return (text ? fromJson<T>(text, DECIMALS) : undefined) as T;
}

export type Names = Record<string, string>;
export const METHODS = ['fixed', 'percent_of', 'formula', 'table_lookup', 'per_day', 'per_hour', 'attendance_linked', 'manual'] as const;
export type Method = (typeof METHODS)[number];
export const PRO_RATA = ['none', 'calendar_days', 'working_days', 'fixed_30', 'custom'] as const;
export type ProRata = (typeof PRO_RATA)[number];

export interface ComponentRow { id: string; companyId: string; code: string; nameI18n: Names; kind: string; isActive: boolean; isOneTimeAllowed: boolean; payslipOrder: number }
export interface VersionRow {
  id: string; componentId?: string; validFrom: string; validTo: string | null; method: Method; formula: string | null; baseComponentIds: string[]; statutoryTableCode: string | null;
  proRataRule: ProRata; proRataParams: { divisor: number; count: string } | null; statutoryFlags: Record<string, boolean>; taxTreatment: string | null;
}
export interface ComponentDetail extends ComponentRow { rowVersion: number; source: string; incomplete: string[]; currentVersionId: string | null; versions: VersionRow[]; /** The words the company's tax rule and schemes look for (G6). */ words?: PayWords }
export interface PayWords { tax: { word: string; effect: 'added' | 'taken_off' | 'left_out' }[]; other: string[]; kinds: string[] }
export interface VersionBody {
  validFrom: string; method: Method; formula?: string; baseComponentIds?: string[]; statutoryTableCode?: string; proRataRule: ProRata; proRataParams?: { divisor: number; count: string };
  statutoryFlags: Record<string, boolean>; taxTreatment?: string;
}
export interface FormulaCheck { valid: boolean; components: string[]; inputs: string[]; problems: { error: string; name: string | null }[] }

export type AssignRule = { by: 'individual' } | { by: 'grade'; gradeIds: string[] } | { by: 'employee_type'; employeeTypes: string[] };
export interface StructureRow { id: string; companyId: string; code: string; nameI18n: Names; isActive: boolean }
export interface StructureLine {
  id: string; componentId: string; componentCode: string; kind: string; evaluationOrder: number; isMandatory: boolean; currencyCode: string; validFrom: string; validTo: string | null;
  defaultAmount?: string | null; defaultPercent?: string | null;
}
export interface StructureDetail extends StructureRow { assignRule: AssignRule | null; rowVersion: number; asOf: string; components: StructureLine[]; history: StructureLine[]; pending: number }
export interface StructureItem { componentId: string; evaluationOrder: number; defaultAmount: string | null; defaultPercent: string | null; isMandatory: boolean; currencyCode?: string }

export interface InputsWaiting {
  requests: number; mine: number; /** Requests that ended by age, decided by nobody (R-3612). */ ended: number;
  own: { requestId: string; kind: 'entry' | 'cancellation'; requestedAt: string; lines: number; ended: boolean }[]; cancelling: string[];
}

export interface SalaryLine { id: string; componentId: string; componentCode: string; kind: string; units: string | null; amount?: string | null; percent?: string | null }
export interface SalaryRow { id: string; structureId: string; currencyCode: string; validFrom: string; validTo: string | null; current: boolean; /** Corrected from its first day: in force on no day (G7, R-3768). */ replaced: boolean; reasonCode: string | null; grossAmount?: string | null; lines: SalaryLine[] }
export interface SalaryAnswer { employmentId: string; asOf: string; current: SalaryRow | null; history: SalaryRow[]; pending: number; mayChange: boolean; /** The last day of a month payroll locked without this employee: a salary from then or before pays nothing for it. */ lockedUntil?: string | null }
export interface SalaryBody { structureId: string; validFrom: string; reasonCode: string; notes?: string; reason?: string; correction?: true; lines: { componentId: string; amount?: string; percent?: string; units?: string }[] }
/** A change that waits for a second person (202), or one in force at once. */
export interface Saved { status?: 'pending' | 'applied'; requestId?: string }

export interface InputRow {
  id: string; companyId: string; employmentId: string; payPeriodId: string; componentId: string; amount?: string | null; currencyCode: string; units: string | null; sourceType: string; status: string;
}
export interface InputBody { employmentId: string; payPeriodId: string; componentId: string; amount?: string; units?: string; sourceType: 'manual' | 'bonus' }
export interface PersonOf { id: string; employeeNo: string; person?: { firstName?: string; middleName?: string | null; lastName?: string | null } }

// Salary bands (S1.97; FR-HRM-CMP-01, POS-06): a range per grade and currency from a date. A range the person may not read is absent, never empty.
export interface Band { id: string; gradeId: string; gradeCode?: string; gradeName?: Names; currencyCode: string; validFrom: string; validTo: string | null; minimum?: string; midpoint?: string; maximum?: string }
export interface GradeOf { id: string; code: string; name: Names }
export interface BandList { companyId: string; asOf: string; bands: Band[]; gradesWithoutBand: GradeOf[] }
export interface BandBody { companyId: string; gradeId: string; currencyCode: string; minimum: string; midpoint: string; maximum: string; validFrom: string }
export const BAND_STATUSES = ['below', 'above', 'no_band', 'no_salary', 'inside'] as const;
export type BandStatus = (typeof BAND_STATUSES)[number];
export interface BandReportRow {
  employmentId: string; employeeNo: string; gradeId: string | null; status: BandStatus; currencyCode?: string; salary?: string; minimum?: string; midpoint?: string; maximum?: string; compaRatio?: string | null; rangePenetration?: string | null;
}
export interface BandReport { asOf: string; basisComponentCode: string; rows: BandReportRow[]; summary: { total: number; below: number; inside: number; above: number; noBand: number; noSalary: number } }

interface Page<T> { items: T[]; next: string | null }

/** Every page of a list (200 rows each); these lists are set-up data, not people. */
async function all<T>(path: string, signal?: AbortSignal): Promise<T[]> {
  const rows: T[] = [];
  let after: string | null = null;
  do {
    const page: Page<T> = await call<Page<T>>('GET', `${path}${path.includes('?') ? '&' : '?'}limit=200${after ? `&after=${enc(after)}` : ''}`, { signal });
    rows.push(...page.items);
    after = page.next;
  } while (after);
  return rows;
}

const components = '/api/hrm/pay-components';
const structures = '/api/hrm/salary-structures';
const salary = (employmentId: string) => `/api/hrm/employments/${enc(employmentId)}/compensation`;

export const salaryApi = {
  components: (companyId: string, signal?: AbortSignal) => all<ComponentRow>(`${components}?companyId=${enc(companyId)}`, signal),
  component: (id: string, signal?: AbortSignal) => call<ComponentDetail>('GET', `${components}/${enc(id)}/detail`, { signal }),
  addVersion: (id: string, body: VersionBody) => call<ComponentDetail>('POST', `${components}/${enc(id)}/versions`, { body }),
  /** The version of every component in force on a day. */
  versions: (asOf: string, signal?: AbortSignal) => all<VersionRow & { componentId: string }>(`/api/hrm/pay-component-versions?asOf=${enc(asOf)}`, signal),
  checkFormula: (companyId: string, formula: string) => call<FormulaCheck>('POST', '/api/hrm/pay-formulas/check', { body: { companyId, formula } }),
  inputNames: (signal?: AbortSignal) => call<{ items: { name: string; formula: string; labelKey: string }[] }>('GET', '/api/hrm/pay-input-names', { signal }),

  structures: (companyId: string, signal?: AbortSignal) => all<StructureRow>(`${structures}?companyId=${enc(companyId)}`, signal),
  structure: (id: string, asOf?: string, signal?: AbortSignal) => call<StructureDetail>('GET', `${structures}/${enc(id)}/detail${asOf ? `?asOf=${enc(asOf)}` : ''}`, { signal }),
  changeStructure: (id: string, body: { rowVersion: number; reason?: string; assignRule?: AssignRule; components?: { validFrom: string; items: StructureItem[] } }) =>
    call<Saved & Partial<StructureDetail>>('PUT', `${structures}/${enc(id)}`, { body }),
  grades: (companyId: string, signal?: AbortSignal) => all<{ id: string; code: string; nameI18n: Names }>(`/api/hrm/grades?companyId=${enc(companyId)}`, signal),

  bands: (companyId: string, asOf: string, signal?: AbortSignal) => call<BandList>('GET', `/api/hrm/comp/bands?companyId=${enc(companyId)}${asOf ? `&asOf=${enc(asOf)}` : ''}`, { signal }),
  /** Every range of the company, also those that start later. */
  allBands: (companyId: string, signal?: AbortSignal) => all<Band>(`/api/hrm/salary-bands?companyId=${enc(companyId)}`, signal),
  setBand: (body: BandBody) => call<{ id: string }>('POST', '/api/hrm/comp/bands', { body }),
  bandReport: (companyId: string, componentId: string, asOf: string, signal?: AbortSignal) =>
    call<BandReport>('GET', `/api/hrm/comp/band-report?companyId=${enc(companyId)}&basisComponentId=${enc(componentId)}${asOf ? `&asOf=${enc(asOf)}` : ''}`, { signal }),

  salary: (employmentId: string, signal?: AbortSignal) => call<SalaryAnswer>('GET', salary(employmentId), { signal }),
  giveSalary: (employmentId: string, body: SalaryBody) => call<Saved>('POST', salary(employmentId), { body }),

  inputs: (filter: { payPeriodId: string; status?: string; after?: string }, signal?: AbortSignal) =>
    call<Page<InputRow>>('GET', `/api/hrm/pay-inputs?${new URLSearchParams({ ...Object.fromEntries(Object.entries(filter).filter(([, v]) => v)), limit: '100' }).toString()}`, { signal }),
  /** What waits for a second person in the period (R-3415): how many requests, the reader's own ones, and the inputs whose cancellation waits. */
  inputsWaiting: (payPeriodId: string, signal?: AbortSignal) => call<InputsWaiting>('GET', `/api/hrm/pay-inputs/waiting?payPeriodId=${enc(payPeriodId)}`, { signal }),
  takeBack: (requestId: string) => call<unknown>('POST', `/api/hrm/pay-inputs/waiting/${enc(requestId)}/take-back`),
  addInput: (body: InputBody) => call<Saved | undefined>('POST', '/api/hrm/pay-inputs', { body: { items: [body] } }),
  cancelInput: (id: string) => call<Saved | undefined>('POST', `/api/hrm/pay-inputs/${enc(id)}/cancel`),
  /** Who the inputs are about (at most 100 employments a call). */
  people: async (ids: string[], signal?: AbortSignal): Promise<Page<PersonOf>> => {
    let answer: Page<PersonOf> | undefined;
    for (let at = 0; at < ids.length || !answer; at += 100) {
      const part = await call<Page<PersonOf>>('GET', `/api/hrm/employee-list?limit=100&${ids.slice(at, at + 100).map((id) => `ids=${enc(id)}`).join('&')}`, { signal });
      answer = answer ? { ...part, items: [...answer.items, ...part.items] } : part;
    }
    return answer;
  },
};
