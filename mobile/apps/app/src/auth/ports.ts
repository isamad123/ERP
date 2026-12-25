// The phone-side ports of sign-in and the session (slice S1.65b). The controller and the vault use only these, so the rules are unit tested without a phone;
// `platform.ts` binds them to Expo's modules and the app's own native module.
import type { Transport } from '@erp/mobile-api-client';

/** The Android Keystore-backed secure store (expo-secure-store). `auth: true` keeps a value under a key only the device's biometric prompt releases. */
export interface SecureKeyStore {
  get(key: string, options?: { auth?: boolean; prompt?: string }): Promise<string | null>;
  set(key: string, value: string, options?: { auth?: boolean; prompt?: string }): Promise<void>;
  remove(key: string, options?: { auth?: boolean }): Promise<void>;
}

/** Authenticated encryption of a short secret with a 256-bit key (AES-256-GCM, a fresh 96-bit nonce each time). */
export interface SecretCipher {
  seal(key: Uint8Array, plaintext: string): string;
  /** Null when the sealed text was changed or the key is wrong. */
  open(key: Uint8Array, sealed: string): string | null;
}

export interface PhonePlatform {
  appVersion: string;
  osVersion: string;
  model: string;
  randomBytes(count: number): Uint8Array;
  /** A biometric or device credential the Keystore can require (hardware present and enrolled). */
  biometricAvailable(): Promise<boolean>;
  managedConfig(): Record<string, string>;
  riskSignals(): Record<string, boolean>;
  setSecureWindow(enabled: boolean): Promise<boolean>;
  openUrl(url: string): Promise<void>;
  eraseDatabase(): Promise<void>;
  eraseFiles(): Promise<void>;
  /** The alerts of the person who leaves: the ones shown are taken away, and this phone's push address ends (the server may not have heard of the sign-out). Nobody waits for it. */
  endAlerts(): void;
  /** Actions captured and not yet accepted (the outbox of S1.65c); 0 until it exists. */
  unsynced(): Promise<number>;
  /** Somebody else opened a session: true when nothing unsent of the person before waits here, or the one at the phone agrees that it goes (R-1980). */
  mayErase(): Promise<boolean>;
}

export interface NetworkPorts {
  /** The one transport to the company's fixed host. */
  transportFor(host: string): Transport;
  /** The transport to the vendor's lookup host of this build, or null when the build has none (then only QR, managed configuration or a typed host). */
  lookup: Transport | null;
}
