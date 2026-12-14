import type { Clock } from './types.ts';

// The app lock (slice S1.65b Build item 9; MOB-23, MOB-26). The server owns the session (idle and absolute lifetime, revoke): these rules only decide when
// the app hides itself behind its lock screen and how it may open again. Biometric unlock opens an already-authenticated session and nothing else (MOB-23):
// the refresh token is kept under a Keystore key that the device's own prompt releases, so the prompt is the proof; no template is read, stored or sent.

export type UnlockMethod = 'biometric' | 'password';

/** How the person may open a locked app: the device prompt when biometric unlock is on, else the password checked by the server (step-up). */
export function unlockMethod(rule: 'off' | 'optional' | 'required', enrolled: boolean, chosen: boolean): UnlockMethod {
  if (rule === 'off' || !enrolled) {
    return 'password';
  }
  return rule === 'required' || chosen ? 'biometric' : 'password';
}

/**
 * Whether the person must turn biometric unlock on before going on (`required` by the policy and the phone can do it), may be offered it (`optional`),
 * or it is not for this phone (`off`, or no biometric or screen lock set up: then the password unlocks, and the screen says why).
 */
export function biometricOffer(rule: 'off' | 'optional' | 'required', available: boolean): 'require' | 'offer' | 'none' {
  if (rule === 'off' || !available) {
    return 'none';
  }
  return rule === 'required' ? 'require' : 'offer';
}

/**
 * The inactivity lock. `touch` on every interaction; `leave` when the app goes to the background; `shouldLock` when it comes back or on a timer. The time
 * is the injected clock, and a clock moved backwards counts as "now" (a person cannot keep the app open by setting the phone's time back).
 */
export class InactivityLock {
  private lastActive: number;
  private locked = false;

  constructor(private readonly clock: Clock, private minutes: number) {
    this.lastActive = clock.now().getTime();
  }

  /** The policy's minutes (0 = lock as soon as the app leaves the screen). */
  setMinutes(minutes: number): void {
    this.minutes = Math.max(0, minutes);
  }

  touch(): void {
    if (!this.locked) {
      this.lastActive = this.clock.now().getTime();
    }
  }

  get isLocked(): boolean {
    return this.locked;
  }

  /** The app left the screen: with 0 minutes it locks at once. */
  leave(): boolean {
    if (this.minutes === 0) {
      this.locked = true;
    }
    return this.locked;
  }

  shouldLock(): boolean {
    if (this.locked) {
      return true;
    }
    const now = this.clock.now().getTime();
    if (now < this.lastActive || now - this.lastActive >= this.minutes * 60_000) {
      this.locked = true;
    }
    return this.locked;
  }

  lock(): void {
    this.locked = true;
  }

  /** Called only after the device prompt released the refresh token or the server accepted the password. */
  unlocked(): void {
    this.locked = false;
    this.lastActive = this.clock.now().getTime();
  }
}
