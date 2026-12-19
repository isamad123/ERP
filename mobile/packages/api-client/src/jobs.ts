// The internal-jobs functions of the app's client layer (slice S1.71b Build item 9; FR-HRM-MOB-110, -111, REC-15, OFF-01; R-1498, R-1499).
// It holds NO business rule (MOB-02): it reads the company's internal postings and the person's own applications (S1.66d `/api/hrm/me/internal-jobs*`, `/me/internal-applications*`)
// and sends an application or a withdrawal. Who may see a posting (their own company only), the screening questions, the consent and the privacy notice are the server's. The
// application takes the person's own record as its profile: no resume file is part of an internal application (the server takes none), so the phone sends none. Applying needs a
// connection (OFF-01).
import type { ApiClient } from './client.ts';
import type { Tone } from './attendance.ts';

const ROOT = '/api/hrm/me';
const enc = encodeURIComponent;

const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const obj = (v: unknown): Record<string, unknown> => (typeof v === 'object' && v !== null && !Array.isArray(v) ? (v as Record<string, unknown>) : {});
const list = (v: unknown): Record<string, unknown>[] => (Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => typeof x === 'object' && x !== null) : []);
const labels = (v: unknown): Record<string, string> => (typeof v === 'string' ? { en: v } : Object.fromEntries(Object.entries(obj(v)).filter((e): e is [string, string] => typeof e[1] === 'string')));

export interface PostingRow {
  id: string;
  title: string;
  location: string | null;
  department: string | null;
  employmentType: string | null;
  publishedAt: string | null;
  closesAt: string | null;
  applied: boolean;
  applicationId: string | null;
}

export interface PostingPage {
  total: number;
  page: number;
  items: PostingRow[];
}

export function readPostingRow(r: Record<string, unknown>): PostingRow {
  return {
    id: str(r.id) ?? '', title: str(r.title) ?? '', location: str(r.location), department: str(r.department), employmentType: str(r.employmentType), publishedAt: str(r.publishedAt),
    closesAt: str(r.closesAt), applied: r.applied === true, applicationId: str(r.applicationId),
  };
}

export async function fetchPostings(api: ApiClient, page = 1): Promise<PostingPage> {
  const p = obj((await api.json('GET', `${ROOT}/internal-jobs?page=${page}&pageSize=25`)).body);
  return { total: num(p.total) ?? 0, page: num(p.page) ?? page, items: list(p.items).map(readPostingRow) };
}

export interface Question {
  id: string;
  /** The server's kind: `text`, `long_text`, `number`, `yes_no`, `choice`, `multi_choice` (a `file` question is never sent to a phone). */
  kind: string;
  required: boolean;
  text: Record<string, string>;
  options: { code: string; label: Record<string, string> }[];
}

export interface PostingDetail extends PostingRow {
  /** Sanitised rich text from the server, shown as plain text lines by the phone. */
  description: string;
  noticeVersion: string | null;
  questions: Question[];
}

export function readPostingDetail(raw: unknown): PostingDetail {
  const p = obj(raw);
  return {
    ...readPostingRow(p), description: str(p.description) ?? '', noticeVersion: str(p.noticeVersion),
    questions: list(p.questions).map((q) => ({
      id: str(q.id) ?? '', kind: str(q.kind) ?? 'text', required: q.required === true, text: labels(q.text),
      options: (Array.isArray(q.options) ? q.options : []).flatMap((o): { code: string; label: Record<string, string> }[] => {
        if (typeof o === 'string') return [{ code: o, label: { en: o } }];
        const x = obj(o);
        const code = str(x.code);
        return code ? [{ code, label: labels(x.label) }] : [];
      }),
    })),
  };
}

export async function fetchPosting(api: ApiClient, id: string): Promise<PostingDetail> {
  return readPostingDetail((await api.json('GET', `${ROOT}/internal-jobs/${enc(id)}`)).body);
}

/** Plain lines from the server's sanitised rich text: tags go, paragraphs and list items become lines. Never rendered as markup. */
export function plainLines(html: string): string[] {
  return html
    .replace(/<\s*(br|\/p|\/li|\/h[1-6]|\/div)\s*\/?>/gi, '\n')
    .replace(/<[^>]*>/g, '')
    .replace(/&nbsp;/g, ' ').replace(/&amp;/g, '&').replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&#39;/g, "'")
    .split('\n').map((l) => l.trim()).filter((l) => l.length > 0);
}

export type AnswerValue = string | number | boolean | string[];

export interface ApplyInput {
  consent: boolean;
  noticeVersion: string | null;
  answers: Record<string, AnswerValue>;
}

export interface ApplyGap {
  field: string;
  code: 'consent' | 'required' | 'number';
}

/** What is missing before sending (the server checks again): the consent, every required question, a number that is not a number. */
export function applyGaps(posting: PostingDetail, input: ApplyInput): ApplyGap[] {
  const gaps: ApplyGap[] = [];
  if (posting.noticeVersion !== null && !input.consent) gaps.push({ field: 'consent', code: 'consent' });
  for (const q of posting.questions) {
    const v = input.answers[q.id];
    const empty = v === undefined || (typeof v === 'string' && v.trim() === '') || (Array.isArray(v) && v.length === 0);
    if (q.required && empty) gaps.push({ field: q.id, code: 'required' });
    else if (!empty && q.kind === 'number' && Number.isNaN(Number(v))) gaps.push({ field: q.id, code: 'number' });
  }
  return gaps;
}

export async function applyToPosting(api: ApiClient, postingId: string, posting: PostingDetail, input: ApplyInput): Promise<{ applicationId: string }> {
  const answers = posting.questions.flatMap((q) => {
    const v = input.answers[q.id];
    if (v === undefined || (typeof v === 'string' && v.trim() === '')) return [];
    return [{ questionId: q.id, value: q.kind === 'number' ? Number(v) : v }];
  });
  const body = { noticeVersion: input.noticeVersion, consent: input.consent, answers };
  const p = obj((await api.json('POST', `${ROOT}/internal-jobs/${enc(postingId)}/apply`, body)).body);
  return { applicationId: str(p.id) ?? '' };
}

export interface MyApplication {
  id: string;
  postingId: string;
  postingTitle: string;
  /** `active`, `withdrawn`, `rejected`, `hired` and the pipeline's other words; the screen shows a plain chip. */
  status: string;
  submittedAt: string | null;
  withdrawnAt: string | null;
}

export function readApplications(raw: unknown): MyApplication[] {
  return list(obj(raw).items).map((a) => ({
    id: str(a.id) ?? '', postingId: str(a.postingId) ?? '', postingTitle: str(a.postingTitle) ?? '', status: str(a.status) ?? '', submittedAt: str(a.submittedAt), withdrawnAt: str(a.withdrawnAt),
  }));
}

export async function fetchMyApplications(api: ApiClient): Promise<MyApplication[]> {
  return readApplications((await api.json('GET', `${ROOT}/internal-applications`)).body);
}

export async function withdrawApplication(api: ApiClient, applicationId: string): Promise<void> {
  await api.json('POST', `${ROOT}/internal-applications/${enc(applicationId)}/withdraw`, {});
}

export function applicationChip(status: string): { code: string; tone: Tone } {
  switch (status) {
    case 'active':
      return { code: 'active', tone: 'wait' };
    case 'hired':
      return { code: 'hired', tone: 'ok' };
    case 'rejected':
      return { code: 'rejected', tone: 'bad' };
    case 'withdrawn':
      return { code: 'withdrawn', tone: 'info' };
    default:
      return { code: 'other', tone: 'info' };
  }
}

export function jobsReasonCode(code: string | null): string {
  if (!code) return 'generic';
  const known = ['closed', 'not_found', 'forbidden', 'duplicate', 'consent', 'notice', 'required', 'withdrawn'];
  const last = code.split('.').pop() ?? '';
  return known.includes(last) ? last : 'generic';
}
