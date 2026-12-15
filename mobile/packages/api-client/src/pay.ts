// The pay functions of the app's client layer (slice S1.68d Build items 18 to 20; FR-HRM-MOB-80 to -82, PAY-40, MSEC-09, MSEC-10, MD-27, MUX-09; R-1210 to R-1219).
// It holds NO business rule (MOB-02, GHR-12): it reads the person's own pay summary (`GET /api/hrm/me/pay/summary`), a payslip's file and a tax certificate's file, all behind the server's
// phone gate (a fresh step-up, S1.61a). Which amounts a person sees is the server's field security: an amount the server leaves out is shown as "hidden", never as zero.
// Money is an exact decimal: amounts are read from the answer's text as strings (never through a floating-point number) and shown by `formatMoney`.
// Nothing of pay is kept on the phone unless the company set `hrm.mobile.cache_payroll_minutes` (MD-27); a payslip file is never kept (R-1212).
import type { ApiClient } from './client.ts';
import type { KeyValueStore } from './types.ts';

const ROOT = '/api/hrm';

const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const obj = (v: unknown): Record<string, unknown> => (typeof v === 'object' && v !== null && !Array.isArray(v) ? (v as Record<string, unknown>) : {});
const list = (v: unknown): Record<string, unknown>[] => (Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => typeof x === 'object' && x !== null) : []);
const i18n = (v: unknown): Record<string, string> => Object.fromEntries(Object.entries(obj(v)).filter((e): e is [string, string] => typeof e[1] === 'string'));
/** An exact decimal member: a string of digits (read by `exactJson`), or null when the server left it out. */
const dec = (v: unknown): string | null => (typeof v === 'string' && /^-?\d+(\.\d+)?$/.test(v) ? v : null);

/** The answer members that carry money (or another exact decimal) and must never pass through a floating-point number. */
export const DECIMAL_MEMBERS: readonly string[] = [
  'net', 'gross', 'totalDeductions', 'deductions', 'amount', 'ytd', 'employerCost', 'taxableIncome', 'tax', 'grossAmount', 'principal', 'balance', 'totalAmount', 'approvedTotal',
];
const READ = new RegExp(`"(${DECIMAL_MEMBERS.join('|')})"\\s*:\\s*(-?\\d+(?:\\.\\d+)?(?:[eE][+-]?\\d+)?)`, 'g');

/** Reads an answer's text with its money members as strings, digit for digit. */
export function exactJson(text: string): unknown {
  return JSON.parse(text.replace(READ, (_m, key: string, n: string) => `"${key}":"${n}"`));
}

// ------------------------------------------------------------------ the summary (item 18)
export interface PayslipRow {
  id: string;
  /** The own employment the payslip belongs to (a rehired person has the earlier one's payslips too, review S1.68d M1). */
  employmentId: string;
  employeeNo: string | null;
  runNo: string;
  runKind: string;
  taxYear: number;
  periodNo: number;
  startDate: string;
  endDate: string;
  paymentDate: string | null;
  currencyCode: string;
  generatedAt: string | null;
  readAt: string | null;
  /** Null: the person's field rules hide it. */
  net: string | null;
}

export interface PayLine {
  code: string;
  name: Record<string, string>;
  periodStart: string | null;
  amount: string | null;
  ytd: string | null;
}

export interface Breakdown {
  payslipId: string;
  taxYear: number;
  periodNo: number;
  currencyCode: string;
  paidDays: number | null;
  workedDays: number | null;
  earnings: PayLine[];
  deductions: PayLine[];
  employer: PayLine[];
  others: PayLine[];
  gross: string | null;
  totalDeductions: string | null;
  net: string | null;
  employerCost: string | null;
  yearToDate: { gross: string | null; deductions: string | null; net: string | null; taxableIncome: string | null; tax: string | null; periods: number } | null;
}

export interface SalaryRow { validFrom: string; validTo: string | null; current: boolean; currencyCode: string; reasonCode: string | null; grossAmount: string | null }

export interface LoanRow {
  id: string;
  loanNo: string;
  status: string;
  kind: string | null;
  typeCode: string | null;
  typeName: Record<string, string>;
  currencyCode: string;
  installments: number;
  installmentsLeft: number;
  nextDue: string | null;
  disbursedOn: string | null;
  principal: string | null;
  balance: string | null;
}

export interface ClaimRow {
  id: string;
  claimNo: string;
  title: string | null;
  status: string;
  paymentStatus: string;
  reimburseVia: string;
  currencyCode: string;
  submittedAt: string | null;
  reimbursedAt: string | null;
  totalAmount: string | null;
  approvedTotal: string | null;
}

export interface CertificateRow { id: string; taxYear: number; versionNo: number; provisional: boolean; createdAt: string | null }

export interface PayPhoneSettings {
  /** `hrm.mobile.cache_payroll_minutes`: 0 = nothing of pay is kept on the phone (MD-27). */
  cachePayrollMinutes: number;
  /** `hrm.mobile.payroll_idle_mask_seconds`: 0 = not set (amounts still hide in the background). */
  idleMaskSeconds: number;
  /** The company lets a PDF be handed to another app (`hrm.mobile.download_allowed_types` holds pdf). */
  downloadAllowed: boolean;
}

export interface PaySummary {
  employmentId: string;
  employeeNo: string;
  asOf: string | null;
  amountsHidden: boolean;
  /** The person's own employments when there is more than one (their payslips are all in the list); null otherwise. */
  employments: { employmentId: string; employeeNo: string }[] | null;
  payslips: PayslipRow[];
  breakdown: Breakdown | null;
  /** Null: the person's role may not read the salary history (S1.34b permission and the salary class). */
  salaryHistory: SalaryRow[] | null;
  loans: LoanRow[] | null;
  claims: ClaimRow[] | null;
  certificates: CertificateRow[] | null;
  mobile: PayPhoneSettings;
}

const lines = (v: unknown): PayLine[] =>
  list(v).map((l) => ({ code: str(l.code) ?? '', name: i18n(l.name), periodStart: str(l.periodStart), amount: dec(l.amount), ytd: dec(l.ytd) }));

export function readPaySummary(raw: unknown): PaySummary {
  const p = obj(raw);
  const b = p.breakdown === null || p.breakdown === undefined ? null : obj(p.breakdown);
  const y = b && b.yearToDate ? obj(b.yearToDate) : null;
  const m = obj(p.mobile);
  const certs = p.certificates === null || p.certificates === undefined ? null : list(obj(p.certificates).items);
  return {
    employmentId: str(p.employmentId) ?? '', employeeNo: str(p.employeeNo) ?? '', asOf: str(p.asOf), amountsHidden: p.amountsHidden === true,
    employments: Array.isArray(p.employments) ? list(p.employments).map((e) => ({ employmentId: str(e.employmentId) ?? '', employeeNo: str(e.employeeNo) ?? '' })) : null,
    payslips: list(p.payslips).map((s) => ({
      id: str(s.id) ?? '', employmentId: str(s.employmentId) ?? '', employeeNo: str(s.employeeNo), runNo: str(s.runNo) ?? '', runKind: str(s.runKind) ?? 'regular', taxYear: num(s.taxYear) ?? 0, periodNo: num(s.periodNo) ?? 0, startDate: str(s.startDate) ?? '',
      endDate: str(s.endDate) ?? '', paymentDate: str(s.paymentDate), currencyCode: str(s.currencyCode) ?? '', generatedAt: str(s.generatedAt), readAt: str(s.readAt), net: dec(s.net),
    })),
    breakdown: b === null ? null : {
      payslipId: str(b.payslipId) ?? '', taxYear: num(b.taxYear) ?? 0, periodNo: num(b.periodNo) ?? 0, currencyCode: str(b.currencyCode) ?? '', paidDays: num(b.paidDays), workedDays: num(b.workedDays),
      earnings: lines(b.earnings), deductions: lines(b.deductions), employer: lines(b.employer), others: lines(b.others), gross: dec(b.gross), totalDeductions: dec(b.totalDeductions), net: dec(b.net),
      employerCost: dec(b.employerCost),
      yearToDate: y === null ? null : { gross: dec(y.gross), deductions: dec(y.deductions), net: dec(y.net), taxableIncome: dec(y.taxableIncome), tax: dec(y.tax), periods: num(y.periods) ?? 0 },
    },
    salaryHistory: Array.isArray(p.salaryHistory) ? list(p.salaryHistory).map((r) => ({
      validFrom: str(r.validFrom) ?? '', validTo: str(r.validTo), current: r.current === true, currencyCode: str(r.currencyCode) ?? '', reasonCode: str(r.reasonCode), grossAmount: dec(r.grossAmount),
    })) : null,
    loans: Array.isArray(p.loans) ? list(p.loans).map((l) => ({
      id: str(l.id) ?? '', loanNo: str(l.loanNo) ?? '', status: str(l.status) ?? '', kind: str(l.kind), typeCode: str(l.typeCode), typeName: i18n(l.typeName), currencyCode: str(l.currencyCode) ?? '',
      installments: num(l.installments) ?? 0, installmentsLeft: num(l.installmentsLeft) ?? 0, nextDue: str(l.nextDue), disbursedOn: str(l.disbursedOn), principal: dec(l.principal), balance: dec(l.balance),
    })) : null,
    claims: Array.isArray(p.claims) ? list(p.claims).map((c) => ({
      id: str(c.id) ?? '', claimNo: str(c.claimNo) ?? '', title: str(c.title), status: str(c.status) ?? '', paymentStatus: str(c.paymentStatus) ?? 'none', reimburseVia: str(c.reimburseVia) ?? '',
      currencyCode: str(c.currencyCode) ?? '', submittedAt: str(c.submittedAt), reimbursedAt: str(c.reimbursedAt), totalAmount: dec(c.totalAmount), approvedTotal: dec(c.approvedTotal),
    })) : null,
    certificates: certs === null ? null : certs.map((c) => ({ id: str(c.id) ?? '', taxYear: num(c.taxYear) ?? 0, versionNo: num(c.versionNo) ?? 1, provisional: c.provisional === true, createdAt: str(c.createdAt) })),
    mobile: { cachePayrollMinutes: Math.max(0, num(m.cachePayrollMinutes) ?? 0), idleMaskSeconds: Math.max(0, num(m.idleMaskSeconds) ?? 0), downloadAllowed: m.downloadAllowed === true },
  };
}

const decoder = new TextDecoder();

/** The summary as the server's exact text (kept as text by the cache, so no amount is ever re-encoded) and as read. */
export async function fetchPaySummaryText(api: ApiClient, options: { employmentId?: string | null; payslipId?: string | null } = {}): Promise<string> {
  const query = [options.employmentId ? `employmentId=${encodeURIComponent(options.employmentId)}` : '', options.payslipId ? `payslipId=${encodeURIComponent(options.payslipId)}` : '']
    .filter((q) => q.length > 0).join('&');
  const answer = await api.download(`${ROOT}/me/pay/summary${query ? `?${query}` : ''}`);
  return decoder.decode(answer.body);
}

export async function fetchPaySummary(api: ApiClient, options: { employmentId?: string | null; payslipId?: string | null } = {}): Promise<PaySummary> {
  return readPaySummary(exactJson(await fetchPaySummaryText(api, options)));
}

/**
 * A payslip's PDF. Opened in the app: the stored copy (it opens after sign-in, as on the web; Android's own renderer cannot open a password-protected file). Handed to another app: the
 * password-protected copy only (the person's slip password applies), and only where the company allows it (R-1212). Never written to the phone's store by this layer.
 */
export async function fetchPayslipFile(api: ApiClient, payslipId: string, protectedCopy: boolean): Promise<Uint8Array> {
  return (await api.download(`${ROOT}/payslips/${encodeURIComponent(payslipId)}/file${protectedCopy ? '?protected=true' : ''}`)).body;
}

/** A tax certificate's PDF (S1.46b), behind the same phone gate (R-1214). */
export async function fetchCertificateFile(api: ApiClient, certificateId: string): Promise<Uint8Array> {
  return (await api.download(`${ROOT}/tax-certificates/${encodeURIComponent(certificateId)}/file`)).body;
}

/** The refusals a pay screen explains in plain words; anything else is the general text. */
export type PayReason = 'step_up' | 'not_trusted' | 'not_found' | 'no_employment' | 'password_not_set' | 'protector_unavailable' | 'forbidden' | 'generic';

export function payReason(code: string): PayReason {
  switch (code) {
    case 'errors.iam.step_up.required': return 'step_up';
    case 'errors.iam.device.not_trusted': return 'not_trusted';
    case 'errors.hrm.me.no_employment': return 'no_employment';
    case 'errors.hrm.payslip.password_not_set':
    case 'errors.hrm.payslip.password_unavailable': return 'password_not_set';
    case 'errors.hrm.payslip.protector_unavailable': return 'protector_unavailable';
    case 'errors.http.404':
    case 'errors.data.not_found': return 'not_found';
    case 'errors.http.403':
    case 'errors.access.forbidden': return 'forbidden';
    default: return 'generic';
  }
}

// ------------------------------------------------------------------ the cache rule (item 20, MD-27)
/**
 * The only place pay data may stay on the phone: the last summary's exact text in the encrypted store, for the company's minutes and no longer. With 0 minutes (the default) nothing is
 * written and anything left is removed. The store itself is erased at sign-out and wipe (S1.65c keeper); a kept summary past its minutes is removed when read.
 */
export class PayCache {
  static readonly key = 'hrm.pay.summary';

  constructor(private readonly kv: KeyValueStore) {}

  async save(text: string, minutes: number, now: Date): Promise<'kept' | 'not_kept'> {
    if (!(minutes > 0)) {
      await this.kv.remove(PayCache.key);
      return 'not_kept';
    }
    await this.kv.set(PayCache.key, JSON.stringify({ expiresAt: new Date(now.getTime() + minutes * 60_000).toISOString(), savedAt: now.toISOString(), text }));
    return 'kept';
  }

  /** The kept summary while its minutes last; null (and removed) otherwise. */
  async read(now: Date): Promise<{ summary: PaySummary; savedAt: string } | null> {
    const raw = await this.kv.get(PayCache.key);
    if (raw === null) return null;
    try {
      const kept = obj(JSON.parse(raw));
      const expires = Date.parse(str(kept.expiresAt) ?? '');
      const saved = Date.parse(str(kept.savedAt) ?? '');
      const text = str(kept.text);
      // Review S1.68d L1: a summary "saved" later than now means the phone's clock was set back; it is not trusted to have its minutes left.
      if (!text || !Number.isFinite(expires) || expires <= now.getTime() || !Number.isFinite(saved) || saved > now.getTime()) {
        await this.kv.remove(PayCache.key);
        return null;
      }
      return { summary: readPaySummary(exactJson(text)), savedAt: str(kept.savedAt) ?? '' };
    } catch {
      await this.kv.remove(PayCache.key);
      return null;
    }
  }

  async clear(): Promise<void> {
    await this.kv.remove(PayCache.key);
  }
}
