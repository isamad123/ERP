import { ApiError, OfflineError } from './errors.ts';
import type { Receipt } from './errors.ts';
import type { ClientEnvironment, HttpRequest, HttpResponse, StoredSession } from './types.ts';

export const API_VERSION = '1';

export interface RequestOptions {
  headers?: Record<string, string>;
  /** Do not attach the access token (sign-in, refresh, wipe confirmation). */
  anonymous?: boolean;
  /** Take a 304 as an answer instead of an error (conditional reads). */
  allowNotModified?: boolean;
}

export interface JsonAnswer<T> {
  status: number;
  headers: Record<string, string>;
  body: T;
}

export interface CommandOptions {
  /** 8 to 100 visible ASCII characters, unique per action on this phone; kept by the outbox until the receipt is known. */
  idempotencyKey: string;
  /** When the person did it. Absent means now. */
  capturedAt?: Date;
  /** The version the phone read, for the entity's conflict rule (`If-Match`). */
  ifMatch?: number;
}

const encoder = new TextEncoder();
const decoder = new TextDecoder();

/**
 * The app's way to the server (S1.65a). It carries no business rule (FR-HRM-MOB-02): it sends what the screens ask, applies the server's
 * conventions of `docs/runbooks/mobile-api.md` (version header, problem details, device-bound tokens, idempotency headers, rate-limit waits)
 * and reports the server's decisions. The host is the transport's, fixed at setup.
 */
export class ApiClient {
  private refreshing: Promise<StoredSession> | null = null;

  constructor(private readonly env: ClientEnvironment) {}

  // ---------------------------------------------------------------- sign-in (the S1.05 pipeline with the S1.61a device object)
  async signIn(login: string, password: string): Promise<SignInAnswer> {
    const answer = await this.json<SignInAnswer>('POST', '/api/iam/auth/sign-in', { login, password, device: this.deviceBody() }, { anonymous: true });
    await this.keep(answer.body);
    return answer.body;
  }

  async verifyMfa(challenge: string, code: string): Promise<SignInAnswer> {
    const answer = await this.json<SignInAnswer>('POST', '/api/iam/auth/mfa', { challengeToken: challenge, code, device: this.deviceBody() }, { anonymous: true });
    await this.keep(answer.body);
    return answer.body;
  }

  /** The phone's refresh always names its installation (R-645). Several callers at once share one refresh (the server rotates the token: a second use would end the session). */
  refresh(): Promise<StoredSession> {
    this.refreshing ??= this.doRefresh().finally(() => {
      this.refreshing = null;
    });
    return this.refreshing;
  }

  private async doRefresh(): Promise<StoredSession> {
    const session = await this.env.tokens.read();
    if (!session) {
      throw new ApiError(401, 'errors.iam.session.ended');
    }
    const answer = await this.json<SignInAnswer>('POST', '/api/iam/auth/refresh', { refreshToken: session.refreshToken, device: this.deviceBody() }, { anonymous: true });
    return this.keep(answer.body);
  }

  /** Confirms to the server that this phone erased the customer's data (anonymous: the session has ended; proven by its refresh token). */
  async confirmWipe(refreshToken: string): Promise<void> {
    await this.json('POST', '/api/iam/auth/device-wipe', { refreshToken }, { anonymous: true });
  }

  async signOut(): Promise<void> {
    await this.env.tokens.clear();
  }

  // ---------------------------------------------------------------- policy
  policy(): Promise<JsonAnswer<MobilePolicy>> {
    return this.json<MobilePolicy>('GET', '/api/kernel/mobile/policy');
  }

  // ---------------------------------------------------------------- commands (idempotent writes, docs/runbooks/mobile-api.md section 2)
  /** Sends a module's mobile command. The answer is the receipt (also for a conflict or refusal: the `ApiError` carries it as `receipt`). */
  async command(method: 'POST' | 'PUT', path: string, body: unknown, options: CommandOptions): Promise<JsonAnswer<Receipt>> {
    const headers: Record<string, string> = {
      'idempotency-key': options.idempotencyKey,
      'x-device-time': this.env.clock.now().toISOString(),
    };
    if (options.capturedAt) {
      headers['x-captured-at'] = options.capturedAt.toISOString();
    }
    if (options.ifMatch !== undefined) {
      headers['if-match'] = `"${options.ifMatch}"`;
    }
    return this.json<Receipt>(method, path, body, { headers });
  }

  /** The receipts of up to 100 of this phone's keys: asked after a lost answer. */
  async receipts(keys: string[]): Promise<Receipt[]> {
    const query = keys.map((k) => `key=${encodeURIComponent(k)}`).join('&');
    const answer = await this.json<Receipt[] | { receipts: Receipt[] }>('GET', `/api/sync/receipts?${query}`);
    return Array.isArray(answer.body) ? answer.body : answer.body.receipts;
  }

  // ---------------------------------------------------------------- push tokens (FR-KRN-NTF-08)
  registerPushToken(provider: string, token: string): Promise<JsonAnswer<unknown>> {
    return this.json('PUT', '/api/ntf/push-tokens', { provider, token });
  }

  // ---------------------------------------------------------------- the pipeline
  async json<T>(method: HttpRequest['method'], path: string, body?: unknown, options: RequestOptions = {}): Promise<JsonAnswer<T>> {
    const response = await this.send(method, path, body === undefined ? undefined : JSON.stringify(body), { 'content-type': 'application/json', ...options.headers }, options);
    return this.parse<T>(response);
  }

  async bytes(method: HttpRequest['method'], path: string, body: Uint8Array, headers: Record<string, string>): Promise<JsonAnswer<unknown>> {
    return this.parse(await this.send(method, path, body, { 'content-type': 'application/octet-stream', ...headers }, {}));
  }

  private async send(method: HttpRequest['method'], path: string, body: Uint8Array | string | undefined, headers: Record<string, string>, options: RequestOptions): Promise<HttpResponse> {
    const first = await this.attempt(method, path, body, headers, options);
    if (first.status !== 401 || options.anonymous) {
      return first;
    }
    // An access token that ran out (a bare 401) is renewed once; a 401 that names a reason (session ended, phone to be wiped) is the server's decision and is reported, not retried.
    if (this.problemCode(first) !== null) {
      return first;
    }
    try {
      await this.refresh();
    } catch (error) {
      if (error instanceof ApiError) {
        return this.asResponse(error);
      }
      throw error;
    }
    return this.attempt(method, path, body, headers, options);
  }

  private async attempt(method: HttpRequest['method'], path: string, body: Uint8Array | string | undefined, headers: Record<string, string>, options: RequestOptions): Promise<HttpResponse> {
    const all: Record<string, string> = { 'api-version': API_VERSION, accept: 'application/json', ...headers };
    if (!options.anonymous) {
      const session = await this.env.tokens.read();
      if (session) {
        all.authorization = `Bearer ${session.accessToken}`;
      }
    }
    let response: HttpResponse;
    try {
      response = await this.env.transport({ method, path, headers: all, body });
    } catch (error) {
      throw new OfflineError(error);
    }
    if (response.status === 401 && this.problemCode(response) === 'errors.iam.device.wipe_required') {
      await this.env.onWipe?.();
    }
    if (response.status === 426) {
      this.env.onUpdateRequired?.(this.problem(response)?.minVersion as string | undefined);
    }
    return response;
  }

  private parse<T>(response: HttpResponse): JsonAnswer<T> {
    if (response.status >= 200 && response.status < 300) {
      const text = decoder.decode(response.body);
      return { status: response.status, headers: response.headers, body: (text ? JSON.parse(text) : undefined) as T };
    }
    const problem = this.problem(response);
    const extensions: Record<string, unknown> = { ...(problem ?? {}) };
    const retry = response.headers['retry-after'];
    if (retry !== undefined && Number.isFinite(Number(retry))) {
      extensions.retryAfter = Number(retry);
    }
    throw new ApiError(response.status, typeof problem?.title === 'string' ? problem.title : `errors.http.${response.status}`, extensions);
  }

  private problem(response: HttpResponse): Record<string, unknown> | null {
    if (response.body.length === 0) {
      return null;
    }
    try {
      const value: unknown = JSON.parse(decoder.decode(response.body));
      return typeof value === 'object' && value !== null ? (value as Record<string, unknown>) : null;
    } catch {
      return null;
    }
  }

  private problemCode(response: HttpResponse): string | null {
    const title = this.problem(response)?.title;
    return typeof title === 'string' ? title : null;
  }

  private asResponse(error: ApiError): HttpResponse {
    return { status: error.status, headers: {}, body: encoder.encode(JSON.stringify({ title: error.code, ...error.extensions })) };
  }

  private deviceBody(): Record<string, unknown> {
    const { installId, platform, appVersion, osVersion, model, riskSignals } = this.env.device;
    return { installId, platform, appVersion, osVersion, model, riskSignals, deviceTime: this.env.clock.now().toISOString() };
  }

  private async keep(answer: SignInAnswer): Promise<StoredSession> {
    if (!answer.accessToken || !answer.refreshToken) {
      throw new ApiError(500, 'errors.client.no_tokens');
    }
    const session: StoredSession = { accessToken: answer.accessToken, refreshToken: answer.refreshToken, sessionId: answer.sessionId ?? '' };
    await this.env.tokens.write(session);
    return session;
  }
}

export interface SignInAnswer {
  accessToken?: string;
  refreshToken?: string;
  sessionId?: string;
  [key: string]: unknown;
}

export type MobilePolicy = Record<string, unknown>;
