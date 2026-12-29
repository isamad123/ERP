// Client of the public careers page (slice S1.66a; FR-HRM-REC-03, BR-12): anonymous calls on the customer's own host (the server takes the customer from the host name only,
// D-02). No access token is ever sent; the candidate's session lives in memory only and goes in the X-Candidate-Session header, never in a cookie or the browser's storage.
import { CLIENT_HEADER, CLIENT_WEB, ApiProblem, problemOf } from './client';

const base = '/api/public/careers';
const enc = encodeURIComponent;

export interface CareersSite { noticeVersion: string; notice: string; poolMonths: number | null; accountToken: string }
export interface PostingSummary { publicId: string; title: string; location: string | null; department: string | null; employmentType: string | null; language: string; publishedAt: string; closesAt: string | null; closesOn: string | null; summary: string }
export interface PostingList {
  total: number; page: number; pageSize: number; items: PostingSummary[];
  filters: { locations: { id: string; name: string | null }[]; departments: { id: string; name: string | null }[]; employmentTypes: string[]; employmentTypeNames?: Record<string, string> };
  /** The company's own words above the list (plain text), and the heading the jobs stand under, when it has set one (G15). */
  intro?: string; groupBy?: 'department' | 'location' | null;
}
export interface PostingDetail { publicId: string; title: string; description: string; location: string | null; department: string | null; employmentType: string | null; language: string; publishedAt: string; closesAt: string | null }
export interface Question { id: string; kind: 'text' | 'choice' | 'number' | 'yes_no' | 'file'; required: boolean; text: Record<string, string>; options: { code: string; label: Record<string, string> }[] | null }
export interface ApplyForm { formToken: string; noticeVersion: string; notice: string; poolMonths: number | null; uploadMaxMb: number; nationalIdKinds: string[]; questions: Question[] }
export interface MyApplication { id: string; postingTitle: string; submittedAt: string; canWithdraw: boolean; status: string }
export interface MyPage { firstName: string; referenceCheck?: { given: boolean }; applications: MyApplication[]; talentPool: { given: boolean; expiresAt: string | null; available: boolean; months: number | null }; noticeVersion: string; notice: string }

/** What the link alone shows (slice S1.66d, review S1.66c L3): who the offer is for and when it ends; the terms and the amounts come only behind the e-mailed code. */
export interface OfferView {
  firstName: string; postingTitle: string; jobTitle: string; startDate: string; expiresAt: string; expiresOn: string; language: string; termsBehindCode: boolean; qualifiedSignature: boolean;
}
/** The terms and the amounts, read with the code (the code is checked but not spent; the answer spends it). */
export interface OfferTerms { terms: string | null; lines: { componentCode: string; name?: string | null; amount: string; currencyCode: string }[]; documentSha256: string | null }

export interface ApplyData {
  firstName: string; lastName: string; email: string; phone?: string; city?: string; nationalIdKind?: string; nationalId?: string;
  profile?: { education: string[]; experience: string[]; skills: string[] };
  answers: Record<string, string | number | boolean>;
  consentProcess: boolean; consentPool: boolean; noticeVersion: string; code: string; formToken: string; website: string;
}

async function call<T>(method: string, path: string, options: { body?: unknown; form?: FormData; session?: string | null; language: string; signal?: AbortSignal }): Promise<T> {
  const headers: Record<string, string> = { [CLIENT_HEADER]: CLIENT_WEB, Accept: 'application/json' };
  if (options.body !== undefined) headers['Content-Type'] = 'application/json';
  if (options.session) headers['X-Candidate-Session'] = options.session;
  const separator = path.includes('?') ? '&' : '?';
  let response: Response;
  try {
    response = await fetch(`${path}${separator}lang=${options.language === 'ur' ? 'ur' : 'en'}`, {
      method, headers, credentials: 'omit', cache: 'no-store', signal: options.signal ?? null,
      body: options.form ?? (options.body === undefined ? null : JSON.stringify(options.body)),
    });
  } catch (error) {
    if (error instanceof DOMException && error.name === 'AbortError') throw error;
    throw new ApiProblem(0, 'error.network', [], {}, null);
  }

  if (!response.ok) throw await problemOf(response);
  if (response.status === 204) return undefined as T;
  const text = await response.text();
  return (text ? JSON.parse(text) : undefined) as T;
}

export const careersApi = {
  site: (language: string, signal?: AbortSignal) => call<CareersSite>('GET', base, { language, ...(signal ? { signal } : {}) }),
  postings: (q: { search?: string; locationId?: string; departmentId?: string; employmentType?: string; page?: number }, language: string, signal?: AbortSignal) => {
    const parts = [
      q.search ? `search=${enc(q.search)}` : '', q.locationId ? `locationId=${enc(q.locationId)}` : '', q.departmentId ? `departmentId=${enc(q.departmentId)}` : '',
      q.employmentType ? `employmentType=${enc(q.employmentType)}` : '', `page=${q.page ?? 1}`,
    ].filter(Boolean);
    return call<PostingList>('GET', `${base}/postings?${parts.join('&')}`, { language, ...(signal ? { signal } : {}) });
  },
  posting: (publicId: string, language: string, signal?: AbortSignal) => call<PostingDetail>('GET', `${base}/postings/${enc(publicId)}`, { language, ...(signal ? { signal } : {}) }),
  form: (publicId: string, language: string, signal?: AbortSignal) => call<ApplyForm>('GET', `${base}/postings/${enc(publicId)}/form`, { language, ...(signal ? { signal } : {}) }),
  code: (body: { email: string; purpose: 'apply' | 'sign_in'; for: string; formToken: string; website: string }, language: string) => call<{ received: boolean }>('POST', `${base}/codes`, { body, language }),
  apply: (publicId: string, data: ApplyData, files: { field: string; file: File }[], language: string) => {
    const form = new FormData();
    form.append('data', JSON.stringify(data));
    for (const { field, file } of files) form.append(field, file, file.name);
    return call<{ received: boolean }>('POST', `${base}/postings/${enc(publicId)}/applications`, { form, language });
  },
  signIn: (body: { email: string; code: string; formToken: string; website: string }, language: string) => call<{ session: string; expiresAt: string }>('POST', `${base}/session`, { body, language }),
  signOut: (session: string, language: string) => call<unknown>('DELETE', `${base}/session`, { session, language }),
  me: (session: string, language: string, signal?: AbortSignal) => call<MyPage>('GET', `${base}/me`, { session, language, ...(signal ? { signal } : {}) }),
  withdraw: (session: string, id: string, language: string) => call<{ id: string; status: string }>('POST', `${base}/me/applications/${enc(id)}/withdraw`, { session, body: {}, language }),
  pool: (session: string, action: 'give' | 'withdraw', noticeVersion: string, language: string) =>
    call<{ given: boolean; expiresAt: string | null }>('POST', `${base}/me/talent-pool`, { session, body: { action, noticeVersion }, language }),
  // Slice S1.66c: the offer page (the single-use link is the key; the e-mailed code is the proof), reference-check consent, a copy of the candidate's data and erasure.
  offer: (token: string, language: string, signal?: AbortSignal) => call<OfferView>('GET', `${base}/offers/${enc(token)}`, { language, ...(signal ? { signal } : {}) }),
  offerRead: (token: string, code: string, website: string, language: string) => call<OfferTerms>('POST', `${base}/offers/${enc(token)}/read`, { body: { code, website }, language }),
  offerCode: (token: string, website: string, language: string) => call<{ received: boolean }>('POST', `${base}/offers/${enc(token)}/code`, { body: { website }, language }),
  offerDecide: (token: string, body: { decision: 'accept' | 'decline'; code: string; reason?: string; consent?: string; website: string }, language: string) =>
    call<{ status: string; respondedAt: string; documentSha256: string | null }>('POST', `${base}/offers/${enc(token)}/decision`, { body, language }),
  referenceConsent: (session: string, action: 'give' | 'withdraw', noticeVersion: string, language: string) =>
    call<{ given: boolean }>('POST', `${base}/me/reference-consent`, { session, body: { action, noticeVersion }, language }),
  myData: (session: string, language: string) => call<unknown>('GET', `${base}/me/data`, { session, language }),
  erase: (session: string, language: string) => call<{ erased: boolean }>('POST', `${base}/me/erasure`, { session, body: { confirm: 'erase' }, language }),
};
