// The API layer (slice S1.12a, Build item 5). One client for the generated client and the hand-written endpoints:
// every request carries `X-Erp-Client: web` (Identity API version 3: the refresh token is an HttpOnly cookie) and the
// access token, which lives in memory only. Problem answers (RFC 9457; the key is in `title`) become ApiProblem with
// the message key, field errors and the correlation id. A 401 leads to one refresh, then to the sign-in screen with a
// return address; a 503 `errors.auth.busy` is retried once after the server's hint.
import { configureApi } from '@erp/generated/api/http';

export const CLIENT_HEADER = 'X-Erp-Client';
export const CLIENT_WEB = 'web';
export const BUSY = 'errors.auth.busy';

export class ApiProblem extends Error {
  constructor(
    readonly status: number,
    /** Localisation key from the server (`title`), or a web key such as `error.network`. */
    readonly key: string,
    /** Error keys of the answer (`errors` as a list), e.g. password rules. */
    readonly errors: readonly string[],
    /** Field errors (`errors` as a map of field to keys). */
    readonly fieldErrors: Readonly<Record<string, readonly string[]>>,
    /** `X-Correlation-Id`, shown as "Reference" for support. */
    readonly reference: string | null,
    /** `detail`: for a refused save, the database rule (constraint) that refused it, e.g. `ck_branches_one_per_company` (S1.12c). */
    readonly detail: string | null = null,
    /** `details`: the route problems of a refused approval route, each `path: key` (S1.15c). */
    readonly details: readonly string[] = [],
    /** The other facts a refusal carries (S1.38c: `paid`, `posted`, `runs`, `pendingInputs` of a refused payroll close), never a secret. */
    readonly extensions: Readonly<Record<string, unknown>> = {},
  ) {
    super(key);
    this.name = 'ApiProblem';
  }
}

/**
 * Whether the answer to a change leaves open if it was done: none came, or the server broke off. It is never told as "not done" (R-2810). A refusal (any 4xx, or 503 of a server that says it is busy or in maintenance)
 * is a clear "no" (R-3081), and a person who chose not to change production sent nothing (R-3088).
 */
export const unclear = (error: unknown): boolean => {
  if (!(error instanceof ApiProblem)) return true;
  if (error.key === 'env.confirm.cancelled') return false;
  return error.status === 0 || (error.status >= 500 && !(error.status === 503 && error.key.startsWith('errors.')));
};

/** Whether a read that failed leaves nothing to show. A failed reload keeps what is on show, with whatever is being typed in it, unless the right to read it is gone. */
export const lost = (query: { isError: boolean; data: unknown; error: unknown }): boolean =>
  query.isError && (query.data === undefined || (query.error instanceof ApiProblem && [401, 403, 404].includes(query.error.status)));

/** The pieces of the session the client needs; the session manager provides them. */
export interface TokenSource {
  accessToken(): string | null;
  /** One refresh; resolves true when a new access token is in place. */
  refreshAfterUnauthorized(): Promise<boolean>;
  /** The session cannot continue: go to sign-in and come back to this screen. */
  sessionEnded(): void;
}

let tokens: TokenSource | null = null;

export function setTokenSource(source: TokenSource): void {
  tokens = source;
}

/**
 * Slice S1.63b (FR-ADM-NAV-05): asked before a change is sent while the customer wants changes in production confirmed. Null: nothing is asked. Sign-in
 * steps, the person's own preferences and notifications are never asked about, nor is a POST that only reads (S1.89b, R-2813).
 */
let confirmWrite: (() => Promise<boolean>) | null = null;
export const CANCELLED = 'env.confirm.cancelled';
const UNCONFIRMED = ['/api/iam/auth', '/api/iam/me', '/api/kernel', '/api/ntf', '/api/cfg/saved-views', '/api/hrm/privacy/preview', '/api/aud'];

export function setWriteConfirmation(ask: (() => Promise<boolean>) | null): void {
  confirmWrite = ask;
}

const sleep = (ms: number) => new Promise((resolve) => window.setTimeout(resolve, ms));

/** Reads a problem answer into an ApiProblem (never throws while reading). */
const PROBLEM_KEYS = new Set(['title', 'status', 'type', 'errors', 'detail', 'details', 'traceId', 'instance']);

export async function problemOf(response: Response): Promise<ApiProblem> {
  const reference = response.headers.get('X-Correlation-Id');
  let body: { title?: unknown; errors?: unknown; detail?: unknown; details?: unknown; [key: string]: unknown } = {};
  try {
    body = (await response.json()) as typeof body;
  } catch {
    // An empty or non-JSON body (404 of a path that does not exist) keeps the generic key.
  }
  const title = typeof body.title === 'string' && body.title.length > 0 ? body.title : `error.http.${response.status}`;
  const errors = Array.isArray(body.errors) ? body.errors.filter((e): e is string => typeof e === 'string') : [];
  const fieldErrors = body.errors && typeof body.errors === 'object' && !Array.isArray(body.errors)
    ? Object.fromEntries(Object.entries(body.errors as Record<string, unknown>).map(([k, v]) => [k, Array.isArray(v) ? v.map(String) : [String(v)]]))
    : {};
  return new ApiProblem(response.status, title, errors, fieldErrors, reference, typeof body.detail === 'string' ? body.detail : null,
    Array.isArray(body.details) ? body.details.filter((d): d is string => typeof d === 'string') : [],
    Object.fromEntries(Object.entries(body).filter(([k]) => !PROBLEM_KEYS.has(k))));
}

export interface SendOptions {
  body?: unknown;
  /** A body already written as JSON (the list and form engine writes exact decimals itself, S1.12c). */
  rawBody?: string;
  /** A multipart form (a file upload, S1.14a): the browser writes the content type and boundary itself. */
  form?: FormData;
  /** Send the access token and refresh once on 401 (false for the anonymous sign-in steps). */
  auth?: boolean;
  signal?: AbortSignal;
}

/** Low-level fetch with the web header, the access token, the busy retry and the single refresh. */
export async function send(method: string, path: string, options: SendOptions = {}): Promise<Response> {
  const auth = options.auth ?? true;
  const write = !['GET', 'HEAD', 'OPTIONS'].includes(method.toUpperCase());
  if (write && auth && confirmWrite && !UNCONFIRMED.some((p) => path.startsWith(p)) && !(await confirmWrite())) {
    throw new ApiProblem(0, CANCELLED, [], {}, null);
  }
  const attempt = async (): Promise<Response> => {
    const headers: Record<string, string> = { [CLIENT_HEADER]: CLIENT_WEB, Accept: 'application/json' };
    if (options.body !== undefined || options.rawBody !== undefined) headers['Content-Type'] = 'application/json';
    const token = auth ? tokens?.accessToken() : null;
    if (token) headers.Authorization = `Bearer ${token}`;
    try {
      return await fetch(path, {
        method,
        headers,
        body: options.form ?? options.rawBody ?? (options.body === undefined ? null : JSON.stringify(options.body)),
        credentials: 'same-origin',
        cache: 'no-store',
        signal: options.signal ?? null,
      });
    } catch (error) {
      if (error instanceof DOMException && error.name === 'AbortError') throw error;
      throw new ApiProblem(0, 'error.network', [], {}, null);
    }
  };

  let response = await attempt();
  if (response.status === 503) {
    const problem = await problemOf(response.clone());
    if (problem.key === BUSY) {
      const hint = Number((await response.clone().json().catch(() => ({})) as { retryAfterSeconds?: number }).retryAfterSeconds ?? 2);
      await sleep(Math.min(Math.max(hint, 1), 5) * 1000);
      response = await attempt();
    }
  }

  if (response.status === 401 && auth && tokens) {
    if (await tokens.refreshAfterUnauthorized()) {
      response = await attempt();
    }
    if (response.status === 401) tokens.sessionEnded();
  }
  return response;
}

/** JSON request; throws ApiProblem for any answer that is not 2xx. */
export async function requestJson<T>(method: string, path: string, options: SendOptions = {}): Promise<T> {
  const response = await send(method, path, options);
  if (!response.ok) throw await problemOf(response);
  if (response.status === 204 || response.status === 202) {
    const text = await response.text();
    return (text ? JSON.parse(text) : undefined) as T;
  }
  return (await response.json()) as T;
}

/** The generated client uses the same path: header, token, busy retry and single refresh. Its refusals are an ApiProblem like every other (R-3081); its own error type never reaches a page. */
export function configureGeneratedClient(): void {
  configureApi('', async (input, init) => {
    const response = await send(init.method ?? 'GET', input, {
      body: typeof init.body === 'string' ? JSON.parse(init.body) : undefined,
      ...(init.signal ? { signal: init.signal } : {}),
    });
    if (!response.ok) throw await problemOf(response);
    return response;
  });
}

/**
 * The list and form engine's way to the server (S1.12c): the same path as every other request; the engine reads the
 * answer's text itself (exact decimals) and receives problem answers as ApiProblem.
 */
export async function sendText(method: string, path: string, body?: string, signal?: AbortSignal): Promise<string> {
  const response = await send(method, path, { ...(body === undefined ? {} : { rawBody: body }), ...(signal ? { signal } : {}) });
  if (!response.ok) throw await problemOf(response);
  return response.status === 204 ? '' : await response.text();
}
