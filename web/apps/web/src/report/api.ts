// Client of the public anonymous-report API (slice S1.72e over S1.72b; contract "Public anonymous-report API"). A call carries no cookie, no token, no address it came from and no
// header beyond what the request needs; the reporter's code travels in the body only, never in an address. Nothing is stored or cached.
const BASE = '/api/public/relations';

export type Lang = 'en' | 'ur';
export interface ReportType { id: string; name: Record<string, string>; kind: string; company: Record<string, string> | null }
export interface Site { notice: string; formToken: string; types: ReportType[] }
export interface ReportMessage { from: 'team' | 'you'; on: string; text: string }
export interface ReportStatus { status: 'received' | 'in_progress' | 'closed'; canReply: boolean; formToken: string; messages: ReportMessage[] }

/** A refusal: its HTTP status (0: no answer came, whether or not the server got the request) and the server's text key. */
export class ReportProblem extends Error {
  constructor(readonly status: number, readonly key: string) {
    super(key);
    this.name = 'ReportProblem';
  }
}

/** The page's own clock (it only measures how long a form has been open; no time is ever sent). */
export const clock = { now: (): number => performance.now() };

// The server takes a form only some seconds after it gave it out, because machines answer at once (S1.72b: three seconds). A person who is quicker waits here instead of being refused.
const FORM_READY_MS = 3_500;
const given = new Map<string, number>();
const keep = <T extends { formToken: string }>(answer: T): T => {
  given.set(answer.formToken, clock.now());
  return answer;
};
async function untilReady(formToken: string): Promise<void> {
  const left = (given.get(formToken) ?? -Infinity) + FORM_READY_MS - clock.now();
  if (left > 0) await new Promise((done) => { window.setTimeout(done, left); });
}

// Asking again for something that is only read costs nothing, so such a call ends by itself. A call that sends something never does: its answer may be the code.
const READ_LIMIT_MS = 30_000;
const limit = () => AbortSignal.timeout(READ_LIMIT_MS);

async function call<T>(method: 'GET' | 'POST', path: string, lang: Lang, body?: unknown, signal: AbortSignal | null = null): Promise<T> {
  let response: Response;
  let text: string;
  try {
    response = await fetch(`${BASE}${path}?lang=${lang}`, {
      method, credentials: 'omit', cache: 'no-store', referrerPolicy: 'no-referrer', headers: { Accept: 'application/json', ...(body === undefined ? {} : { 'Content-Type': 'application/json' }) },
      body: body === undefined ? null : JSON.stringify(body), signal,
    });
    text = await response.text(); // a line cut here leaves the answer unknown too
  } catch {
    throw new ReportProblem(0, 'network');
  }
  let answer: unknown;
  try { answer = text ? JSON.parse(text) : undefined; } catch { answer = undefined; }
  if (!response.ok) {
    const title = (answer as { title?: unknown } | undefined)?.title;
    throw new ReportProblem(response.status, typeof title === 'string' ? title : '');
  }
  return answer as T;
}

export const reportApi = {
  site: (lang: Lang) => call<Site>('GET', '', lang, undefined, limit()).then(keep),
  send: async (lang: Lang, body: { typeId: string; summary: string; formToken: string; website: string }) => {
    await untilReady(body.formToken);
    const answer = await call<{ code?: string } | undefined>('POST', '/reports', lang, body);
    if (!answer?.code) throw new ReportProblem(0, 'no_code'); // taken, but the code did not reach this page
    return { code: answer.code };
  },
  status: (lang: Lang, code: string) => call<ReportStatus>('POST', '/reports/status', lang, { code }, limit()).then(keep),
  message: async (lang: Lang, body: { code: string; text: string; formToken: string; website: string }) => {
    await untilReady(body.formToken);
    return call<unknown>('POST', '/reports/messages', lang, body);
  },
};
