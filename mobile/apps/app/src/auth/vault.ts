// The session vault (slice S1.65b Build item 9; MSEC-02, MSEC-03, MOB-23, MOB-26). It is the client layer's `TokenStore`.
//
// - The access token lives in memory only; it is never written to storage (a fresh one comes from the refresh at start or unlock).
// - The refresh token is written to the Android Keystore-backed secure store. With biometric unlock on, it is first sealed (AES-256-GCM) with a random
//   256-bit wrapping key, and that key is kept in the secure store under a Keystore key that requires the device's biometric prompt: the prompt releases
//   the wrapping key, the wrapping key opens the refresh token. A rotated refresh token is sealed again with the key held in memory while the app is open,
//   so the person is asked only when the app unlocks, not at every rotation. No biometric template is read, stored or sent; only the operating system sees it.
// - Locking drops everything from memory. Nothing of the session is ever logged.
import type { StoredSession, TokenStore } from '@erp/mobile-api-client';
import type { SecretCipher, SecureKeyStore } from './ports';

export const VaultKeys = {
  refresh: 'erp.session.refresh',
  sealedRefresh: 'erp.session.refresh.sealed',
  wrappingKey: 'erp.session.wrap',
  sessionId: 'erp.session.id',
  mode: 'erp.session.mode',
} as const;

export type VaultMode = 'plain' | 'biometric';
export type UnlockResult = 'unlocked' | 'cancelled' | 'invalidated' | 'none';

const toHex = (bytes: Uint8Array) => Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
const fromHex = (hex: string) => {
  if (!/^[0-9a-f]{64}$/.test(hex)) {
    return null;
  }
  const out = new Uint8Array(32);
  for (let i = 0; i < 32; i++) {
    out[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16);
  }
  return out;
};

export class SessionVault implements TokenStore {
  private session: StoredSession | null = null;
  private wrappingKey: Uint8Array | null = null;
  private mode: VaultMode = 'plain';
  /** After a lock, the wrapping key that seals a refresh still in flight (dropped at the next unlock or clear). */
  private pendingKey: Uint8Array | null = null;
  private lockedOnce = false;
  /**
   * Which session this is: it goes up when a session is cleared, never at a lock. Work that began under an earlier number belongs to somebody whose session is over: its late
   * answer is not kept (review R-1802 M1).
   */
  epoch = 0;
  /** Writes and clears run one after the other, so a rotated token still being written can never outlive the clear that follows it. */
  private tail: Promise<void> = Promise.resolve();

  constructor(
    private readonly store: SecureKeyStore,
    private readonly cipher: SecretCipher,
    private readonly randomBytes: (count: number) => Uint8Array,
    private readonly prompt: () => string,
  ) {}

  // ------------------------------------------------------------------ TokenStore (what the client layer sees)
  read(): Promise<StoredSession | null> {
    return Promise.resolve(this.session);
  }

  private next(work: () => Promise<void>): Promise<void> {
    const done = this.tail.then(work);
    this.tail = done.catch(() => undefined);
    return done;
  }

  write(session: StoredSession): Promise<void> {
    const { epoch } = this;
    return this.next(() => this.keep(session, epoch));
  }

  private async keep(session: StoredSession, epoch: number): Promise<void> {
    // A refresh that ends after the app locked (review L1): with biometric unlock the wrapping key is gone, so the rotated token is sealed with the key
    // kept for in-flight refreshes; the session is never put back in memory behind the lock screen.
    if (this.mode === 'biometric' && this.wrappingKey === null && this.pendingKey !== null) {
      await this.store.set(VaultKeys.sessionId, session.sessionId);
      await this.store.set(VaultKeys.sealedRefresh, this.cipher.seal(this.pendingKey, session.refreshToken));
      this.pendingKey = null; // one rotation only
      return;
    }
    const locked = this.session === null && this.mode === 'plain' && this.lockedOnce;
    await this.persist(session);
    if (!locked && epoch === this.epoch) {
      this.session = session;
    }
  }

  clear(): Promise<void> {
    this.epoch += 1;
    this.session = null;
    this.wrappingKey = null;
    this.pendingKey = null;
    this.lockedOnce = false;
    this.mode = 'plain';
    return this.next(async () => {
      // The mode goes first (review R-1802 L5): an app closed half-way must not come back in biometric mode without its key.
      for (const key of [VaultKeys.mode, VaultKeys.refresh, VaultKeys.sealedRefresh, VaultKeys.sessionId]) {
        await this.store.remove(key);
      }
      await this.store.remove(VaultKeys.wrappingKey, { auth: true });
    });
  }

  // ------------------------------------------------------------------ the app's use
  get biometric(): boolean {
    return this.mode === 'biometric';
  }

  get isOpen(): boolean {
    return this.session !== null;
  }

  /** At start: is there a session on this phone, and how is it opened. */
  async stored(): Promise<{ present: boolean; mode: VaultMode }> {
    this.mode = (await this.store.get(VaultKeys.mode)) === 'biometric' ? 'biometric' : 'plain';
    const key = this.mode === 'biometric' ? VaultKeys.sealedRefresh : VaultKeys.refresh;
    return { present: (await this.store.get(key)) !== null, mode: this.mode };
  }

  /**
   * Loads a plain session (biometric unlock off) into memory so the app can ask the server to check the password (step-up) or refresh. The app stays
   * locked until the server accepts: loading is not unlocking.
   */
  async loadPlain(): Promise<boolean> {
    if (this.mode !== 'plain') {
      return false;
    }
    const refresh = await this.store.get(VaultKeys.refresh);
    if (refresh === null) {
      return false;
    }
    this.session = { accessToken: '', refreshToken: refresh, sessionId: (await this.store.get(VaultKeys.sessionId)) ?? '' };
    this.lockedOnce = false;
    return true;
  }

  /** Opens a biometric session: the device prompt releases the wrapping key (MOB-23). A key the system invalidated (new fingerprints enrolled) ends it. */
  async unlockWithBiometric(): Promise<UnlockResult> {
    if (this.mode !== 'biometric') {
      return 'none';
    }
    const sealed = await this.store.get(VaultKeys.sealedRefresh);
    if (sealed === null) {
      return 'none';
    }
    let hex: string | null;
    try {
      hex = await this.store.get(VaultKeys.wrappingKey, { auth: true, prompt: this.prompt() });
    } catch (error) {
      return /invalidat|permanently/i.test(error instanceof Error ? error.message : '') ? 'invalidated' : 'cancelled';
    }
    const key = hex === null ? null : fromHex(hex);
    const refresh = key === null ? null : this.cipher.open(key, sealed);
    if (key === null || refresh === null) {
      return 'invalidated';
    }
    this.wrappingKey = key;
    this.pendingKey = null;
    this.lockedOnce = false;
    this.session = { accessToken: '', refreshToken: refresh, sessionId: (await this.store.get(VaultKeys.sessionId)) ?? '' };
    return 'unlocked';
  }

  /** Drops the session and the wrapping key from memory (the inactivity lock, the app leaving the screen). Storage is untouched. */
  lock(): void {
    this.pendingKey = this.wrappingKey;
    this.session = null;
    this.wrappingKey = null;
    this.lockedOnce = true;
  }

  /** Forgets the key kept for a refresh in flight at the lock (the controller calls it shortly after locking). */
  dropPending(): void {
    this.pendingKey = null;
  }

  /** Turns biometric unlock on for the open session (one device prompt, when the Keystore key is made and used). */
  async enableBiometric(): Promise<boolean> {
    if (this.session === null) {
      return false;
    }
    const key = this.randomBytes(32);
    try {
      await this.store.set(VaultKeys.wrappingKey, toHex(key), { auth: true, prompt: this.prompt() });
    } catch {
      return false; // cancelled or not available: stays as it was
    }
    this.wrappingKey = key;
    this.mode = 'biometric';
    await this.store.set(VaultKeys.mode, 'biometric');
    await this.persist(this.session);
    await this.store.remove(VaultKeys.refresh);
    return true;
  }

  /** Turns biometric unlock off: the refresh token goes back to the Keystore-backed store alone and the wrapping key is deleted. */
  async disableBiometric(): Promise<void> {
    this.mode = 'plain';
    this.wrappingKey = null;
    await this.store.set(VaultKeys.mode, 'plain');
    if (this.session !== null) {
      await this.persist(this.session);
    }
    await this.store.remove(VaultKeys.sealedRefresh);
    await this.store.remove(VaultKeys.wrappingKey, { auth: true });
  }

  /** The refresh token for the wipe confirmation, read without a prompt only when it is in memory or stored plain. */
  async refreshTokenForWipe(): Promise<string | null> {
    return this.session?.refreshToken ?? (this.mode === 'plain' ? await this.store.get(VaultKeys.refresh) : null);
  }

  private async persist(session: StoredSession): Promise<void> {
    await this.store.set(VaultKeys.sessionId, session.sessionId);
    if (this.mode === 'biometric') {
      if (this.wrappingKey === null) {
        throw new Error('vault locked'); // never written in the clear while biometric unlock is on
      }
      await this.store.set(VaultKeys.sealedRefresh, this.cipher.seal(this.wrappingKey, session.refreshToken));
    } else {
      await this.store.set(VaultKeys.refresh, session.refreshToken);
    }
  }
}
