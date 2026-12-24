import { randomBytes } from 'node:crypto';
import { gcmCipher } from './crypto';
import { SessionVault, VaultKeys } from './vault';
import type { SecureKeyStore } from './ports';

/** A secure store double: what is written, and every read that asked for the device prompt. */
function store() {
  const plain = new Map<string, string>();
  const guarded = new Map<string, string>();
  const prompts: string[] = [];
  let next: 'ok' | 'cancel' | 'invalidated' = 'ok';
  const s: SecureKeyStore & { plain: Map<string, string>; guarded: Map<string, string>; prompts: string[]; answer(a: typeof next): void } = {
    plain, guarded, prompts,
    answer(a) { next = a; },
    async get(key, o) {
      if (o?.auth) {
        prompts.push(key);
        if (next === 'cancel') throw new Error('User canceled the authentication');
        if (next === 'invalidated') throw new Error('KeyPermanentlyInvalidatedException: Key permanently invalidated');
        return guarded.get(key) ?? null;
      }
      return plain.get(key) ?? null;
    },
    async set(key, value, o) {
      if (o?.auth) {
        prompts.push(`set:${key}`);
        if (next !== 'ok') throw new Error('cancelled');
        guarded.set(key, value);
      } else {
        plain.set(key, value);
      }
    },
    async remove(key, o) {
      (o?.auth ? guarded : plain).delete(key);
    },
  };
  return s;
}

const random = (n: number) => new Uint8Array(randomBytes(n));
const session = (n: number) => ({ accessToken: `access-SECRET-${n}`, refreshToken: `refresh-SECRET-${n}`, sessionId: 'sid-1' });
const everything = (s: ReturnType<typeof store>) => [...s.plain.values(), ...s.guarded.values()].join('\n');

describe('Session vault (S1.65b item 9, MSEC-02, MSEC-03, MOB-23)', () => {
  it('FR-HRM-MSEC-02: the access token is never written; the refresh token only to the Keystore-backed store; a lock forgets both', async () => {
    const s = store();
    const vault = new SessionVault(s, gcmCipher(random), random, () => 'Unlock');
    await vault.write(session(1));
    expect(everything(s)).not.toContain('access-SECRET-1');
    expect(s.plain.get(VaultKeys.refresh)).toBe('refresh-SECRET-1');
    vault.lock();
    expect(await vault.read()).toBeNull();
    expect(await vault.stored()).toEqual({ present: true, mode: 'plain' });
    expect(await vault.loadPlain()).toBe(true);
    expect(await vault.read()).toEqual({ accessToken: '', refreshToken: 'refresh-SECRET-1', sessionId: 'sid-1' });
  });

  it('FR-HRM-MOB-23: with biometric unlock the refresh token is sealed under a key only the device prompt releases; rotation asks no prompt', async () => {
    const s = store();
    const vault = new SessionVault(s, gcmCipher(random), random, () => 'Unlock');
    await vault.write(session(1));
    expect(await vault.enableBiometric()).toBe(true);
    expect(s.prompts).toEqual([`set:${VaultKeys.wrappingKey}`]);
    expect(s.plain.has(VaultKeys.refresh)).toBe(false);
    expect(everything(s)).not.toContain('refresh-SECRET-1');
    await vault.write(session(2)); // a refresh rotated the token while the app is open
    expect(s.prompts).toHaveLength(1);
    expect(everything(s)).not.toContain('refresh-SECRET-2');
    vault.lock();
    expect(await vault.read()).toBeNull();
    expect(await vault.loadPlain()).toBe(false); // a biometric session never opens without the prompt
    expect(await vault.unlockWithBiometric()).toBe('unlocked');
    expect(s.prompts).toEqual([`set:${VaultKeys.wrappingKey}`, VaultKeys.wrappingKey]);
    expect((await vault.read())?.refreshToken).toBe('refresh-SECRET-2');
  });

  it('FR-HRM-MSEC-03: a copied store is useless without the key: a changed seal or another key never opens, and a cancelled prompt opens nothing', async () => {
    const s = store();
    const cipher = gcmCipher(random);
    const vault = new SessionVault(s, cipher, random, () => 'Unlock');
    await vault.write(session(1));
    await vault.enableBiometric();
    const sealed = s.plain.get(VaultKeys.sealedRefresh) ?? '';
    expect(cipher.open(random(32), sealed)).toBeNull();
    vault.lock();
    s.answer('cancel');
    expect(await vault.unlockWithBiometric()).toBe('cancelled');
    expect(await vault.read()).toBeNull();
    s.answer('invalidated');
    expect(await vault.unlockWithBiometric()).toBe('invalidated');
    s.answer('ok');
    s.plain.set(VaultKeys.sealedRefresh, sealed.slice(0, -4) + 'AAAA');
    expect(await vault.unlockWithBiometric()).toBe('invalidated');
    expect(await vault.read()).toBeNull();
  });

  it('FR-HRM-MOB-23: turning biometric unlock off deletes the wrapping key; clearing removes every entry', async () => {
    const s = store();
    const vault = new SessionVault(s, gcmCipher(random), random, () => 'Unlock');
    await vault.write(session(1));
    await vault.enableBiometric();
    await vault.disableBiometric();
    expect(s.guarded.size).toBe(0);
    expect(s.plain.get(VaultKeys.refresh)).toBe('refresh-SECRET-1');
    expect(s.plain.has(VaultKeys.sealedRefresh)).toBe(false);
    await vault.clear();
    expect(s.plain.size).toBe(0);
    expect(s.guarded.size).toBe(0);
  });

  it('FR-HRM-MSEC-02 (review L1): a refresh that ends after the lock is sealed with the in-flight key and never put back in memory', async () => {
    const s = store();
    const vault = new SessionVault(s, gcmCipher(random), random, () => 'Unlock');
    await vault.write(session(1));
    await vault.enableBiometric();
    vault.lock();
    await vault.write(session(2)); // the rotated token arrives behind the lock screen
    expect(await vault.read()).toBeNull();
    expect(everything(s)).not.toContain('refresh-SECRET-2');
    expect(await vault.unlockWithBiometric()).toBe('unlocked');
    expect((await vault.read())?.refreshToken).toBe('refresh-SECRET-2');
    // Plain mode: the rotated token is stored, the session stays closed.
    const p = store();
    const plain = new SessionVault(p, gcmCipher(random), random, () => 'Unlock');
    await plain.write(session(1));
    plain.lock();
    await plain.write(session(2));
    expect(await plain.read()).toBeNull();
    expect(p.plain.get(VaultKeys.refresh)).toBe('refresh-SECRET-2');
  });

  it('FR-HRM-MSEC-12 (review R-1802 M1): a rotated token still being written when the session is cleared does not outlive it; one that comes later is not kept', async () => {
    const s = store();
    const vault = new SessionVault(s, gcmCipher(random), random, () => 'Unlock');
    await vault.write(session(1));
    const { set } = s;
    let go = (): void => undefined;
    const slow = new Promise<void>((done) => { go = done; });
    s.set = async (key, value, o) => { await slow; return set(key, value, o); };
    const writing = vault.write(session(2));
    const clearing = vault.clear();
    const late = vault.write(session(3)); // the next person's own session, begun after the clear
    go();
    await Promise.all([writing, clearing, late]);
    expect(s.plain.get(VaultKeys.refresh)).toBe('refresh-SECRET-3');
    await vault.clear();
    expect(s.plain.size).toBe(0);
    expect(await vault.read()).toBeNull();
    s.set = async (key, value, o) => { await new Promise((done) => setImmediate(done)); return set(key, value, o); };
    const last = vault.write(session(4));
    await Promise.all([last, vault.clear()]);
    expect(everything(s)).toBe('');
    expect(await vault.read()).toBeNull();
  });
});
