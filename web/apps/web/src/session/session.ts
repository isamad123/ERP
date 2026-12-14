// Session handling in the browser (slice S1.12a, Build item 6, ruling Q3; FR-KRN-IAM-04, spec 13 FR-UX-SEC-04).
// - The access token (5 minutes) is kept in memory only; the refresh token is the HttpOnly cookie (Identity API v3).
// - One tab refreshes at a time (a Web Lock) and shares the new access token with the other tabs (BroadcastChannel),
//   because a second refresh with an already-rotated token would end the session (S1.05 review, rotation reuse).
// - A refresh happens only after activity (pointer, keyboard, touch) in some tab since the last refresh, so the server's
//   idle timeout, counted from the last refresh, still ends forgotten sessions.
// - Two minutes before the idle end with no activity, the warning offers "Stay signed in"; at the idle end the person
//   is sent to sign-in and comes back to the same screen afterwards.
// - Sign-out ends the session on the server and in every tab; if the server cannot confirm it, the person stays signed in (R-071).
import type { AuthAnswer } from '../api/identity';
import { systemClock, type Clock } from './clock';

export type SessionStatus = 'unknown' | 'signedIn' | 'signedOut' | 'expired';

export interface SessionSnapshot {
  status: SessionStatus;
  /** Milliseconds left before the idle end while the warning is shown, else null. */
  warningRemainingMs: number | null;
  /** True after a sign-out the server did not confirm (R-071): the person is still signed in and is told so. */
  signOutFailed: boolean;
}

export type SignOutResult = 'ended' | 'failed';

/** What the manager needs from the browser and the API; the tests give fakes. */
export interface SessionEnvironment {
  clock: Clock;
  refresh(): Promise<AuthAnswer>;
  signOut(accessToken: string): Promise<void>;
  channel: { post(message: SessionMessage): void; listen(handler: (message: SessionMessage) => void): () => void } | null;
  lock<T>(name: string, task: () => Promise<T>): Promise<T>;
  setTimer(handler: () => void, ms: number): number;
  clearTimer(id: number): void;
  activityTarget: Pick<EventTarget, 'addEventListener' | 'removeEventListener'> | null;
}

export type SessionMessage =
  // Times between tabs are ages (milliseconds ago or left), never one tab's clock reading; tokens are ordered by the
  // server's own expiry time, so a newer token always wins whatever each tab's clock says.
  | { type: 'token'; accessToken: string; serverExpiresAt: number; lifeLeftMs: number; idleMinutes: number; refreshedAgoMs: number }
  | { type: 'activity'; at: number }
  | { type: 'hello' }
  | { type: 'ended'; reason: 'signedOut' | 'expired' };

export const WARNING_BEFORE_MS = 2 * 60 * 1000;
/** Refresh this long before the access token expires (when there was activity). */
export const REFRESH_AHEAD_MS = 60 * 1000;
/** The access token's lifetime (S1.05 ruling Q3). */
export const ACCESS_LIFETIME_MS = 5 * 60 * 1000;
const TICK_MS = 1000;
const ACTIVITY_SHARE_MS = 15 * 1000;
const LOCK_NAME = 'erp-session-refresh';
const ACTIVITY_EVENTS = ['pointerdown', 'keydown', 'touchstart', 'wheel'] as const;

export class SessionManager {
  private access: string | null = null;
  private expiresAt = 0;
  private serverExpiresAt = 0;
  private idleMinutes = 30;
  private refreshedAt = 0;
  private lastActivity = 0;
  private lastShared = 0;
  private status: SessionStatus = 'unknown';
  private warningRemainingMs: number | null = null;
  private timer: number | null = null;
  private refreshing: Promise<boolean> | null = null;
  private readonly listeners = new Set<() => void>();
  private signOutFailed = false;
  private snapshot: SessionSnapshot = { status: 'unknown', warningRemainingMs: null, signOutFailed: false };
  private unlisten: (() => void) | null = null;
  /** A vendor support session (slice S1.63b): one read-only token, never refreshed, never shared with or taken from other tabs, ended at its end. */
  private support = false;

  constructor(private readonly env: SessionEnvironment) {}

  /**
   * Starts a vendor support session (slice S1.63b, FR-KRN-TEN-12) from the token the platform console opened for an approved grant. The token lives in this
   * tab's memory only; it is not refreshed (there is no refresh cookie) and ends at its expiry or at the server's first refusal. Other tabs never see it.
   */
  startSupport(accessToken: string, expiresAt: string): boolean {
    const end = Date.parse(expiresAt);
    const now = this.env.clock.now();
    if (!accessToken || !Number.isFinite(end) || end <= now) return false;
    this.support = true;
    this.access = accessToken;
    this.serverExpiresAt = end;
    this.expiresAt = end;
    this.idleMinutes = Math.ceil((end - now) / 60000) + 1;
    this.refreshedAt = now;
    this.lastActivity = now;
    this.warningRemainingMs = null;
    this.setStatus('signedIn');
    this.schedule();
    return true;
  }

  /** True while this tab holds a vendor support session. */
  isSupport(): boolean {
    return this.support;
  }

  /** Joins the other tabs: takes their token if one answers, else tries the cookie once (a new tab or a reload). */
  async resume(waitForTabsMs = 250): Promise<SessionStatus> {
    if (this.support) return this.status;
    this.unlisten = this.env.channel?.listen((m) => this.onMessage(m)) ?? null;
    const target = this.env.activityTarget;
    if (target) ACTIVITY_EVENTS.forEach((e) => target.addEventListener(e, this.onActivity, { passive: true, capture: true }));
    this.lastActivity = this.env.clock.now(); // opening or reloading the page is activity
    if (this.env.channel) {
      this.env.channel.post({ type: 'hello' });
      await new Promise((resolve) => this.env.setTimer(() => resolve(undefined), waitForTabsMs));
    }
    if (this.access === null) {
      const ok = await this.refreshNow();
      if (!ok && this.access === null) this.setStatus('signedOut');
    }
    return this.status;
  }

  dispose(): void {
    this.unlisten?.();
    const target = this.env.activityTarget;
    if (target) ACTIVITY_EVENTS.forEach((e) => target.removeEventListener(e, this.onActivity, { capture: true }));
    if (this.timer !== null) this.env.clearTimer(this.timer);
  }

  /** After a sign-in step answered `tokens`. */
  signedIn(answer: AuthAnswer): void {
    this.accept(answer);
    this.share();
  }

  accessToken(): string | null {
    return this.access;
  }

  getSnapshot = (): SessionSnapshot => this.snapshot;

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  };

  /** "Stay signed in": counts as activity and refreshes at once. */
  async staySignedIn(): Promise<boolean> {
    this.lastActivity = this.env.clock.now();
    return this.refreshNow();
  }

  /**
   * Ends the session on the server and in every tab (R-071, FR-KRN-IAM-04). The session ends here only when the server
   * confirmed (204) or said the session is already gone (401). On any other failure (network, 5xx, busy after the retry)
   * the server session and its cookie remain, so the person stays signed in and is told that sign-out did not work.
   */
  async signOut(): Promise<SignOutResult> {
    if (this.support) {
      this.end('signedOut', false); // a support token has no server session to end; leaving forgets it
      return 'ended';
    }
    this.setSignOutFailed(false);
    const token = this.access;
    try {
      if (token) await this.env.signOut(token);
    } catch (error) {
      if ((error as { status?: unknown } | null)?.status !== 401) {
        this.setSignOutFailed(true);
        return 'failed';
      }
    }
    this.end('signedOut', true);
    return 'ended';
  }

  /** The person leaves the failure message (they stay signed in). */
  dismissSignOutFailure(): void {
    this.setSignOutFailed(false);
  }

  /**
   * For the API client after a 401: one refresh (shared with any refresh already running), but only after activity
   * since the last refresh. A request made without the person (a background poll) must not keep an idle session alive:
   * the server counts the idle time from the last refresh (review S1.12a finding 2).
   */
  async refreshAfterUnauthorized(): Promise<boolean> {
    if (this.support || !this.activeSinceRefresh()) return false;
    return this.refreshNow();
  }

  /**
   * For the API client when a refresh did not help. Without activity no refresh was tried, so the session may still be
   * alive at the server: the idle warning and the idle end come at their time instead.
   */
  sessionEnded(): void {
    if (this.support) {
      if (this.status === 'signedIn') this.end('expired', false); // the grant was revoked or ended: the server refused the token
      return;
    }
    if (this.status === 'signedIn' && this.activeSinceRefresh()) this.end('expired', true);
  }

  private activeSinceRefresh(): boolean {
    return this.lastActivity > this.refreshedAt;
  }

  private onActivity = (): void => {
    const now = this.env.clock.now();
    this.lastActivity = now;
    if (this.warningRemainingMs !== null) return; // the warning needs an explicit "Stay signed in"
    if (now - this.lastShared >= ACTIVITY_SHARE_MS) {
      this.lastShared = now;
      this.env.channel?.post({ type: 'activity', at: now });
    }
  };

  private onMessage(message: SessionMessage): void {
    if (this.support) return; // a support session neither takes nor gives another tab's session
    switch (message.type) {
      case 'token':
        if (message.serverExpiresAt >= this.serverExpiresAt) {
          const now = this.env.clock.now();
          this.access = message.accessToken;
          this.serverExpiresAt = message.serverExpiresAt;
          this.expiresAt = now + message.lifeLeftMs;
          this.idleMinutes = message.idleMinutes;
          this.refreshedAt = Math.max(this.refreshedAt, now - message.refreshedAgoMs);
          this.lastActivity = Math.max(this.lastActivity, this.refreshedAt);
          this.warningRemainingMs = null;
          this.setStatus('signedIn');
          this.schedule();
        }
        break;
      case 'activity':
        // Activity in another tab just now (this tab's own clock; the sender's time is not used).
        if (this.warningRemainingMs === null) this.lastActivity = Math.max(this.lastActivity, this.env.clock.now());
        break;
      case 'hello':
        if (this.access !== null && this.status === 'signedIn') this.share();
        break;
      case 'ended':
        this.end(message.reason, false);
        break;
    }
  }

  private accept(answer: AuthAnswer): void {
    if (answer.outcome !== 'tokens' || !answer.accessToken || !answer.accessTokenExpiresAt) throw new Error('not a token answer');
    const now = this.env.clock.now();
    this.access = answer.accessToken;
    // The server's clock may differ from this computer's: the life left is taken from its answer but kept between 2 and
    // 5 minutes (the token's lifetime), so a skewed clock can neither cause a refresh loop nor a late refresh.
    this.serverExpiresAt = Date.parse(answer.accessTokenExpiresAt);
    const left = this.serverExpiresAt - now;
    this.expiresAt = now + Math.min(Math.max(Number.isFinite(left) ? left : ACCESS_LIFETIME_MS, 2 * 60 * 1000), ACCESS_LIFETIME_MS);
    this.idleMinutes = answer.idleTimeoutMinutes ?? this.idleMinutes;
    this.refreshedAt = now;
    this.lastActivity = Math.max(this.lastActivity, now);
    this.warningRemainingMs = null;
    this.setStatus('signedIn');
    this.schedule();
  }

  private share(): void {
    const now = this.env.clock.now();
    if (this.access) {
      this.env.channel?.post({ type: 'token', accessToken: this.access, serverExpiresAt: this.serverExpiresAt, lifeLeftMs: Math.max(0, this.expiresAt - now),
        idleMinutes: this.idleMinutes, refreshedAgoMs: Math.max(0, now - this.refreshedAt) });
    }
  }

  /** One refresh at a time across tabs; a tab that waited for the lock uses the token another tab just shared. */
  private refreshNow(): Promise<boolean> {
    if (this.refreshing) return this.refreshing;
    const tokenBefore = this.access;
    this.refreshing = this.env.lock(LOCK_NAME, async () => {
      if (this.access !== null && this.access !== tokenBefore) return true; // another tab refreshed while we waited
      try {
        this.accept(await this.env.refresh());
        this.share();
        return true;
      } catch {
        // A refresh that started before a sign-in finished (the page's first check, S1.12b finding) must not end the
        // session the sign-in just made: only the session it tried to refresh ends.
        if (this.status === 'signedIn' && this.access === tokenBefore) this.end('expired', true);
        return this.access !== null && this.access !== tokenBefore;
      }
    }).finally(() => { this.refreshing = null; });
    return this.refreshing;
  }

  private idleEnd(): number {
    return this.refreshedAt + this.idleMinutes * 60 * 1000;
  }

  private schedule(): void {
    if (this.timer !== null) this.env.clearTimer(this.timer);
    this.timer = this.env.setTimer(() => this.tick(), TICK_MS);
  }

  private tick(): void {
    this.timer = null;
    if (this.status !== 'signedIn') return;
    const now = this.env.clock.now();
    if (this.support) {
      if (now >= this.expiresAt) this.end('expired', false);
      else this.schedule();
      return;
    }
    const active = this.activeSinceRefresh();
    const idleEnd = this.idleEnd();
    if (now >= idleEnd) {
      this.end('expired', true);
      return;
    }

    if (active && this.warningRemainingMs === null && (now >= this.expiresAt - REFRESH_AHEAD_MS || now >= idleEnd - WARNING_BEFORE_MS)) {
      void this.refreshNow().then(() => this.schedule());
      return;
    }

    if (!active && now >= idleEnd - WARNING_BEFORE_MS) {
      this.warningRemainingMs = idleEnd - now;
      this.publish();
    }
    this.schedule();
  }

  private end(reason: 'signedOut' | 'expired', tellOthers: boolean): void {
    this.support = false;
    this.access = null;
    this.expiresAt = 0;
    this.serverExpiresAt = 0;
    this.warningRemainingMs = null;
    this.signOutFailed = false;
    if (this.timer !== null) this.env.clearTimer(this.timer);
    this.timer = null;
    if (tellOthers) this.env.channel?.post({ type: 'ended', reason });
    this.setStatus(reason);
  }

  private setSignOutFailed(value: boolean): void {
    this.signOutFailed = value;
    this.publish();
  }

  private setStatus(status: SessionStatus): void {
    this.status = status;
    this.publish();
  }

  private publish(): void {
    if (this.snapshot.status === this.status && this.snapshot.warningRemainingMs === this.warningRemainingMs && this.snapshot.signOutFailed === this.signOutFailed) return;
    this.snapshot = { status: this.status, warningRemainingMs: this.warningRemainingMs, signOutFailed: this.signOutFailed };
    this.listeners.forEach((listener) => listener());
  }
}

/** The real browser environment. */
export function browserEnvironment(refresh: () => Promise<AuthAnswer>, signOut: (token: string) => Promise<void>, clock: Clock = systemClock): SessionEnvironment {
  const bc = typeof BroadcastChannel === 'undefined' ? null : new BroadcastChannel('erp-session');
  return {
    clock,
    refresh,
    signOut,
    channel: bc && {
      post: (message) => bc.postMessage(message),
      listen: (handler) => {
        const listener = (event: MessageEvent<SessionMessage>) => handler(event.data);
        bc.addEventListener('message', listener);
        return () => bc.removeEventListener('message', listener);
      },
    },
    lock: (name, task) => (navigator.locks ? navigator.locks.request(name, task) : task()),
    setTimer: (handler, ms) => window.setTimeout(handler, ms),
    clearTimer: (id) => window.clearTimeout(id),
    activityTarget: window,
  };
}

/**
 * The support token the platform console put in the address's fragment (`#support=<token>&until=<time>`, slice S1.63b): read once and removed from the address
 * at once, so it is in no history entry, bookmark or referrer (a fragment is never sent to a server). Null when the address carries none.
 */
export function takeSupportFragment(location: Pick<Location, 'hash' | 'pathname' | 'search'>, history: Pick<History, 'replaceState'>): { token: string; until: string } | null {
  if (!location.hash.startsWith('#support=')) return null;
  const values = new URLSearchParams(location.hash.slice(1));
  history.replaceState(null, '', location.pathname + location.search);
  const token = values.get('support');
  const until = values.get('until');
  return token && until ? { token, until } : null;
}
