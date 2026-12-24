import { fromBase64 } from './base64.ts';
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

  // ---------------------------------------------------------------- sign-in (the S1.05 pipeline with the S1.61a device object; S1.65b items 7 and 8)
  /**
   * The first step of a sign-in. The answer's `outcome` says what comes next: `tokens` (signed in; the tokens are kept in the token store, never returned
   * to a screen), `mfa_required` (`challengeToken` and `mfaMethods`), `password_change_required`, `mfa_enrolment_required`. A failed sign-in is one answer
   * whatever the reason (401 `errors.auth.sign_in_failed`): the app never learns whether the account exists (MOB-27).
   */
  async signIn(login: string, password: string): Promise<SignInStep> {
    return this.step('/api/iam/auth/sign-in', { login, password, device: this.deviceBody() });
  }

  /** The second factor: an authenticator or e-mailed code, or a recovery code (MOB-22). */
  async verifyMfa(challenge: string, code: string, options: { recoveryCode?: boolean } = {}): Promise<SignInStep> {
    const body = options.recoveryCode
      ? { challengeToken: challenge, recoveryCode: code, device: this.deviceBody() }
      : { challengeToken: challenge, code, device: this.deviceBody() };
    return this.step('/api/iam/auth/mfa', body);
  }

  /** Asks the server to e-mail a sign-in code for the challenge (when the person's method is `email`). The answer is the same whether or not one was sent. */
  async sendEmailCode(challenge: string): Promise<void> {
    await this.json('POST', '/api/iam/auth/mfa/email-code', { challengeToken: challenge }, { anonymous: true });
  }

  /** A password change the server requires before the first session (`password_change_required`). */
  async changeRequiredPassword(challenge: string, newPassword: string): Promise<SignInStep> {
    return this.step('/api/iam/auth/password-change', { challengeToken: challenge, newPassword, device: this.deviceBody() });
  }

  /** Proves the password or an authenticator code again on this phone (FR-KRN-IAM-19); the gated functions open for the policy's minutes. */
  async stepUp(proof: { password?: string; code?: string }): Promise<StepUpAnswer> {
    const answer = await this.json<StepUpAnswer>('POST', '/api/iam/step-up', { currentPassword: proof.password ?? null, code: proof.code ?? null });
    return answer.body;
  }

  private async step(path: string, body: unknown): Promise<SignInStep> {
    const answer = await this.json<SignInAnswer>('POST', path, body, { anonymous: true });
    const { accessToken, refreshToken, sessionId, ...rest } = answer.body ?? {};
    if (rest.outcome === 'tokens' || (rest.outcome === undefined && accessToken)) {
      await this.keep({ accessToken, refreshToken, sessionId });
    }
    // The tokens never leave the client layer: the app sees the outcome, the challenge and the signed-in person's user id only.
    const signedIn = rest.outcome === 'tokens' || (rest.outcome === undefined && accessToken !== undefined);
    return { ...(rest as Omit<SignInStep, 'signedIn' | 'userId'>), signedIn, ...(signedIn ? { userId: subjectOf(accessToken) } : {}) };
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

  /** The wipe confirmation as the wipe steps need it: `offline` (no answer, a server failure or a call limit: try again at the next start) or the server's word. */
  async confirmWipeAnswer(refreshToken: string): Promise<'confirmed' | 'offline' | 'refused'> {
    try {
      await this.confirmWipe(refreshToken);
      return 'confirmed';
    } catch (error) {
      if (error instanceof OfflineError || (error instanceof ApiError && (error.status >= 500 || error.status === 429))) {
        return 'offline';
      }
      return 'refused';
    }
  }

  /**
   * Ends this phone's session on the server (its push tokens end with it, S1.61b) and forgets the tokens. The tokens are forgotten even when the server
   * cannot be reached; the session then ends by its own rules.
   */
  async signOut(): Promise<void> {
    try {
      const session = await this.env.tokens.read();
      if (session) {
        if (!session.accessToken) await this.refresh(); // signed out behind the lock: only the refresh token was kept
        await this.json('POST', '/api/iam/auth/sign-out', {});
      }
    } catch {
      // offline or already ended: nothing more to tell the server
    } finally {
      await this.env.tokens.clear();
    }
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

  /** A file's bytes (a document, a letter, a photo): the same checks as every call, the answer kept as bytes. A refusal is the usual `ApiError`. */
  async download(path: string): Promise<{ status: number; headers: Record<string, string>; body: Uint8Array }> {
    const response = await this.send('GET', path, undefined, { accept: '*/*' }, {});
    if (response.status >= 200 && response.status < 300) {
      return { status: response.status, headers: response.headers, body: response.body };
    }
    this.parse(response); // throws the refusal as an ApiError
    throw new ApiError(response.status, `errors.http.${response.status}`);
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
    if ((response.status >= 300 && response.status < 400) || response.status === 0) {
      // A redirect is never followed (S1.65b item 6): the request, its token or password must not reach another place than the fixed host.
      throw new ApiError(response.status, 'errors.client.redirect_refused');
    }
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

  private async keep(answer: Pick<SignInAnswer, 'accessToken' | 'refreshToken' | 'sessionId'>): Promise<StoredSession> {
    if (!answer.accessToken || !answer.refreshToken) {
      throw new ApiError(500, 'errors.client.no_tokens');
    }
    const session: StoredSession = { accessToken: answer.accessToken, refreshToken: answer.refreshToken, sessionId: answer.sessionId ?? '' };
    await this.env.tokens.write(session);
    return session;
  }
}

/**
 * The user id (`sub`) an access token names, or null when it cannot be read. The phone cannot and does not check the signature: the value only tells whose data the
 * phone may keep (R-1802, MSEC-03); every right is the server's decision.
 */
export function subjectOf(accessToken: string | undefined): string | null {
  const bytes = fromBase64((accessToken?.split('.')[1] ?? '').replace(/-/g, '+').replace(/_/g, '/'));
  try {
    const sub = bytes ? (JSON.parse(decoder.decode(bytes)) as { sub?: unknown }).sub : null;
    return typeof sub === 'string' && sub.length > 0 ? sub : null;
  } catch {
    return null;
  }
}

export interface SignInAnswer {
  accessToken?: string;
  refreshToken?: string;
  sessionId?: string;
  [key: string]: unknown;
}

/** What a sign-in step tells a screen: never a token (the client layer keeps them in the token store). */
export interface SignInStep {
  signedIn: boolean;
  /** Who signed in (only with `signedIn`): decides whether the data already on the phone is this person's (R-1802). */
  userId?: string | null;
  outcome?: 'tokens' | 'mfa_required' | 'password_change_required' | 'mfa_enrolment_required';
  challengeToken?: string;
  /** `totp`, `email`, `recovery` as the server offers them for this person (S1.05, CR-009). */
  mfaMethods?: string[];
  idleTimeoutMinutes?: number;
  mfaEnrolBy?: string;
  [key: string]: unknown;
}

export interface StepUpAnswer {
  until: string;
  actions: string[];
}

export type MobilePolicy = Record<string, unknown>;
