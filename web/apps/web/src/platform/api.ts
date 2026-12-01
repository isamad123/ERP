// The console's API client (slice S1.17a). The access token lives in memory only; the refresh token is an HttpOnly cookie of
// /api/platform/auth that page scripts cannot read (every request says `X-Erp-Client: web`). A refused call becomes a
// ConsoleProblem with the server's key; a 401 on a signed-in call tries one refresh, then reports the session as ended.

export class ConsoleProblem extends Error {
  constructor(readonly status: number, readonly key: string, readonly errors: readonly string[] = []) {
    super(key);
    this.name = 'ConsoleProblem';
  }
}

export interface Tokens { accessToken: string; accessTokenExpiresAt: string }

export interface Me { id: string; email: string; displayName: string; role: string; permissions: string[]; idleTimeoutMinutes: number }

export interface PlatformUser {
  id: string; email: string; displayName: string; role: string; status: 'active' | 'disabled';
  activated: boolean; locked: boolean; lastSignInAt: string | null; createdAt: string;
}

export interface ActivationLink { url: string; expiresAt: string }

export interface UserAnswer { user: PlatformUser; activationLink: ActivationLink | null }

export interface Enrolment { deviceId: string; email: string; displayName: string; secret: string; uri: string }

export interface AuditRow {
  id: string; occurredAt: string; platformUserId: string | null; email: string | null; action: string; outcome: string | null;
  tenantCode: string | null; ipAddress: string | null; correlationId: string | null; details: string;
}

export interface AuditPage { rows: AuditRow[]; more: boolean }

export const ROLES = ['platform_admin', 'provisioning', 'licensing', 'support', 'read_only'] as const;

let access: string | null = null;
let ended: (() => void) | null = null;

/** The console's session manager tells the client what to do when the session cannot continue. */
export function onSessionEnded(handler: () => void): void { ended = handler; }

export function setAccess(tokens: Tokens | null): void { access = tokens?.accessToken ?? null; }

async function send(path: string, init: { method?: string; body?: unknown; signal?: AbortSignal }, withToken: boolean): Promise<Response> {
  const headers: Record<string, string> = { 'X-Erp-Client': 'web', Accept: 'application/json' };
  if (init.body !== undefined) headers['Content-Type'] = 'application/json';
  if (withToken && access) headers.Authorization = `Bearer ${access}`;
  try {
    return await fetch(path, { method: init.method ?? 'GET', headers, body: init.body === undefined ? undefined : JSON.stringify(init.body), credentials: 'same-origin', signal: init.signal });
  } catch (error) {
    if (init.signal?.aborted) throw error;
    throw new ConsoleProblem(0, 'pc.error.network');
  }
}

async function problem(response: Response): Promise<ConsoleProblem> {
  try {
    const body = await response.json() as { title?: string; errors?: unknown };
    return new ConsoleProblem(response.status, body.title ?? 'pc.error.generic', Array.isArray(body.errors) ? body.errors.filter((e): e is string => typeof e === 'string') : []);
  } catch {
    return new ConsoleProblem(response.status, 'pc.error.generic');
  }
}

/** A sign-in step (no access token): the answer's JSON, or a ConsoleProblem. */
export async function auth<T>(path: string, body: unknown): Promise<T> {
  const response = await send(`/api/platform/auth/${path}`, { method: 'POST', body }, false);
  if (!response.ok) throw await problem(response);
  return await response.json() as T;
}

let inFlight: Promise<Tokens | null> | null = null;

/** The browser's cross-tab lock when it has one; otherwise the work runs at once (the in-tab single flight still holds). */
function oneTabAtATime<T>(work: () => Promise<T>): Promise<T> {
  const locks = (globalThis.navigator as (Navigator & { locks?: LockManager }) | undefined)?.locks;
  return locks ? locks.request('erp-platform-refresh', work) : work();
}

/**
 * A new access token from the refresh cookie; null when the session is over (S1.17a review finding 2). One refresh at a time: calls
 * that meet a refresh in progress share it, and tabs take turns through a cross-tab lock, so two refreshes never present the same
 * cookie at once (the server would end the session as a reused token). A tab that waited sends the cookie the other tab's refresh left.
 */
export function refresh(): Promise<Tokens | null> {
  inFlight ??= oneTabAtATime(async () => {
    try {
      const tokens = await auth<Tokens>('refresh', {});
      setAccess(tokens);
      return tokens;
    } catch {
      setAccess(null);
      return null;
    }
  }).finally(() => { inFlight = null; });
  return inFlight;
}

/** A signed-in call: one refresh on 401, then the session is reported as ended. */
export async function call<T>(path: string, init: { method?: string; body?: unknown; signal?: AbortSignal } = {}): Promise<T> {
  let response = await send(path, init, true);
  if (response.status === 401 && await refresh()) response = await send(path, init, true);
  if (response.status === 401) {
    ended?.();
    throw await problem(response);
  }

  if (!response.ok) throw await problem(response);
  return (response.status === 204 ? undefined : await response.json()) as T;
}

export const consoleApi = {
  me: (signal?: AbortSignal) => call<Me>('/api/platform/me', { signal }),
  signOut: () => call<undefined>('/api/platform/auth/sign-out', { method: 'POST', body: {} }),
  users: (signal?: AbortSignal) => call<PlatformUser[]>('/api/platform/users', { signal }),
  createUser: (body: { email: string; displayName: string; role: string }) => call<UserAnswer>('/api/platform/users', { method: 'POST', body }),
  changeRole: (id: string, role: string, reason: string) => call<UserAnswer>(`/api/platform/users/${id}/role`, { method: 'POST', body: { role, reason } }),
  changeStatus: (id: string, status: 'active' | 'disabled', reason: string) => call<UserAnswer>(`/api/platform/users/${id}/status`, { method: 'POST', body: { status, reason } }),
  resetSignIn: (id: string, reason: string) => call<UserAnswer>(`/api/platform/users/${id}/reset-sign-in`, { method: 'POST', body: { reason } }),
  newLink: (id: string) => call<UserAnswer>(`/api/platform/users/${id}/activation-link`, { method: 'POST', body: {} }),
  audit: (query: Record<string, string>, signal?: AbortSignal) => call<AuditPage>(`/api/platform/audit?${new URLSearchParams(query).toString()}`, { signal }),
};
