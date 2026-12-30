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

export interface Me { id: string; email: string; displayName: string; role: string; permissions: string[]; idleTimeoutMinutes: number; environment?: 'production' | 'uat' | 'sandbox' }

export interface PlatformUser {
  id: string; email: string; displayName: string; role: string; status: 'active' | 'disabled';
  activated: boolean; locked: boolean; lastSignInAt: string | null; createdAt: string; linkOnServer?: boolean;
}

/** The answer of an admin's action on a person (S1.17b): the person and whether their link was e-mailed to them (it is never shown), or the request that holds the change. */
export interface UserAnswer { user: PlatformUser | null; linkSent: boolean | null; requestId: string | null }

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

// ---------------------------------------------------------------------------------------------------------------- customers (slice S1.17b)

export interface CustomerRow {
  code: string; name: string; status: string; region: string; cluster: string; edition: string | null; modules: string[]; users: number | null; storageBytes: number | null;
  licenceState: string; version: string | null; lastActivity: string | null; health: string; legalHold: boolean; lastBackupAt: string | null;
}

export interface CustomerPage { rows: CustomerRow[]; total: number }

export interface CustomerDetail {
  row: CustomerRow; deploymentType: string; countryCode: string; sizeProfile: string; domains: string[];
  entitlement: { version: number; edition: string; effective_from: string; expires_at: string | null; status: string; claims: Record<string, unknown> } | null;
  usage: Record<string, number>; lastRestoreTestAt: string | null; openRequest: string | null;
}

export interface EntitlementRow {
  version: number; edition: string; status: string; effectiveFrom: string; expiresAt: string | null; createdAt: string; appliedBy: string; modules: string[];
  requestedBy: string | null; approvedBy: string | null;
}

export interface BackupRow { at: string; action: string; by: string | null; outcome: string }

export interface SavedView { id: string; name: string; filters: CustomerFilters }

export interface CustomerFilters {
  q?: string; status?: string; region?: string; cluster?: string; edition?: string; module?: string; licence?: string; health?: string; sort?: string; desc?: boolean;
}

export interface Cluster { name: string; region: string; status: string; databases: number; maxDatabases: number }

export interface EditionDraft { edition: string; payload: Record<string, unknown> }

export interface ProvisionBody {
  code: string; name: string; legalName: string; regionCode: string; countryCode: string; currencyCode: string; sizeProfile: string; cluster: string;
  hosts: string[]; adminEmail: string; adminName: string; signedEntitlementJson: string; packs?: string[];
}

export interface OperationState {
  kind: string; code: string; status: 'running' | 'succeeded' | 'failed' | 'unknown'; steps: string[]; done: string[]; current: string | null;
  failedStep: string | null; error: string | null; startedAt: string; endedAt: string | null; smoke: SmokeResult | null;
  /** G31: the tables and columns that stopped the masking of a test copy; never a value. */
  places?: string[] | null;
}

export interface SmokeResult { code: string; passed: boolean; checks: { name: string; passed: boolean; detail: string | null }[] }

export interface EntitlementChange {
  modules?: string[]; limits?: Record<string, number>; expiresAt?: string; clearExpiry?: boolean; maintenanceExpiresAt?: string; clearMaintenance?: boolean;
  addons?: string[]; edition?: string; effectiveFrom?: string; reason?: string;
}

export interface DraftAnswer { payload: Record<string, unknown>; differences: { field: string; current: string | null; proposed: string | null }[]; request: RequestRow | null }

export interface RequestRow {
  id: string; kind: string; status: string; tenantCode: string | null; targetUserId: string | null; targetEmail: string | null; reason: string; payload: Record<string, unknown>;
  requestedBy: string; requestedByEmail: string; requestedAt: string; expiresAt: string; decidedBy: string | null; decidedByEmail: string | null; decidedAt: string | null;
  decisionNote: string | null; appliedBy: string | null; appliedByEmail: string | null; appliedAt: string | null; result: Record<string, unknown> | null;
}

const qs = (values: Record<string, string | number | boolean | undefined>): string => {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(values)) if (value !== undefined && value !== '' && value !== false) params.set(key, String(value));
  return params.toString();
};

export function customerQuery(filters: CustomerFilters, paging: { limit: number; offset: number }): string {
  return qs({ ...filters, limit: paging.limit, offset: paging.offset });
}

/** The CSV of the list as a file: a signed-in fetch (the token is in memory), saved through a temporary link, never kept by the page. */
export async function downloadCustomersCsv(filters: CustomerFilters): Promise<void> {
  const response = await send(`/api/platform/customers/export?${qs({ ...filters })}`, {}, true);
  if (!response.ok) throw await problem(response);
  const url = URL.createObjectURL(await response.blob());
  const link = document.createElement('a');
  link.href = url;
  link.download = 'customers.csv';
  link.click();
  URL.revokeObjectURL(url);
}

const post = <T>(path: string, body: unknown = {}) => call<T>(path, { method: 'POST', body });

export const customersApi = {
  list: (filters: CustomerFilters, paging: { limit: number; offset: number }, signal?: AbortSignal) => call<CustomerPage>(`/api/platform/customers?${customerQuery(filters, paging)}`, { signal }),
  detail: (code: string, signal?: AbortSignal) => call<CustomerDetail>(`/api/platform/customers/${encodeURIComponent(code)}`, { signal }),
  entitlements: (code: string, signal?: AbortSignal) => call<EntitlementRow[]>(`/api/platform/customers/${encodeURIComponent(code)}/entitlements`, { signal }),
  backups: (code: string, signal?: AbortSignal) => call<BackupRow[]>(`/api/platform/customers/${encodeURIComponent(code)}/backups`, { signal }),
  views: (signal?: AbortSignal) => call<SavedView[]>('/api/platform/customer-views', { signal }),
  saveView: (name: string, filters: CustomerFilters) => post<SavedView>('/api/platform/customer-views', { name, filters }),
  deleteView: (id: string) => call<undefined>(`/api/platform/customer-views/${id}`, { method: 'DELETE' }),
  clusters: (signal?: AbortSignal) => call<Cluster[]>('/api/platform/clusters', { signal }),
  editionDrafts: (code: string, signal?: AbortSignal) => call<EditionDraft[]>(`/api/platform/edition-drafts?${qs({ code })}`, { signal }),
  provision: (body: ProvisionBody) => post<OperationState>('/api/platform/customers', body),
  provisioning: (code: string, signal?: AbortSignal) => call<OperationState>(`/api/platform/customers/${encodeURIComponent(code)}/provisioning`, { signal }),
  smoke: (code: string) => post<SmokeResult>(`/api/platform/customers/${encodeURIComponent(code)}/smoke-test`),
  askSuspend: (code: string, reason: string) => post<RequestRow>(`/api/platform/customers/${encodeURIComponent(code)}/suspend-request`, { reason }),
  askResume: (code: string, reason: string) => post<RequestRow>(`/api/platform/customers/${encodeURIComponent(code)}/resume-request`, { reason }),
  legalHold: (code: string, hold: boolean, reason: string) => post<unknown>(`/api/platform/customers/${encodeURIComponent(code)}/legal-hold`, { hold, reason }),
  backupNow: (code: string) => post<OperationState>(`/api/platform/customers/${encodeURIComponent(code)}/backup`),
  backupState: (code: string, signal?: AbortSignal) => call<OperationState>(`/api/platform/customers/${encodeURIComponent(code)}/backup`, { signal }),
  previewChange: (code: string, change: EntitlementChange) => post<DraftAnswer>(`/api/platform/customers/${encodeURIComponent(code)}/entitlement-changes/preview`, change),
  askChange: (code: string, change: EntitlementChange) => post<DraftAnswer>(`/api/platform/customers/${encodeURIComponent(code)}/entitlement-changes`, change),
};

export const requestsApi = {
  list: (view: 'open' | 'mine' | 'all', signal?: AbortSignal) => call<RequestRow[]>(`/api/platform/requests?${qs({ view })}`, { signal }),
  approve: (id: string, note: string) => post<RequestRow>(`/api/platform/requests/${id}/approve`, { note }),
  reject: (id: string, note: string) => post<RequestRow>(`/api/platform/requests/${id}/reject`, { note }),
  withdraw: (id: string) => post<RequestRow>(`/api/platform/requests/${id}/withdraw`),
  apply: (id: string, signedEntitlement: string) => post<RequestRow>(`/api/platform/requests/${id}/apply`, { signedEntitlement }),
};

// ---------------------------------------------------------------------------------------------------------------- fleet (slice S1.63a)

export interface FleetCounts { total: number; pending: number; running: number; succeeded: number; failed: number; maintenance: number; skipped: number }

export interface FleetRun {
  id: string; runNo: number; status: string; stopReason: string | null; targetVersion: string; failureLimitPercent: number; maxParallel: number; backupFirst: boolean;
  continueOnCanaryFailure: boolean; includesProduction: boolean; batches: number; counts: FleetCounts; requestId: string | null; requestStatus: string | null;
  createdByEmail: string | null; createdAt: string; startedAt: string | null; finishedAt: string | null; heartbeatAt: string | null; interrupted: boolean;
}

export interface FleetTenant {
  id: string; runId: string; runNo: number; tenantCode: string; envType: string; batchNo: number; isCanary: boolean; status: string; attempts: number;
  startedAt: string | null; finishedAt: string | null; fromVersion: string | null; toVersion: string | null; errorCode: string | null; errorText: string | null;
  hasBackup: boolean; resolution: string | null; resolvedAt: string | null; replacedDatabase: string | null; databaseStatus: string;
  backupTakenAt: string | null; maintenanceSince: string | null;
}

export interface FleetDatabase {
  tenantCode: string; tenantName: string; envType: string; tenantStatus: string; databaseStatus: string; canary: boolean; schemaVersion: string | null;
  maintenanceReason: string | null; maintenanceSince: string | null; modules: Record<string, string>; pending: string[];
}

export interface FleetOverview { releaseVersion: string; releaseModules: Record<string, string>; databases: number; withPending: number; inMaintenance: number; openRun: FleetRun | null }

export interface FleetPage<T> { rows: T[]; next: string | null }

/** The plan's numbers are sent as text (exact decimal; the server reads JSON numbers from strings). */
export interface FleetPlanInput {
  canaryCodes: string[]; flaggedCanaries: boolean; batchSize: string; failureLimitPercent: string; maxParallel: string; backupFirst: boolean; continueOnCanaryFailure: boolean; tenantCodes: string[];
}

export interface FleetAnswer { run: FleetRun | null; tenant: FleetTenant | null; requestId: string | null }

export const fleetApi = {
  overview: (signal?: AbortSignal) => call<FleetOverview>('/api/platform/fleet', { signal }),
  databases: (filter: { q?: string; filter?: string; after?: string }, signal?: AbortSignal) => call<FleetPage<FleetDatabase>>(`/api/platform/fleet/databases?${qs({ ...filter, limit: 25 })}`, { signal }),
  maintenance: (signal?: AbortSignal) => call<FleetTenant[]>('/api/platform/fleet/maintenance', { signal }),
  runs: (before?: string, signal?: AbortSignal) => call<FleetPage<FleetRun>>(`/api/platform/fleet/runs?${qs({ before, limit: 20 })}`, { signal }),
  run: (id: string, signal?: AbortSignal) => call<FleetRun>(`/api/platform/fleet/runs/${id}`, { signal }),
  tenants: (id: string, after?: string, signal?: AbortSignal) => call<FleetPage<FleetTenant>>(`/api/platform/fleet/runs/${id}/tenants?${qs({ after, limit: 50 })}`, { signal }),
  plan: (input: FleetPlanInput) => post<FleetAnswer>('/api/platform/fleet/runs', input),
  start: (id: string, reason: string) => post<FleetAnswer>(`/api/platform/fleet/runs/${id}/start`, { reason }),
  pause: (id: string) => post<FleetAnswer>(`/api/platform/fleet/runs/${id}/pause`),
  resume: (id: string) => post<FleetAnswer>(`/api/platform/fleet/runs/${id}/resume`),
  abort: (id: string) => post<FleetAnswer>(`/api/platform/fleet/runs/${id}/abort`),
  retry: (tenantId: string) => post<FleetAnswer>(`/api/platform/fleet/tenants/${tenantId}/retry`),
  hold: (tenantId: string) => post<FleetAnswer>(`/api/platform/fleet/tenants/${tenantId}/hold`),
  rollback: (tenantId: string, reason: string) => post<FleetAnswer>(`/api/platform/fleet/tenants/${tenantId}/rollback-request`, { reason }),
  maintenanceRequest: (code: string, maintenance: boolean, reason: string) => post<FleetAnswer>(`/api/platform/customers/${encodeURIComponent(code)}/maintenance-request`, { maintenance, reason }),
};

// ---------------------------------------------------------------------------------------------------------------- environments and support grants (slice S1.63b)

export interface EnvironmentRow {
  code: string; customerCode: string; envType: 'production' | 'uat' | 'sandbox'; status: string; databaseName: string; hosts: string[]; sourceTakenAt: string | null;
  maskedAt: string | null; profileVersions: string | null; expiresAt: string | null; allowlistCount: number; createdAt: string;
}

export interface EnvironmentInput { kind: 'uat' | 'sandbox'; adminEmail: string; allowlist: string[]; hosts: string[]; sandboxDays: number | null }

export interface SupportGrantRow {
  id: string; customerCode: string; code: string; envType: string; platformUserId: string; vendorName: string; areas: string[]; reason: string; durationMinutes: number;
  requestedAt: string; status: 'requested' | 'approved' | 'rejected' | 'revoked' | 'expired' | 'withdrawn'; decidedAt: string | null; expiresAt: string | null; revokedAt: string | null;
  lastUsedAt: string | null;
}

export interface SupportInput { environment: string; areas: string[]; reason: string; durationMinutes: number }

export interface SupportOpened { grant: SupportGrantRow; token: string; host: string; expiresAt: string }

export const environmentsApi = {
  list: (code?: string, signal?: AbortSignal) => call<{ items: EnvironmentRow[] }>(`/api/platform/environments?${qs({ code })}`, { signal }).then((a) => a.items),
  report: (code: string, signal?: AbortSignal) => call<Record<string, unknown>>(`/api/platform/environments/${encodeURIComponent(code)}/report`, { signal }),
  progress: (customer: string, kind: string, signal?: AbortSignal) =>
    call<OperationState>(`/api/platform/customers/${encodeURIComponent(customer)}/environments/${encodeURIComponent(kind)}/progress`, { signal }),
  create: (customer: string, input: EnvironmentInput) => post<OperationState>(`/api/platform/customers/${encodeURIComponent(customer)}/environments`, input),
  retire: (code: string, reason: string) => post<undefined>(`/api/platform/environments/${encodeURIComponent(code)}/retire`, { reason }),
};

export const supportApi = {
  list: (code?: string, signal?: AbortSignal) => call<{ items: SupportGrantRow[] }>(`/api/platform/support-grants?${qs({ code })}`, { signal }).then((a) => a.items),
  request: (customer: string, input: SupportInput) => post<SupportGrantRow>(`/api/platform/customers/${encodeURIComponent(customer)}/support-grants`, input),
  open: (id: string) => post<SupportOpened>(`/api/platform/support-grants/${encodeURIComponent(id)}/open`),
  withdraw: (id: string) => post<SupportGrantRow>(`/api/platform/support-grants/${encodeURIComponent(id)}/withdraw`),
};

/** The customer's address that starts a read-only support session: the token travels in the fragment, which no server and no referrer ever sees. */
export function supportSessionUrl(opened: Pick<SupportOpened, 'host' | 'token' | 'expiresAt'>): string {
  return `https://${opened.host}/#${new URLSearchParams({ support: opened.token, until: opened.expiresAt }).toString()}`;
}

// ---------------------------------------------------------------------------------------------------------------- push relay (slice S1.77a)

/** A licence that registered with this host's push relay: facts, limits, block and today's counts; never a token, title or message text. */
export interface PushRelayLicence {
  id: string; licenceCode: string; status: 'active' | 'blocked'; licenceVersion: number; mobileApps: boolean; licenceEndsOn: string | null; licenceCheckedAt: string;
  /** This licence's raised limits; null = the relay's setting. */
  ratePerMinute: number | null; ratePerDay: number | null;
  /** The limits in force; null = not set (the relay then refuses). */
  limitPerMinute: number | null; limitPerDay: number | null;
  blockedAt: string | null; blockedBy: string | null; blockReason: string | null; activeKeys: number; sentToday: number; refusedToday: number;
  lastRefusalCode: string | null; lastRefusalAt: string | null; lastUsedAt: string | null;
}

/** The relay page: this host's relay settings (null = not set, the relay refuses) and the licences. */
export interface PushRelayOverview {
  enabled: boolean; providerConfigured: boolean; ratePerMinute: number | null; ratePerDay: number | null; nonceWindowSeconds: number | null; deliveryRetentionDays: number | null;
  licences: PushRelayLicence[];
  /** Registration windows open now, over every licence (S1.77a review H1). */
  openWindows: PushRelayWindow[];
}

/**
 * A registration window (S1.77a review H1): while it is open, one installation of the licence may register its key with the licence file alone; the window
 * then turns `used`. It ends `closed` by a platform person or `expired` at its end.
 */
export interface PushRelayWindow {
  id: string; licenceCode: string; state: 'open' | 'used' | 'closed' | 'expired'; openedAt: string; closesAt: string; openedBy: string | null; reason: string;
  usedAt: string | null; usedKeyId: string | null; closedAt: string | null; closedBy: string | null;
}

/** A window asked for: the licence code is typed (a brand-new customer has no licence row yet), 1 to 72 whole hours. */
export interface PushRelayWindowInput { licenceCode: string; hours: number; reason: string }

export interface PushRelayKey {
  id: string; keyId: string; state: 'active' | 'retiring' | 'retired' | 'revoked'; fingerprint: string; registeredAt: string; replacesKeyId: string | null; retiresAt: string | null;
  revokedAt: string | null; revokedBy: string | null; revokeReason: string | null; lastUsedAt: string | null;
}

export interface PushRelayDetail {
  licence: PushRelayLicence; installations: PushRelayKey[]; days: { day: string; sent: number; refused: number }[];
  outcomes: { outcome: string; count: number }[]; openUnblockRequestId: string | null;
  /** This licence's registration windows, newest first (at most 50). */
  windows: PushRelayWindow[];
}

export interface PushRelayAnswer { detail: PushRelayDetail | null; requestId: string | null; window: PushRelayWindow | null }

/** Raised limits as sent: a whole number, or null to go back to the relay's setting. */
export interface PushRelayLimits { ratePerMinute: number | null; ratePerDay: number | null }

export const pushRelayApi = {
  overview: (signal?: AbortSignal) => call<PushRelayOverview>('/api/platform/push-relay', { signal }),
  licence: (id: string, signal?: AbortSignal) => call<PushRelayDetail>(`/api/platform/push-relay/licences/${encodeURIComponent(id)}`, { signal }),
  block: (id: string, reason: string) => post<PushRelayAnswer>(`/api/platform/push-relay/licences/${encodeURIComponent(id)}/block`, { reason }),
  askUnblock: (id: string, reason: string) => post<PushRelayAnswer>(`/api/platform/push-relay/licences/${encodeURIComponent(id)}/unblock-request`, { reason }),
  limits: (id: string, limits: PushRelayLimits, reason: string) => post<PushRelayAnswer>(`/api/platform/push-relay/licences/${encodeURIComponent(id)}/limits`, { ...limits, reason }),
  revokeKey: (installationId: string, reason: string) => post<PushRelayAnswer>(`/api/platform/push-relay/keys/${encodeURIComponent(installationId)}/revoke`, { reason }),
  openWindow: (input: PushRelayWindowInput) => post<PushRelayAnswer>('/api/platform/push-relay/windows', input),
  closeWindow: (id: string, reason: string) => post<{ window: PushRelayWindow }>(`/api/platform/push-relay/windows/${encodeURIComponent(id)}/close`, { reason }),
};

/** The overview over all customers (S1.74b, screen S1.74d3): issued licences, pack catalogue, capacity. Counts, sizes and codes only. */
export interface IssuedLicence {
  customer: string; version: number; edition: string; status: string; effectiveFrom: string; expiresAt: string | null; issuedAt: string; revoked: boolean; revokedReason: string | null;
}
export interface CataloguePack { packId: string; latestVersion: string; versions: { version: string; releasedAt: string | null; compatibleFrom: string | null; published: boolean; customers: string[] }[] }
export interface TenantStat { customer: string; cluster: string; sizeBytes: number | null; jobsQueued: number | null; jobsFailed24h: number | null; oldestQueuedMinutes: number | null }
export interface CapacityView {
  measuredAt: string | null; unmeasured: number; clusters: { name: string; region: string; databases: number; maxDatabases: number; sizeBytes: number; jobsQueued: number; jobsFailed24h: number }[];
  largest: TenantStat[]; slow: TenantStat[]; moveCandidates: { customer: string; fromCluster: string; reason: string; sizeBytes: number | null; targets: string[] }[]; alerts: { code: string; subject: string; count: number }[];
}

export const estateApi = {
  licences: (customer: string, signal?: AbortSignal) => call<IssuedLicence[]>(`/api/platform/licences${customer ? `?customer=${encodeURIComponent(customer)}` : ''}`, { signal }),
  packs: (signal?: AbortSignal) => call<CataloguePack[]>('/api/platform/packs', { signal }),
  capacity: (signal?: AbortSignal) => call<CapacityView>('/api/platform/capacity', { signal }),
  measure: () => post<{ customer: string; ok: boolean }[]>('/api/platform/capacity/refresh'),
};

// ---------------------------------------------------------------------------------------------------------------- a customer who leaves, and a move (slice G19)

export interface CopyStatement { state: 'received' | 'declined'; via: 'customer' | 'vendor'; by: string; statement: string | null; at: string; manifestSha256: string | null }

export interface Closing {
  id: string; status: 'closed' | 'deleting' | 'deleted' | 'cancelled'; closedAt: string; reason: string; contactName: string; contactEmail: string; agreedUntil: string | null; noticeSentAt: string | null;
  copy: CopyStatement | null; outsideCopiesUntil: string | null; outsideCopiesNote: string | null; outsideConfirmedAt: string | null; outsideConfirmedBy: string | null;
  deletionStartedAt: string | null; deletionStartedBy: string | null; steps: { step: string; at: string }[]; found: Record<string, number>; errorCode: string | null; places: string[];
  deletedAt: string | null; cancelledAt: string | null; certificateNo: string | null; repeatsCertificateNo: string | null; otherFiles: string[]; statusBefore: 'active' | 'suspended';
}

export interface Leaving {
  customer: string; name: string; customerStatus: string; legalHold: boolean; floorDays: number; legalKeepDays: number | null; firstDay: string | null; filesHeld: number | null; countedAt: string | null;
  unmet: string[]; request: RequestRow | null; running: boolean; steps: string[]; closing: Closing | null;
}

export interface CertificateText {
  number: string; customer: { code: string; name: string }; closed: { at: string; asked_by: string; approved_by: string }; copy: { state: string; by: string } | null;
  deleted: { asked_by: string; approved_by: string; started_by: string; started_at: string; finished_at: string }; destroyed: Record<string, number>; kept: string[];
  outside_copies: { until: string | null; note: string }; servers_not_seen: string[]; exchange_folder_known: boolean; other_files_beside_backups: number;
}

export interface Certificate { number: string; certificate: CertificateText; signature: string; keyId: string; publicKey: string; signedText: string; algorithm: string }

export interface MoveView {
  cluster: string | null; approvedTo: string | null; cutOff: boolean; run: OperationState | null;
}

export interface MoveRow { id: string; fromCluster: string; toCluster: string; fromDatabase: string; status: string; failureCode: string | null; startedAt: string; finishedAt: string | null }

const leavingOf = (code: string) => `/api/platform/customers/${encodeURIComponent(code)}/offboarding`;
export const leavingApi = {
  get: (code: string, signal?: AbortSignal) => call<Leaving>(leavingOf(code), { signal }),
  close: (code: string, body: { reason: string; contactName: string; contactEmail: string; agreedUntil: string | null; earlierCertificate: string | null }) => post<Leaving>(`${leavingOf(code)}/close-request`, body),
  copy: (code: string, state: string, statement: string) => post<Leaving>(`${leavingOf(code)}/copy-statement`, { state, statement }),
  askDelete: (code: string, body: { reason: string; filesHeld: number | null; holdsSettled: boolean; outsideCopiesUntil: string | null; noOutsideCopies: boolean; outsideCopiesNote: string }) => post<Leaving>(`${leavingOf(code)}/delete-request`, body),
  start: (code: string, typed: string) => post<Leaving>(`${leavingOf(code)}/delete`, { code: typed }),
  outsideGone: (code: string, note: string) => post<Leaving>(`${leavingOf(code)}/outside-confirmed`, { note }),
  certificate: (code: string, signal?: AbortSignal) => call<Certificate>(`${leavingOf(code)}/certificate`, { signal }),
  count: (code: string) => post<{ customer: string; ok: boolean }[]>(`/api/platform/capacity/refresh?customer=${encodeURIComponent(code)}`),
};

export const movesApi = {
  get: (code: string, signal?: AbortSignal) => call<MoveView>(`/api/platform/customers/${encodeURIComponent(code)}/move`, { signal }),
  list: (code: string, signal?: AbortSignal) => call<MoveRow[]>(`/api/platform/customers/${encodeURIComponent(code)}/moves`, { signal }),
  ask: (code: string, toCluster: string, reason: string) => post<RequestRow>(`/api/platform/customers/${encodeURIComponent(code)}/move-request`, { toCluster, reason }),
  start: (code: string) => post<OperationState>(`/api/platform/customers/${encodeURIComponent(code)}/move`),
  abort: (code: string, reason: string) => post<unknown>(`/api/platform/customers/${encodeURIComponent(code)}/move-abort`, { reason }),
};
