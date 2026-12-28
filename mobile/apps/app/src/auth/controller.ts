// The sign-in and session controller (slice S1.65b Build items 6 to 10). It decides which screen shows; the screens only render its state and call its
// actions. Every decision the server makes stays the server's (MOB-02): this code follows the answers of sign-in, refresh, step-up and the policy, and the
// conventions of docs/runbooks/mobile-api.md. All phone parts are injected (ports.ts), so the whole flow is unit tested without a phone.
import {
  ApiClient, ApiError, InactivityLock, OfflineError, biometricOffer, checkHost, confirmPendingWipe, lookupTenantEndpoint, mayChangeHost, needsApproval,
  offlineLocked, parseSetupQr, readManagedConfig, readPolicy, approvalPollDelayMs, subjectOf, unreachable, wipeDevice,
} from '@erp/mobile-api-client';
import type { Clock, DeviceInfo, PolicyView, SetupTarget, SignInStep, StoredSession } from '@erp/mobile-api-client';
import { wipeNotes } from '../offline/trail';
import type { NetworkPorts, PhonePlatform, SecureKeyStore } from './ports';
import type { SessionVault } from './vault';

export const StoreKeys = {
  host: 'erp.endpoint.host',
  installId: 'erp.install.id',
  policy: 'erp.policy',
  lastContact: 'erp.last_contact',
  biometricAsked: 'erp.biometric.asked',
  pendingWipe: 'erp.wipe.pending',
  /** The user whose data this phone holds (R-1802, MSEC-03, OFF-12): another person's sign-in erases it before their session opens anything. */
  owner: 'erp.data.owner',
  /** Erase steps not finished (review M3): written before the first step, so an app closed half-way goes on with them; retried at every start and on "OK", the app does nothing else meanwhile. */
  erasePending: 'erp.wipe.erase_pending',
} as const;

export type Screen =
  | { name: 'starting' }
  | { name: 'setup'; managedLocked: boolean; managedUnusable: boolean; error?: string; retryAfter?: number; busy?: boolean; hasLookup: boolean }
  | { name: 'sign_in'; host: string; managedLocked: boolean; error?: string; retryAfter?: number; busy?: boolean }
  | { name: 'mfa'; methods: string[]; error?: string; emailSent?: boolean; busy?: boolean }
  | { name: 'password_change'; error?: string; errors?: string[]; busy?: boolean }
  | { name: 'enrol_on_web'; host: string }
  | { name: 'biometric'; required: boolean; error?: string }
  | { name: 'approval'; attempt: number; error?: string }
  | { name: 'update'; mode: 'force' | 'refused'; minVersion: string | null }
  | { name: 'locked'; method: 'biometric' | 'password'; error?: string; busy?: boolean }
  | { name: 'offline_locked'; error?: string }
  | { name: 'wiped'; discarded: number; failed: string[] }
  | { name: 'signed_out'; reason: string }
  | { name: 'ready'; host: string; updatePrompt: boolean; policy: PolicyView; stepUpError?: string };

export interface ControllerDeps {
  store: SecureKeyStore;
  vault: SessionVault;
  platform: PhonePlatform;
  network: NetworkPorts;
  clock: Clock;
  /** Schedules the polite approval check (tests run it by hand). Returns a cancel function. */
  schedule(ms: number, run: () => void): () => void;
}

/** What an erase of the person's data takes away, in this order; `keys` (the whole setup) belongs to a wipe only. */
const PERSON = ['session', 'database', 'files', 'choices'];
/** The answer came for a session that is over (somebody signed out meanwhile): whoever waited for it does nothing more (review R-1802 M1). */
const OVER = new Error('session over');
/** The session's client hashes nothing (uploads bring their own). */
const sha256 = () => Promise.resolve('');
const isOffline = (e: unknown) => e instanceof OfflineError;
const code = (e: unknown) => (e instanceof ApiError ? e.code : isOffline(e) ? 'errors.client.offline' : 'errors.client.unexpected');

export class SessionController {
  private screen: Screen = { name: 'starting' };
  private readonly listeners = new Set<(s: Screen) => void>();
  private host: string | null = null;
  private api: ApiClient | null = null;
  private challenge: string | null = null;
  private managed = { target: null as SetupTarget | null, locked: false, unusable: false };
  private readonly lock: InactivityLock;
  private cancelPoll: (() => void) | null = null;
  private wiping = false;
  /** The phone's details the client layer sends with every sign-in step and refresh; filled before each (S1.61a). */
  private readonly deviceInfo: DeviceInfo;

  constructor(private readonly d: ControllerDeps) {
    this.lock = new InactivityLock(d.clock, 0);
    this.deviceInfo = { installId: '', platform: 'android', appVersion: d.platform.appVersion, osVersion: d.platform.osVersion, model: d.platform.model };
  }

  /** The fixed host (empty only before setup, when no screen that names it can show). */
  private get hostName(): string {
    return this.host ?? '';
  }

  /** The client of the fixed host; asked for only once a host is set. */
  private get client(): ApiClient {
    if (this.api === null) {
      throw new OfflineError(new Error('no host set'));
    }
    return this.api;
  }

  get state(): Screen {
    return this.screen;
  }

  // ---- what the shell of S1.65c reads (no rule of its own: the controller stays the one way in and out of a session)
  /** The client of the fixed host, or null before setup. The shell's sync and widgets use it; every request is still checked on the server. */
  get shellApi(): ApiClient | null {
    return this.api;
  }

  /** The last policy answer as the server sent it (branding, widget order and links are optional keys the shell reads), or null. */
  async rawPolicy(): Promise<unknown> {
    try {
      const raw = await this.d.store.get(StoreKeys.policy);
      return raw ? (JSON.parse(raw) as unknown) : null;
    } catch {
      return null;
    }
  }

  /** The phone is set up by the company's own configuration: the host cannot be changed here. */
  get isManaged(): boolean {
    return this.managed.locked;
  }

  lastContactAt(): Promise<Date | null> {
    return this.lastContact();
  }

  /** A synchronisation reached the server: that counts as contact for the offline limit (OFF-11), like the policy call does. */
  recordContact(): Promise<void> {
    return this.contact();
  }

  subscribe(listener: (s: Screen) => void): () => void {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  private show(screen: Screen): Screen {
    this.screen = screen;
    // Screens with company data hide from screenshots and the task switcher (MSEC-10); the setup and sign-in screens hold none.
    void this.d.platform.setSecureWindow(screen.name === 'ready' || screen.name === 'locked' || screen.name === 'offline_locked');
    for (const l of this.listeners) l(screen);
    return screen;
  }

  // ================================================================== start and setup (item 6)
  async start(): Promise<Screen> {
    if ((await this.d.store.get(StoreKeys.erasePending)) !== null) {
      const left = await this.retryErase();
      if (left.length > 0) {
        return this.show({ name: 'wiped', discarded: 0, failed: left });
      }
    }
    await this.retryPendingWipe();
    this.managed = readManagedConfig(this.d.platform.managedConfig());
    this.host = await this.d.store.get(StoreKeys.host);
    if (this.managed.target) {
      const target = await this.resolve(this.managed.target).catch(() => null);
      if (target && this.host !== null && !mayChangeHost(this.host, target, false)) {
        // The company moved the phone to another server: the old company's data goes first (items 6 and 11).
        await this.wipe('host_change');
      }
      if (target && this.host === null) {
        await this.fixHost(target);
      }
    }
    if (this.host === null) {
      return this.showSetup();
    }
    this.bindApi(this.host);
    const stored = await this.d.vault.stored();
    if (!stored.present) {
      return this.showSignIn();
    }
    return this.lockNow();
  }

  private showSignIn(more: { error?: string; retryAfter?: number; busy?: boolean } = {}): Screen {
    return this.show({ name: 'sign_in', host: this.hostName, managedLocked: this.managed.locked, ...more });
  }

  /** The server refuses this app version (426). */
  private showRefused(minVersion: string | null = null): Screen {
    return this.show({ name: 'update', mode: 'refused', minVersion });
  }

  private showSetup(error?: string, retryAfter?: number): Screen {
    return this.show({ name: 'setup', managedLocked: this.managed.locked, managedUnusable: this.managed.unusable, hasLookup: this.d.network.lookup !== null, error, retryAfter });
  }

  /** The person typed a company code (looked up at the vendor) or the company's server address. */
  async submitSetup(input: string): Promise<Screen> {
    if (this.managed.locked || this.screen.name !== 'setup') {
      return this.screen;
    }
    const text = input.trim();
    // A company code is letters and digits only; anything with a dot, colon or slash is an address and goes through the host checks.
    const target: SetupTarget = /[.:/@\\]/.test(text) ? { host: text } : { code: text };
    return this.useTarget(target);
  }

  /** The text of a scanned setup QR code (only the documented `erp-setup:1;…` form is accepted). */
  async submitQr(text: string): Promise<Screen> {
    if (this.managed.locked || this.screen.name !== 'setup') {
      return this.screen;
    }
    const target = parseSetupQr(text);
    return target ? this.useTarget(target) : this.showSetup('setup.qr_unknown');
  }

  private async useTarget(target: SetupTarget): Promise<Screen> {
    this.show({ ...(this.screen as Extract<Screen, { name: 'setup' }>), busy: true, error: undefined });
    try {
      const host = await this.resolve(target);
      if (!mayChangeHost(this.host, host, false)) {
        return this.showSetup('setup.host_change_needs_wipe');
      }
      await this.fixHost(host);
      return this.showSignIn();
    } catch (e) {
      const retry = e instanceof ApiError ? e.retryAfterSeconds : undefined;
      return this.showSetup(e instanceof ApiError && e.code.startsWith('setup.') ? e.code : code(e), retry);
    }
  }

  private async resolve(target: SetupTarget): Promise<string> {
    if ('host' in target) {
      const checked = checkHost(target.host);
      if (!checked.ok) {
        throw new ApiError(400, `setup.host_${checked.reason}`);
      }
      return checked.host;
    }
    if (this.d.network.lookup === null) {
      throw new ApiError(400, 'setup.no_lookup');
    }
    return lookupTenantEndpoint(this.d.network.lookup, target.code);
  }

  private async fixHost(host: string): Promise<void> {
    this.host = host;
    await this.d.store.set(StoreKeys.host, host);
    this.bindApi(host);
  }

  /**
   * The client of one session: once that session is cleared the client finds no token and keeps none, so work still under way for one person can neither go out with the next person's
   * token nor put its own session back (review R-1802 M1). Every sign-in gets a new one.
   */
  private bindApi(host: string): void {
    const { vault } = this.d;
    const { epoch } = vault;
    const mine = () => vault.epoch === epoch;
    this.api = new ApiClient({
      transport: this.d.network.transportFor(host),
      clock: this.d.clock,
      tokens: {
        read: () => (mine() ? vault.read() : Promise.resolve(null)),
        write: (s) => (mine() ? vault.write(s) : Promise.resolve()),
        clear: () => (mine() ? vault.clear() : Promise.resolve()),
      },
      device: this.deviceInfo,
      sha256,
      onWipe: () => (mine() ? this.wipe('revoked').then(() => undefined) : undefined),
      onUpdateRequired: (min) => {
        this.showRefused(min);
      },
    });
  }

  /** A client with tokens of its own (none, or those of a session the phone has already forgotten): the vault never sees it. */
  private detached(host: string, session: StoredSession | null): ApiClient {
    let kept = session;
    return new ApiClient({ transport: this.d.network.transportFor(host), clock: this.d.clock, device: { ...this.deviceInfo }, sha256,
      tokens: { read: () => Promise.resolve(kept), write: (s) => Promise.resolve(void (kept = s)), clear: () => Promise.resolve(void (kept = null)) } });
  }

  /** Waits for an answer; when the session it was asked for is over by then, the caller stops (`OVER`). */
  private own<T>(work: Promise<T>): Promise<T> {
    const { epoch } = this.d.vault;
    return work.finally(() => {
      if (this.d.vault.epoch !== epoch) throw OVER;
    });
  }

  /** The installation identifier: random, made once per install, never a hardware identifier (S1.61a, MOB-24); gone with a wipe. */
  private async installId(): Promise<string> {
    let id = await this.d.store.get(StoreKeys.installId);
    if (id === null) {
      id = Array.from(this.d.platform.randomBytes(16), (b) => b.toString(16).padStart(2, '0')).join('');
      await this.d.store.set(StoreKeys.installId, id);
    }
    return id;
  }

  /** Every sign-in step and refresh sends the phone's current details (S1.61a): the installation, versions and the risk signals as booleans. */
  private async device(): Promise<void> {
    this.deviceInfo.installId = await this.installId();
    this.deviceInfo.riskSignals = this.d.platform.riskSignals();
  }

  // ================================================================== sign-in and MFA (item 7)
  async signIn(login: string, password: string): Promise<Screen> {
    if (!this.api || !this.host) return this.screen;
    this.showSignIn({ busy: true });
    try {
      // Nobody's session is open here: what is left of one goes, and the new session gets a client of its own.
      await this.d.vault.clear();
      this.bindApi(this.host);
      // From now on a phone without an owner holds data of nobody we know; an unlock may only take over a phone that never came this way (`takeOver`).
      if ((await this.d.store.get(StoreKeys.owner)) === null) await this.d.store.set(StoreKeys.owner, '-');
      await this.device();
      return await this.afterStep(await this.own(this.client.signIn(login.trim(), password)));
    } catch (e) {
      return this.stepFailed(e, () => this.showSignIn({ error: code(e), retryAfter: e instanceof ApiError ? e.retryAfterSeconds : undefined }));
    }
  }

  async verifyMfa(value: string, recovery = false): Promise<Screen> {
    if (!this.api || this.challenge === null || this.screen.name !== 'mfa') return this.screen;
    const methods = this.screen.methods;
    this.show({ name: 'mfa', methods, busy: true });
    try {
      await this.device();
      return await this.afterStep(await this.own(this.api.verifyMfa(this.challenge, value.trim(), { recoveryCode: recovery })));
    } catch (e) {
      return this.stepFailed(e, () => this.show({ name: 'mfa', methods, error: code(e) }));
    }
  }

  async sendEmailCode(): Promise<Screen> {
    if (!this.api || this.challenge === null || this.screen.name !== 'mfa') return this.screen;
    const methods = this.screen.methods;
    try {
      await this.own(this.api.sendEmailCode(this.challenge));
      return this.show({ name: 'mfa', methods, emailSent: true });
    } catch (e) {
      return this.stepFailed(e, () => this.show({ name: 'mfa', methods, error: code(e) }));
    }
  }

  async changeRequiredPassword(newPassword: string): Promise<Screen> {
    if (!this.api || this.challenge === null) return this.screen;
    this.show({ name: 'password_change', busy: true });
    try {
      await this.device();
      return await this.afterStep(await this.own(this.api.changeRequiredPassword(this.challenge, newPassword)));
    } catch (e) {
      const errors = e instanceof ApiError && Array.isArray(e.extensions.errors) ? (e.extensions.errors as string[]) : undefined;
      return this.stepFailed(e, () => this.show({ name: 'password_change', error: code(e), errors }));
    }
  }

  /** Account recovery opens the company's web page (MOB-27): the server answers the same whether or not the account exists. */
  forgotPassword(): Promise<void> {
    return this.openWeb('forgot-password');
  }

  /** The company's web page (MFA enrolment is done there, item 7). */
  openWeb(page = ''): Promise<void> {
    return this.host ? this.d.platform.openUrl(`https://${this.host}/${page}`) : Promise.resolve();
  }

  private async afterStep(step: SignInStep): Promise<Screen> {
    this.challenge = step.challengeToken ?? null;
    switch (step.outcome) {
      case 'mfa_required':
        return this.show({ name: 'mfa', methods: step.mfaMethods ?? [] });
      case 'password_change_required':
        return this.show({ name: 'password_change' });
      case 'mfa_enrolment_required':
        return this.show({ name: 'enrol_on_web', host: this.hostName });
      default:
        this.challenge = null;
        if (!step.signedIn) {
          return this.showSignIn({ error: 'errors.auth.sign_in_failed' });
        }
        if (!(await this.takeOver(step.userId ?? null))) {
          return this.screen;
        }
        return this.afterSession(true);
    }
  }

  /**
   * The data on the phone belongs to one person (R-1802): the encrypted store holds their records and the actions they have not sent yet. A session that ended by itself
   * (time, an administrator, a block) leaves that data for the same person's next sign-in; when somebody else opens a session, or it cannot be told who, it is erased before that
   * session opens it, so nobody sees another person's data and no action is sent in another person's name. Asked at EVERY opening, also at an unlock: the app may have been closed
   * between the sign-in and the erase (review H1). False when the erase failed: the app stays on the "wiped" screen and tries again, and the new session is ended.
   * Work of the other person that was never sent is erased only after a yes (R-1980); after a no the new session ends and the data waits for its owner.
   */
  private async takeOver(user: string | null, unlock = false): Promise<boolean> {
    const owner = await this.d.store.get(StoreKeys.owner);
    if (user !== null && owner === user) {
      return true;
    }
    if (user !== null && unlock && owner === null) {
      await this.d.store.set(StoreKeys.owner, user); // set up by an app from before the owner was kept, and nobody signed in since: the data is this person's (review L3)
      return true;
    }
    if (!(await this.own(this.d.platform.mayErase()))) {
      await this.endSession();
      this.showSignIn();
      return false;
    }
    const failed = await this.erase(PERSON.slice(1), user);
    if (failed.length > 0) {
      await this.endSession();
      this.show({ name: 'wiped', discarded: 0, failed });
      return false;
    }
    return true;
  }

  /**
   * Runs the named erase steps, each even when an earlier one failed, and answers those that failed. What is to be done is written down first and crossed out last, after the new
   * owner is known: closed at any point in between, the app goes on with it at the next start (review H1).
   */
  private async erase(names: string[], owner: string | null = null): Promise<string[]> {
    const { store, vault, platform } = this.d;
    const steps: Record<string, () => Promise<unknown>> = {
      session: () => vault.clear(),
      database: () => platform.eraseDatabase(),
      files: () => platform.eraseFiles(),
      choices: () => Promise.all([StoreKeys.owner, StoreKeys.policy, StoreKeys.lastContact, StoreKeys.biometricAsked].map((key) => store.remove(key))),
      keys: () => this.eraseKeys([StoreKeys.erasePending, StoreKeys.pendingWipe]),
    };
    const note = (left: string[]) => store.set(StoreKeys.erasePending, JSON.stringify(left));
    await note(names).catch(() => undefined); // a phone that cannot write it down still erases
    platform.endAlerts();
    const failed: string[] = [];
    for (const name of names) {
      await steps[name]?.().catch(() => failed.push(name));
    }
    if (failed.length > 0) {
      await note(failed).catch(() => undefined);
      return failed;
    }
    try {
      if (owner !== null) await store.set(StoreKeys.owner, owner);
      await store.remove(StoreKeys.erasePending);
    } catch {
      return ['choices']; // the note stays: the next start erases again rather than guess whose data it is
    }
    return failed;
  }

  /**
   * The phone forgets the session at once, also one that is locked; the server is told in the background with the session's own tokens, so a slow or missing connection holds
   * nothing up (review M2, L2). It ends the session and its push address. A session under biometric unlock cannot be read without the prompt: it ends by its own time.
   */
  private async endSession(): Promise<void> {
    const { vault } = this.d;
    await this.device().catch(() => undefined);
    if (!vault.isOpen) await vault.loadPlain().catch(() => false);
    const session = await vault.read();
    if (session !== null && this.host !== null) {
      void this.detached(this.host, session).signOut();
    }
    await vault.clear().catch(() => undefined);
  }

  /** What every step answers alike: an app that is too old (426), a session that is over, a wipe already running (onWipe). Null for anything else. */
  private settled(e: unknown): Screen | null {
    if (e instanceof ApiError && e.status === 426) {
      return this.showRefused(e.extensions.minVersion as string | undefined);
    }
    return e === OVER || code(e) === 'errors.iam.device.wipe_required' ? this.screen : null;
  }

  /** Refusals that are not about the typed values: an old app (426) or a phone the server ended. */
  private stepFailed(e: unknown, otherwise: () => Screen): Screen {
    const settled = this.settled(e);
    if (settled) return settled;
    if (e instanceof ApiError && e.code === 'errors.auth.sign_in_failed' && this.screen.name !== 'sign_in' && this.challenge !== null) {
      // A challenge that ran out or was used up: start again from the password (never says which).
      this.challenge = null;
      return this.showSignIn({ error: 'errors.auth.sign_in_failed' });
    }
    return otherwise();
  }

  // ================================================================== after a session is open: policy, update, approval, biometric (items 8 to 10)
  /**
   * `opened` is true right after a sign-in step, the biometric prompt or the server's password check (review M1). From a screen reached without one (a poll of the
   * approval, the biometric offer), the inactivity lock still applies: a phone left on the approval screen for hours locks before it shows company screens.
   */
  private async afterSession(opened: boolean): Promise<Screen> {
    if (!opened && this.lock.shouldLock()) {
      return this.lockNow();
    }
    const { epoch } = this.d.vault;
    let policy: PolicyView;
    try {
      const body = (await this.own(this.client.policy())).body;
      policy = readPolicy(body);
      await this.d.store.set(StoreKeys.policy, JSON.stringify(body ?? null));
      await this.contact();
    } catch (e) {
      if (unreachable(e)) {
        const cached = await this.cachedPolicy();
        if (offlineLocked(cached, await this.lastContact(), this.d.clock.now())) {
          this.d.vault.lock();
          return this.show({ name: 'offline_locked', error: isOffline(e) ? undefined : code(e) });
        }
        policy = cached;
      } else {
        return this.sessionFailed(e);
      }
    }
    if (this.d.vault.epoch !== epoch) return this.screen;
    this.lock.setMinutes(policy.inactivityLockMinutes);
    if (opened) {
      this.lock.unlocked();
    } else if (this.lock.shouldLock()) {
      return this.lockNow();
    }
    if (policy.update === 'force' || policy.update === 'refused') {
      return this.show({ name: 'update', mode: policy.update, minVersion: policy.minVersion });
    }
    if (needsApproval(policy)) {
      return this.waitForApproval(0);
    }
    if (policy.biometric === 'off' && this.d.vault.biometric) {
      await this.d.vault.disableBiometric();
    }
    const offer = biometricOffer(policy.biometric, await this.d.platform.biometricAvailable());
    if (!this.d.vault.biometric && (offer === 'require' || (offer === 'offer' && (await this.d.store.get(StoreKeys.biometricAsked)) === null))) {
      return this.show({ name: 'biometric', required: offer === 'require' });
    }
    return this.show({ name: 'ready', host: this.hostName, updatePrompt: policy.update === 'prompt', policy });
  }

  private async sessionFailed(e: unknown): Promise<Screen> {
    const settled = this.settled(e);
    if (settled) return settled;
    if (e instanceof ApiError && (e.status === 401 || e.status === 403)) {
      // The session ended (absolute lifetime, idle, revoked by an administrator, sign-out elsewhere) or the phone is blocked or unlicensed: sign in again.
      await this.d.vault.clear();
    }
    return this.show({ name: 'signed_out', reason: code(e) });
  }

  private contact(): Promise<void> {
    return this.d.store.set(StoreKeys.lastContact, this.d.clock.now().toISOString());
  }

  private async lastContact(): Promise<Date | null> {
    const t = await this.d.store.get(StoreKeys.lastContact);
    return t && !Number.isNaN(Date.parse(t)) ? new Date(t) : null;
  }

  private async cachedPolicy(): Promise<PolicyView> {
    const raw = await this.d.store.get(StoreKeys.policy);
    try {
      return readPolicy(raw ? JSON.parse(raw) : null);
    } catch {
      return readPolicy(null);
    }
  }

  /** Biometric unlock: on (one device prompt) or not now; when the policy requires it there is no "not now" (MOB-23). */
  async chooseBiometric(enable: boolean): Promise<Screen> {
    if (this.screen.name !== 'biometric') return this.screen;
    const required = this.screen.required;
    if (enable) {
      if (!(await this.d.vault.enableBiometric())) {
        return this.show({ name: 'biometric', required, error: 'auth.biometric.failed' });
      }
    } else if (required) {
      return this.screen;
    }
    await this.d.store.set(StoreKeys.biometricAsked, '1');
    return this.afterSession(false);
  }

  private waitForApproval(attempt: number): Screen {
    this.cancelPoll?.();
    this.cancelPoll = this.d.schedule(approvalPollDelayMs(attempt), () => void this.checkApproval(attempt + 1));
    return this.show({ name: 'approval', attempt });
  }

  /** Asks again whether an administrator trusted the phone (the screen's button, or the polite timer). */
  async checkApproval(attempt = 0): Promise<Screen> {
    if (this.screen.name !== 'approval' || !this.api) return this.screen;
    this.cancelPoll?.();
    this.cancelPoll = null;
    try {
      const policy = readPolicy((await this.own(this.api.policy())).body);
      await this.contact();
      return needsApproval(policy) ? this.waitForApproval(attempt) : this.afterSession(false);
    } catch (e) {
      if (unreachable(e)) {
        this.waitForApproval(attempt);
        return this.show({ name: 'approval', attempt, error: code(e) });
      }
      return this.sessionFailed(e);
    }
  }

  // ================================================================== lock and unlock (item 9)
  lockNow(): Screen {
    this.d.vault.lock();
    this.d.schedule(30_000, () => this.d.vault.dropPending()); // a refresh in flight at the lock has this long to be sealed (review L1)
    this.lock.lock();
    return this.show({ name: 'locked', method: this.d.vault.biometric ? 'biometric' : 'password' });
  }

  interaction(): void {
    this.lock.touch();
  }

  /** Screens shown while a session is open in memory: the inactivity lock watches all of them, not only `ready` (review M1). */
  private holdsSession(): boolean {
    return ['ready', 'approval', 'biometric', 'update'].includes(this.screen.name) && this.d.vault.isOpen;
  }

  background(): void {
    if (this.holdsSession() && this.lock.leave()) {
      this.lockNow();
    }
  }

  foreground(): void {
    if (!this.holdsSession()) {
      return;
    }
    if (this.lock.shouldLock()) {
      this.lockNow();
      return;
    }
    if (this.screen.name === 'ready') {
      void this.resumePolicy(); // item 10: the policy is read again on resume (review L2)
    }
  }

  /** On resume: a forced update, a new approval requirement or a changed lock time reaches an open app without waiting for a refused request. */
  private async resumePolicy(): Promise<void> {
    try {
      const body = (await this.own(this.client.policy())).body;
      const policy = readPolicy(body);
      await this.d.store.set(StoreKeys.policy, JSON.stringify(body ?? null));
      await this.contact();
      if (this.screen.name !== 'ready') return;
      this.lock.setMinutes(policy.inactivityLockMinutes);
      if (policy.update === 'force' || policy.update === 'refused') {
        this.show({ name: 'update', mode: policy.update, minVersion: policy.minVersion });
      } else if (needsApproval(policy)) {
        this.waitForApproval(0);
      } else {
        this.show({ ...this.screen, updatePrompt: policy.update === 'prompt', policy });
      }
    } catch {
      // offline or refused: the cached policy stays; a refusal of the session is handled by the next request
    }
  }

  async unlockWithBiometric(): Promise<Screen> {
    if (this.screen.name !== 'locked') return this.screen;
    const result = await this.d.vault.unlockWithBiometric();
    if (result === 'cancelled') {
      return this.show({ name: 'locked', method: 'biometric', error: 'auth.lock.cancelled' });
    }
    if (result !== 'unlocked') {
      // The system dropped the key (new fingerprints, screen lock removed): the session cannot be opened on this phone any more.
      await this.d.vault.clear();
      return this.show({ name: 'signed_out', reason: 'auth.lock.biometric_changed' });
    }
    return this.reopen();
  }

  /** Password unlock: the server checks the password with a step-up of the stored session (online only). */
  async unlockWithPassword(password: string): Promise<Screen> {
    if (this.screen.name !== 'locked' || !this.api) return this.screen;
    const method = this.screen.method;
    this.show({ name: 'locked', method, busy: true });
    if (!this.d.vault.biometric && !(await this.d.vault.loadPlain())) {
      return this.showSignIn();
    }
    if (this.d.vault.biometric) {
      return this.show({ name: 'locked', method: 'biometric' });
    }
    try {
      await this.device();
      const user = subjectOf((await this.own(this.api.refresh())).accessToken);
      await this.own(this.api.stepUp({ password }));
      if (!(await this.takeOver(user, true))) return this.screen;
    } catch (e) {
      if (e === OVER) return this.screen;
      this.d.vault.lock();
      if (e instanceof ApiError && e.status === 400) {
        return this.show({ name: 'locked', method, error: 'errors.auth.reauthentication_failed' });
      }
      if (unreachable(e) && code(e) !== 'errors.tenant.read_only') {
        // Nobody can check the password now: the app stays closed and the session stays (a customer that is shut included, R-1976). A read-only customer's server from
        // before S1.76b refuses this check for weeks but takes a sign-in, so there the person signs in again: their work waits for them (RM1; a newer server takes the check, R-1979).
        return this.show({ name: 'locked', method, error: isOffline(e) ? 'auth.lock.offline' : code(e) });
      }
      return this.sessionFailed(e);
    }
    return this.afterSession(true);
  }

  /** After the biometric prompt: a fresh access token from the server when it can be reached; offline, or while the customer is shut (R-1976), the app opens on its stored data within OFF-11. */
  private async reopen(): Promise<Screen> {
    try {
      await this.device();
      if (!(await this.takeOver(subjectOf((await this.own(this.client.refresh())).accessToken), true))) return this.screen;
    } catch (e) {
      if (!unreachable(e)) {
        return this.sessionFailed(e);
      }
    }
    return this.afterSession(true);
  }

  /** A gated function asked for a step-up (`errors.iam.step_up.required`): the person proves the password or an authenticator code again. */
  async stepUp(proof: { password?: string; code?: string }): Promise<boolean> {
    if (!this.api || this.screen.name !== 'ready') return false;
    try {
      await this.own(this.api.stepUp(proof));
      this.show({ ...this.screen, stepUpError: undefined });
      return true;
    } catch (e) {
      if (e === OVER) return false;
      this.show({ ...this.screen, stepUpError: e instanceof ApiError && e.status === 400 ? 'errors.auth.reauthentication_failed' : code(e) });
      return false;
    }
  }

  // ================================================================== sign-out, host change, wipe (items 6, 10, 11)
  /** The person signs out, from the shell, the lock screen or the approval screen alike: the session ends and their data leaves the phone (OFF-12; R-1802). */
  async signOut(): Promise<Screen> {
    this.cancelPoll?.();
    this.showSignIn({ busy: true });
    await this.endSession();
    const failed = await this.erase(PERSON);
    return failed.length > 0
      ? this.show({ name: 'wiped', discarded: 0, failed })
      : this.showSignIn();
  }

  /** Back from a sign-in step that opened no session (the second factor must be set up on the web first): nothing is erased, nobody was signed in. */
  backToSignIn(): Screen {
    this.challenge = null;
    return this.showSignIn();
  }

  /** The person asked to point the phone at another company: everything is wiped first; a managed phone cannot. */
  async changeHost(): Promise<Screen> {
    if (this.managed.locked) return this.screen;
    await this.endSession();
    const after = await this.wipe('host_change');
    return after.name === 'wiped' ? after : this.showSetup();
  }

  /** The keys, the whole setup and what the trail remembered (but a withdrawal still owed): a wipe only. */
  private async eraseKeys(keep: string[] = []): Promise<void> {
    const { store, vault } = this.d;
    await vault.clear();
    for (const key of Object.values(StoreKeys)) if (!keep.includes(key)) await store.remove(key);
    await wipeNotes(store);
  }

  async wipe(cause: 'revoked' | 'host_change'): Promise<Screen> {
    if (this.wiping) return this.screen;
    this.wiping = true;
    this.cancelPoll?.();
    const api = this.api;
    const host = this.host;
    this.d.platform.endAlerts();
    try {
      const outcome = await wipeDevice(cause, {
        unsynced: () => this.d.platform.unsynced(),
        refreshToken: () => this.d.vault.refreshTokenForWipe(),
        eraseDatabase: () => this.d.platform.eraseDatabase(),
        eraseFiles: () => this.d.platform.eraseFiles(),
        eraseKeys: () => this.eraseKeys(),
        confirm: (token) => (api ? api.confirmWipeAnswer(token) : Promise.resolve('offline' as const)),
        keepPendingConfirmation: async (token) => {
          if (token === null) await this.d.store.remove(StoreKeys.pendingWipe);
          else await this.d.store.set(StoreKeys.pendingWipe, JSON.stringify({ host, token }));
        },
      });
      this.host = null;
      this.api = null;
      if (outcome.failed.length > 0) {
        await this.d.store.set(StoreKeys.erasePending, JSON.stringify(outcome.failed)).catch(() => undefined);
      }
      return cause === 'revoked' || outcome.failed.length > 0
        ? this.show({ name: 'wiped', discarded: outcome.discardedUnsynced, failed: outcome.failed })
        : this.screen;
    } finally {
      this.wiping = false;
    }
  }

  /** A wipe confirmation that could not be sent before is sent at start, to the host it belongs to. */
  private async retryPendingWipe(): Promise<void> {
    const raw = await this.d.store.get(StoreKeys.pendingWipe);
    if (raw === null) return;
    try {
      const { host, token } = JSON.parse(raw) as { host: string; token: string };
      const checked = checkHost(host);
      if (!checked.ok) {
        await this.d.store.remove(StoreKeys.pendingWipe);
        return;
      }
      const api = this.detached(checked.host, null);
      await confirmPendingWipe(token, {
        confirm: (t) => api.confirmWipeAnswer(t),
        keepPendingConfirmation: async (t) => { if (t === null) await this.d.store.remove(StoreKeys.pendingWipe); },
      });
    } catch {
      await this.d.store.remove(StoreKeys.pendingWipe);
    }
  }

  /** Runs the erase steps that were not finished; answers the steps still failing. */
  private async retryErase(): Promise<string[]> {
    let names: string[];
    try {
      names = JSON.parse((await this.d.store.get(StoreKeys.erasePending)) ?? '') as string[];
    } catch {
      names = [...PERSON, 'keys'];
    }
    return this.erase(names);
  }

  /** "OK" on the wiped screen: any erase step that failed runs again first (review M3); only a complete erase goes on to setup. */
  acknowledgeWipe(): Promise<Screen> {
    return this.start();
  }
}
