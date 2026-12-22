// Client of the public anonymous-report API (slice S1.72e over S1.72b; contract "Public anonymous-report API"). A call carries no cookie, no token, no address it came from and no
// header beyond what the request needs; the reporter's code travels in the body only, never in an address. Nothing is stored or cached.
const BASE = '/api/public/relations';

export type Lang = 'en' | 'ur';
export interface ReportType { id: string; name: Record<string, string>; kind: string; company: Record<string, string> | null }
export interface Site { notice: string; formToken: string; types: ReportType[] }
export interface ReportMessage { from: 'team' | 'you'; on: string; text: string }
export interface ReportStatus { status: 'received' | 'in_progress' | 'closed'; canReply: boolean; formToken: string; messages: ReportMessage[] }

/** A refusal: its HTTP status (0: the server was not reached) and the server's text key. */
export class ReportProblem extends Error {
  constructor(readonly status: number, readonly key: string) {
    super(key);
    this.name = 'ReportProblem';
  }
}

async function call<T>(method: 'GET' | 'POST', path: string, lang: Lang, body?: unknown): Promise<T> {
  let response: Response;
  try {
    response = await fetch(`${BASE}${path}?lang=${lang}`, {
      method, credentials: 'omit', cache: 'no-store', referrerPolicy: 'no-referrer', headers: { Accept: 'application/json', ...(body === undefined ? {} : { 'Content-Type': 'application/json' }) },
      body: body === undefined ? null : JSON.stringify(body),
    });
  } catch {
    throw new ReportProblem(0, 'network');
  }
  const text = await response.text();
  let answer: unknown;
  try { answer = text ? JSON.parse(text) : undefined; } catch { answer = undefined; }
  if (!response.ok) {
    const title = (answer as { title?: unknown } | undefined)?.title;
    throw new ReportProblem(response.status, typeof title === 'string' ? title : '');
  }
  return answer as T;
}

export const reportApi = {
  site: (lang: Lang) => call<Site>('GET', '', lang),
  send: (lang: Lang, body: { typeId: string; summary: string; formToken: string; website: string }) => call<{ code: string }>('POST', '/reports', lang, body),
  status: (lang: Lang, code: string) => call<ReportStatus>('POST', '/reports/status', lang, { code }),
  message: (lang: Lang, body: { code: string; text: string; formToken: string; website: string }) => call<unknown>('POST', '/reports/messages', lang, body),
};
