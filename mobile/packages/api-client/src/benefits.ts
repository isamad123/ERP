// The benefits and tax-declaration functions of the app's client layer (slice S1.71b Build items 10 and 11; FR-HRM-CMP-05, TAX declaration views, MOB-80 rules, OFF-01; R-1500 to R-1503).
// It holds NO business rule (MOB-02): it reads the person's own benefits (`/api/hrm/my/benefits`, S1.44a) and tax declarations (`/api/hrm/me/tax-declarations`, S1.36b) and sends the
// submit of a tax declaration. Both sit behind the same phone gate as pay (the trusted function `payslip` and a fresh step-up, S1.61a): the app asks for the proof the server wants and
// sends it once. Amounts are exact decimals read from the answer's text as strings and shown through `formatMoney`; an amount the server leaves out (field security) is "hidden", never
// zero. Nothing of either is kept on the phone. Benefits are read only here (a claim needs the web, R-1501); a declaration is viewed and submitted here, its documents are added on the
// web (R-1503).
import type { ApiClient } from './client.ts';
import type { Tone } from './attendance.ts';

const enc = encodeURIComponent;
const decoder = new TextDecoder();

const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const obj = (v: unknown): Record<string, unknown> => (typeof v === 'object' && v !== null && !Array.isArray(v) ? (v as Record<string, unknown>) : {});
const list = (v: unknown): Record<string, unknown>[] => (Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => typeof x === 'object' && x !== null) : []);
const labels = (v: unknown): Record<string, string> => (typeof v === 'string' ? { en: v } : Object.fromEntries(Object.entries(obj(v)).filter((e): e is [string, string] => typeof e[1] === 'string')));
const dec = (v: unknown): string | null => (typeof v === 'string' && /^-?\d+(\.\d+)?$/.test(v) ? v : null);

const MONEY = ['employeePremium', 'employerPremium', 'amountClaimed', 'amountApproved', 'declaredAmount', 'verifiedAmount'];
const READ = new RegExp(`"(${MONEY.join('|')})"\\s*:\\s*(-?\\d+(?:\\.\\d+)?(?:[eE][+-]?\\d+)?)`, 'g');

/** Reads an answer's text with its money members as strings, digit for digit. */
export function exactMoneyJson(text: string): unknown {
  return JSON.parse(text.replace(READ, (_m, key: string, n: string) => `"${key}":"${n}"`));
}

async function readText(api: ApiClient, path: string): Promise<unknown> {
  return exactMoneyJson(decoder.decode((await api.download(path)).body));
}

// ------------------------------------------------------------------ benefits (read only)
export interface BenefitEnrolment {
  id: string;
  planName: Record<string, string>;
  planKind: string;
  provider: string | null;
  currencyCode: string | null;
  coverageLevel: string | null;
  policyNumber: string | null;
  validFrom: string;
  validTo: string | null;
  /** The people covered: their relation and name (names follow field security). */
  covered: { relation: string | null; name: string | null }[];
  employeePremium: string | null;
}

export interface BenefitClaim {
  id: string;
  planName: Record<string, string>;
  currencyCode: string | null;
  claimDate: string;
  patient: string | null;
  /** `submitted`, `approved`, `rejected` or `paid`. */
  status: string;
  amountClaimed: string | null;
  amountApproved: string | null;
}

export interface MyBenefits {
  enrolments: BenefitEnrolment[];
  claims: BenefitClaim[];
}

export function readMyBenefits(raw: unknown): MyBenefits {
  const p = obj(raw);
  return {
    enrolments: list(p.enrollments).map((e) => ({
      id: str(e.id) ?? '', planName: labels(e.planName), planKind: str(e.planKind) ?? '', provider: str(e.provider), currencyCode: str(e.currencyCode), coverageLevel: str(e.coverageLevel), policyNumber: str(e.policyNumber),
      validFrom: str(e.validFrom) ?? '', validTo: str(e.validTo), covered: list(e.covered).map((c) => ({ relation: str(c.relation), name: str(c.name) })), employeePremium: dec(e.employeePremium),
    })),
    claims: list(p.claims).map((c) => ({
      id: str(c.id) ?? '', planName: labels(c.planName), currencyCode: str(c.currencyCode), claimDate: str(c.claimDate) ?? '', patient: str(c.patient), status: str(c.status) ?? '',
      amountClaimed: dec(c.amountClaimed), amountApproved: dec(c.amountApproved),
    })),
  };
}

export async function fetchMyBenefits(api: ApiClient): Promise<MyBenefits> {
  return readMyBenefits(await readText(api, '/api/hrm/my/benefits'));
}

// ------------------------------------------------------------------ tax declarations (view and submit)
export interface DeclarationLine {
  id: string;
  kind: string;
  declaredAmount: string | null;
  verifiedAmount: string | null;
  /** `pending`, `verified` or `rejected`. */
  status: string;
  reason: string | null;
  files: number;
}

export interface Declaration {
  id: string;
  taxYear: number;
  /** `draft`, `submitted`, `verified` or `rejected`. */
  status: string;
  submittedAt: string | null;
  rejectReason: string | null;
  lines: DeclarationLine[];
}

export interface MyDeclarations {
  employmentId: string;
  currentTaxYear: number | null;
  declarations: Declaration[];
}

export function readDeclarations(raw: unknown): MyDeclarations {
  const p = obj(raw);
  return {
    employmentId: str(p.employmentId) ?? '', currentTaxYear: num(p.currentTaxYear),
    declarations: list(p.declarations).map((d) => ({
      id: str(d.id) ?? '', taxYear: num(d.taxYear) ?? 0, status: str(d.status) ?? '', submittedAt: str(d.submittedAt), rejectReason: str(d.rejectReason),
      lines: list(d.lines).map((l) => ({
        id: str(l.id) ?? '', kind: str(l.kind) ?? '', declaredAmount: dec(l.declaredAmount), verifiedAmount: dec(l.verifiedAmount), status: str(l.status) ?? '', reason: str(l.reason),
        files: Array.isArray(l.fileIds) ? l.fileIds.length : 0,
      })),
    })),
  };
}

export async function fetchMyDeclarations(api: ApiClient): Promise<MyDeclarations> {
  return readDeclarations(await readText(api, '/api/hrm/me/tax-declarations'));
}

/** Sends a draft declaration for verification. The server checks the lines and their proofs again and refuses an empty or already sent one. */
export async function submitDeclaration(api: ApiClient, taxYear: number, employmentId: string | null): Promise<void> {
  await api.json('POST', `/api/hrm/me/tax-declarations/${taxYear}/submit${employmentId ? `?employmentId=${enc(employmentId)}` : ''}`, {});
}

export function declarationChip(status: string): { code: string; tone: Tone } {
  switch (status) {
    case 'verified':
      return { code: 'verified', tone: 'ok' };
    case 'submitted':
      return { code: 'submitted', tone: 'wait' };
    case 'rejected':
      return { code: 'rejected', tone: 'bad' };
    case 'draft':
      return { code: 'draft', tone: 'info' };
    default:
      return { code: 'other', tone: 'info' };
  }
}

export function claimChip(status: string): { code: string; tone: Tone } {
  switch (status) {
    case 'paid':
    case 'approved':
      return { code: status, tone: 'ok' };
    case 'submitted':
      return { code: 'submitted', tone: 'wait' };
    case 'rejected':
      return { code: 'rejected', tone: 'bad' };
    default:
      return { code: 'other', tone: 'info' };
  }
}
