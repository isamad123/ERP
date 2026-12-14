// The policy answer of the server (`GET /api/kernel/mobile/policy`, S1.61a item 5 and S1.61b) read into what the app does (slice S1.65b Build item 10;
// MOB-07, MOB-08, MOB-23, MOB-26, OFF-11, GHR-16). The app decides nothing the server does not also enforce (MOB-02): these are the screens' choices
// (update screen, lock, notices, which menu entries to show), while every request is still checked on the server.

export type UpdateAdvice = 'none' | 'prompt' | 'force' | 'refused';
export type BiometricRule = 'off' | 'optional' | 'required';

export interface PolicyView {
  update: UpdateAdvice;
  minVersion: string | null;
  currentVersion: string | null;
  biometric: BiometricRule;
  /** Minutes without use after which the app locks (0 = at once when it leaves the screen). */
  inactivityLockMinutes: number;
  /** Hours the app may go without reaching the server before its stored data is locked; null = no limit set (offline is off on the server too). */
  maxOfflineHours: number | null;
  stepUpActions: string[];
  stepUpMinutes: number;
  /** This phone's trust state (`pending`, `trusted`, `blocked`), as the server keeps it. */
  deviceTrust: string | null;
  trustRequired: boolean;
  trustedFunctions: string[];
  /** Licensed feature and add-on keys; a menu entry whose feature is not here is not shown (GHR-16). */
  features: ReadonlySet<string>;
  serverTime: Date | null;
}

const text = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const whole = (v: unknown, fallback: number): number => (typeof v === 'number' && Number.isInteger(v) && v >= 0 ? v : fallback);
const list = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : []);

/**
 * Reads the answer. An unknown update advice is `none`: the app never guesses a version rule, because the server refuses an app below the lowest version on
 * every request (426, which shows the update screen). Otherwise anything missing or unreadable takes the stricter reading: an unknown biometric rule is
 * `optional` (the person may still use it), a missing lock time is 0 (lock as soon as the app leaves the screen).
 */
export function readPolicy(raw: unknown): PolicyView {
  const p = (typeof raw === 'object' && raw !== null ? raw : {}) as Record<string, unknown>;
  const update = p.update;
  const biometric = p.biometricUnlock;
  const offline = p.maxOfflineHours;
  const time = text(p.serverTime);
  return {
    update: update === 'none' || update === 'prompt' || update === 'force' || update === 'refused' ? update : 'none',
    minVersion: text(p.minVersion),
    currentVersion: text(p.currentVersion),
    biometric: biometric === 'off' || biometric === 'optional' || biometric === 'required' ? biometric : 'optional',
    inactivityLockMinutes: whole(p.inactivityLockMinutes, 0),
    maxOfflineHours: typeof offline === 'number' && Number.isFinite(offline) && offline > 0 ? offline : null,
    stepUpActions: list(p.stepUpActions),
    stepUpMinutes: whole(p.stepUpMinutes, 0),
    deviceTrust: text(p.deviceTrust),
    trustRequired: p.trustRequired === true,
    trustedFunctions: list(p.trustedFunctions),
    features: new Set(list(p.features)),
    serverTime: time && !Number.isNaN(Date.parse(time)) ? new Date(time) : null,
  };
}

/** The phone waits for an administrator's approval before trusted functions open (MOB-25): the screen says so and asks again politely. */
export const needsApproval = (policy: PolicyView): boolean => policy.trustRequired && policy.deviceTrust !== 'trusted';

/** A function is offered on this phone when its feature is licensed (GHR-16) and, if it needs a trusted phone, the phone is trusted. */
export function offers(policy: PolicyView, feature: string, functionCode?: string): boolean {
  if (!policy.features.has(feature)) {
    return false;
  }
  return !(functionCode && policy.trustRequired && policy.trustedFunctions.includes(functionCode) && policy.deviceTrust !== 'trusted');
}

/**
 * Whether the stored data is locked because the phone has not reached the server for longer than the policy allows (OFF-11). `lastContact` is the last
 * time the server answered (any answer counts: it proves the session and the phone were checked). No limit set: never locked by time. A clock earlier than
 * the last contact counts as locked, like the inactivity lock (S1.65b review M2).
 */
export function offlineLocked(policy: Pick<PolicyView, 'maxOfflineHours'>, lastContact: Date | null, now: Date): boolean {
  if (policy.maxOfflineHours === null) {
    return false;
  }
  if (lastContact === null || now.getTime() < lastContact.getTime()) {
    return true; // a phone clock set earlier than the last contact never reopens the data (review M2)
  }
  return now.getTime() - lastContact.getTime() > policy.maxOfflineHours * 3_600_000;
}

/**
 * The polite wait before asking again whether an administrator approved the phone: 1, 2, 5, 10 minutes, then every 15. `attempt` counts from 0.
 */
export function approvalPollDelayMs(attempt: number): number {
  const minutes = [1, 2, 5, 10][attempt] ?? 15;
  return minutes * 60_000;
}

/** A version `major.minor.patch` compared number by number (the server's rule, S1.61a `AppVersion`); unreadable is null. */
export function compareVersions(a: string, b: string): number | null {
  const parse = (v: string) => (/^\d{1,4}\.\d{1,4}\.\d{1,4}$/.test(v.trim()) ? v.trim().split('.').map(Number) : null);
  const x = parse(a);
  const y = parse(b);
  if (!x || !y) {
    return null;
  }
  for (let i = 0; i < 3; i++) {
    const a1 = x[i] ?? 0;
    const b1 = y[i] ?? 0;
    if (a1 !== b1) {
      return a1 < b1 ? -1 : 1;
    }
  }
  return 0;
}
