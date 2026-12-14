// The sign-in and session controller (slice S1.65b Build items 6 to 10). It decides which screen shows; the screens only render its state and call its
// actions. Every decision the server makes stays the server's (MOB-02): this code follows the answers of sign-in, refresh, step-up and the policy, and the
// conventions of docs/runbooks/mobile-api.md. All phone parts are injected (ports.ts), so the whole flow is unit tested without a phone.
import {
  ApiClient, ApiError, InactivityLock, OfflineError, biometricOffer, checkHost, confirmPendingWipe, lookupTenantEndpoint, mayChangeHost, needsApproval,
  offlineLocked, parseSetupQr, readManagedConfig, readPolicy, approvalPollDelayMs, wipeDevice,
} from '@erp/mobile-api-client';
import type { Clock, DeviceInfo, PolicyView, SetupTarget, SignInStep } from '@erp/mobile-api-client';
import type { NetworkPorts, PhonePlatform, SecureKeyStore } from './ports';
import type { SessionVault } from './vault';

export const StoreKeys = {
  host: 'erp.endpoint.host',
  installId: 'erp.install.id',
  policy: 'erp.policy',
  lastContact: 'erp.last_contact',
  biometricAsked: 'erp.biometric.asked',
  pendingWipe: 'erp.wipe.pending',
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
  | { name: 'offline_locked' }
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
      return this.show({ name: 'sign_in', host: this.host, managedLocked: this.managed.locked });
    }
    return this.lockNow();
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
      return this.show({ name: 'sign_in', host, managedLocked: this.managed.locked });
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

  private bindApi(host: string): void {
    this.api = new ApiClient({
      transport: this.d.network.transportFor(host),
      clock: this.d.clock,
      tokens: this.d.vault,
      device: this.deviceInfo,
      sha256: async () => '',
      onWipe: () => this.wipe('revoked').then(() => undefined),
      onUpdateRequired: (min) => {
        this.show({ name: 'update', mode: 'refused', minVersion: min ?? null });
      },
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
    this.show({ name: 'sign_in', host: this.host, managedLocked: this.managed.locked, busy: true });
    try {
      await this.device();
      return await this.afterStep(await this.api.signIn(login.trim(), password));
    } catch (e) {
      return this.stepFailed(e, () => this.show({ name: 'sign_in', host: this.hostName, managedLocked: this.managed.locked, error: code(e), retryAfter: e instanceof ApiError ? e.retryAfterSeconds : undefined }));
    }
  }

  async verifyMfa(value: string, recovery = false): Promise<Screen> {
    if (!this.api || this.challenge === null || this.screen.name !== 'mfa') return this.screen;
    const methods = this.screen.methods;
    this.show({ name: 'mfa', methods, busy: true });
    try {
      await this.device();
      return await this.afterStep(await this.api.verifyMfa(this.challenge, value.trim(), { recoveryCode: recovery }));
    } catch (e) {
      return this.stepFailed(e, () => this.show({ name: 'mfa', methods, error: code(e) }));
    }
  }

  async sendEmailCode(): Promise<Screen> {
    if (!this.api || this.challenge === null || this.screen.name !== 'mfa') return this.screen;
    const methods = this.screen.methods;
    try {
      await this.api.sendEmailCode(this.challenge);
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
      return await this.afterStep(await this.api.changeRequiredPassword(this.challenge, newPassword));
    } catch (e) {
      const errors = e instanceof ApiError && Array.isArray(e.extensions.errors) ? (e.extensions.errors as string[]) : undefined;
      return this.stepFailed(e, () => this.show({ name: 'password_change', error: code(e), errors }));
    }
  }

  /** Account recovery opens the company's web page (MOB-27): the server answers the same whether or not the account exists. */
  async forgotPassword(): Promise<void> {
    if (this.host) await this.d.platform.openUrl(`https://${this.host}/forgot-password`);
  }

  /** The company's web page (MFA enrolment is done there, item 7). */
  async openWeb(): Promise<void> {
    if (this.host) await this.d.platform.openUrl(`https://${this.host}/`);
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
        return step.signedIn ? this.afterSession() : this.show({ name: 'sign_in', host: this.hostName, managedLocked: this.managed.locked, error: 'errors.auth.sign_in_failed' });
    }
  }

  /** Refusals that are not about the typed values: an old app (426) or a phone the server ended. */
  private stepFailed(e: unknown, otherwise: () => Screen): Screen {
    if (e instanceof ApiError && e.status === 426) {
      return this.show({ name: 'update', mode: 'refused', minVersion: (e.extensions.minVersion as string | undefined) ?? null });
    }
    if (e instanceof ApiError && e.code === 'errors.iam.device.wipe_required') {
      return this.screen; // the wipe is already running (onWipe)
    }
    if (e instanceof ApiError && e.code === 'errors.auth.sign_in_failed' && this.screen.name !== 'sign_in' && this.challenge !== null) {
      // A challenge that ran out or was used up: start again from the password (never says which).
      this.challenge = null;
      return this.show({ name: 'sign_in', host: this.hostName, managedLocked: this.managed.locked, error: 'errors.auth.sign_in_failed' });
    }
    return otherwise();
  }

  // ================================================================== after a session is open: policy, update, approval, biometric (items 8 to 10)
  private async afterSession(): Promise<Screen> {
    let policy: PolicyView;
    try {
      const body = (await this.client.policy()).body;
      policy = readPolicy(body);
      await this.d.store.set(StoreKeys.policy, JSON.stringify(body ?? null));
      await this.contact();
    } catch (e) {
      if (isOffline(e)) {
        const cached = await this.cachedPolicy();
        if (offlineLocked(cached, await this.lastContact(), this.d.clock.now())) {
          this.d.vault.lock();
          return this.show({ name: 'offline_locked' });
        }
        policy = cached;
      } else {
        return this.sessionFailed(e);
      }
    }
    this.lock.setMinutes(policy.inactivityLockMinutes);
    this.lock.unlocked();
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
    if (e instanceof ApiError && e.status === 426) {
      return this.show({ name: 'update', mode: 'refused', minVersion: (e.extensions.minVersion as string | undefined) ?? null });
    }
    if (e instanceof ApiError && e.code === 'errors.iam.device.wipe_required') {
      return this.screen;
    }
    if (e instanceof ApiError && (e.status === 401 || e.status === 403)) {
      // The session ended (absolute lifetime, idle, revoked by an administrator, sign-out elsewhere) or the phone is blocked or unlicensed: sign in again.
      await this.d.vault.clear();
      return this.show({ name: 'signed_out', reason: e.code });
    }
    return this.show({ name: 'signed_out', reason: code(e) });
  }

  private async contact(): Promise<void> {
    await this.d.store.set(StoreKeys.lastContact, this.d.clock.now().toISOString());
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
    return this.afterSession();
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
      const policy = readPolicy((await this.api.policy()).body);
      await this.contact();
      return needsApproval(policy) ? this.waitForApproval(attempt) : this.afterSession();
    } catch (e) {
      if (isOffline(e)) {
        this.waitForApproval(attempt);
        return this.show({ name: 'approval', attempt, error: 'errors.client.offline' });
      }
      return this.sessionFailed(e);
    }
  }

  // ================================================================== lock and unlock (item 9)
  lockNow(): Screen {
    this.d.vault.lock();
    this.lock.lock();
    return this.show({ name: 'locked', method: this.d.vault.biometric ? 'biometric' : 'password' });
  }

  interaction(): void {
    this.lock.touch();
  }

  background(): void {
    if (this.screen.name === 'ready' && this.lock.leave()) {
      this.lockNow();
    }
  }

  foreground(): void {
    if (this.screen.name === 'ready' && this.lock.shouldLock()) {
      this.lockNow();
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
      return this.show({ name: 'sign_in', host: this.hostName, managedLocked: this.managed.locked });
    }
    if (this.d.vault.biometric) {
      return this.show({ name: 'locked', method: 'biometric' });
    }
    try {
      await this.device();
      await this.api.refresh();
      await this.api.stepUp({ password });
    } catch (e) {
      this.d.vault.lock();
      if (e instanceof ApiError && e.status === 400) {
        return this.show({ name: 'locked', method, error: 'errors.auth.reauthentication_failed' });
      }
      if (isOffline(e)) {
        return this.show({ name: 'locked', method, error: 'auth.lock.offline' });
      }
      return this.sessionFailed(e);
    }
    return this.afterSession();
  }

  /** After the biometric prompt: a fresh access token from the server when it can be reached; offline the app opens on its stored data within OFF-11. */
  private async reopen(): Promise<Screen> {
    try {
      await this.device();
      await this.client.refresh();
    } catch (e) {
      if (!isOffline(e)) {
        return this.sessionFailed(e);
      }
    }
    return this.afterSession();
  }

  /** A gated function asked for a step-up (`errors.iam.step_up.required`): the person proves the password or an authenticator code again. */
  async stepUp(proof: { password?: string; code?: string }): Promise<boolean> {
    if (!this.api || this.screen.name !== 'ready') return false;
    try {
      await this.api.stepUp(proof);
      this.show({ ...this.screen, stepUpError: undefined });
      return true;
    } catch (e) {
      this.show({ ...this.screen, stepUpError: e instanceof ApiError && e.status === 400 ? 'errors.auth.reauthentication_failed' : code(e) });
      return false;
    }
  }

  // ================================================================== sign-out, host change, wipe (items 6, 10, 11)
  async signOut(): Promise<Screen> {
    this.cancelPoll?.();
    await this.api?.signOut();
    await this.d.vault.clear();
    return this.show({ name: 'sign_in', host: this.hostName, managedLocked: this.managed.locked });
  }

  /** The person asked to point the phone at another company: everything is wiped first; a managed phone cannot. */
  async changeHost(): Promise<Screen> {
    if (this.managed.locked) return this.screen;
    await this.api?.signOut();
    await this.wipe('host_change');
    return this.showSetup();
  }

  async wipe(cause: 'revoked' | 'host_change'): Promise<Screen> {
    if (this.wiping) return this.screen;
    this.wiping = true;
    this.cancelPoll?.();
    const api = this.api;
    const host = this.host;
    try {
      const outcome = await wipeDevice(cause, {
        unsynced: () => this.d.platform.unsynced(),
        refreshToken: () => this.d.vault.refreshTokenForWipe(),
        eraseDatabase: () => this.d.platform.eraseDatabase(),
        eraseFiles: () => this.d.platform.eraseFiles(),
        eraseKeys: async () => {
          await this.d.vault.clear();
          for (const key of Object.values(StoreKeys)) await this.d.store.remove(key);
        },
        confirm: (token) => (api ? api.confirmWipeAnswer(token) : Promise.resolve('offline' as const)),
        keepPendingConfirmation: async (token) => {
          if (token === null) await this.d.store.remove(StoreKeys.pendingWipe);
          else await this.d.store.set(StoreKeys.pendingWipe, JSON.stringify({ host, token }));
        },
      });
      this.host = null;
      this.api = null;
      return cause === 'revoked' ? this.show({ name: 'wiped', discarded: outcome.discardedUnsynced, failed: outcome.failed }) : this.screen;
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
      const api = new ApiClient({ transport: this.d.network.transportFor(checked.host), clock: this.d.clock, tokens: { read: async () => null, write: async () => undefined, clear: async () => undefined },
        device: { installId: '', platform: 'android', appVersion: this.d.platform.appVersion, osVersion: '', model: '' }, sha256: async () => '' });
      await confirmPendingWipe(token, {
        confirm: (t) => api.confirmWipeAnswer(t),
        keepPendingConfirmation: async (t) => { if (t === null) await this.d.store.remove(StoreKeys.pendingWipe); },
      });
    } catch {
      await this.d.store.remove(StoreKeys.pendingWipe);
    }
  }

  /** "OK" on the wiped screen: the phone starts again from setup. */
  async acknowledgeWipe(): Promise<Screen> {
    return this.start();
  }
}
