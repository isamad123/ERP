// The ports of the API client layer (S1.65a, FR-HRM-API-12). Everything that touches the phone or the network is injected, so the same
// code runs in the app (fetch, secure store, system clock) and in the contract tests (a Node transport aimed at a real host).

export interface HttpRequest {
  method: 'GET' | 'POST' | 'PUT' | 'DELETE';
  /** Path and query only (`/api/kernel/mobile/policy`). The host is the transport's: it is fixed by setup and never comes from a caller (D-02, R-622). */
  path: string;
  headers: Record<string, string>;
  body?: Uint8Array | string;
}

export interface HttpResponse {
  status: number;
  /** Header names in lower case. */
  headers: Record<string, string>;
  body: Uint8Array;
}

/** Sends one request. It rejects (a plain `Error`) when the network fails: the client treats that as "offline", never as a server answer. */
export type Transport = (request: HttpRequest) => Promise<HttpResponse>;

export interface Clock {
  now(): Date;
}

export interface Pause {
  (milliseconds: number): Promise<void>;
}

/** The place the session's tokens are kept. In the app it is the Android Keystore-backed secure store (S1.65b); never plain storage. */
export interface TokenStore {
  read(): Promise<StoredSession | null>;
  write(session: StoredSession): Promise<void>;
  clear(): Promise<void>;
}

export interface StoredSession {
  accessToken: string;
  refreshToken: string;
  sessionId: string;
}

/** Small durable values that are not secrets (sync tokens, receipts waiting): the encrypted database in the app. */
export interface KeyValueStore {
  get(key: string): Promise<string | null>;
  set(key: string, value: string): Promise<void>;
  remove(key: string): Promise<void>;
}

export interface Sha256 {
  (bytes: Uint8Array): Promise<string>;
}

/** The registration body of a phone (`device` of the sign-in, S1.61a). `installId` is random, made at install, never a hardware id. */
export interface DeviceInfo {
  installId: string;
  platform: 'android';
  appVersion: string;
  osVersion: string;
  model: string;
  /** Booleans from the standard platform checks (root, emulator, mock-location app, debugger); the server decides. */
  riskSignals?: Record<string, boolean>;
}

export interface ClientEnvironment {
  transport: Transport;
  clock: Clock;
  tokens: TokenStore;
  device: DeviceInfo;
  sha256: Sha256;
  pause?: Pause;
  /** Called when the server says the phone must erase the customer's data (`errors.iam.device.wipe_required`). */
  onWipe?: () => void | Promise<void>;
  /** Called with the lowest allowed version when the server answers 426. */
  onUpdateRequired?: (minVersion: string | undefined) => void;
}
