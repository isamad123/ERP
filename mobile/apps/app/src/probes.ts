// The four capability probes of the stack spike (S1.65a item 1, MD-01): an encrypted local database, secure storage, camera capture and background
// sync. Each probe takes its platform dependency as a parameter, so the logic is unit tested here and the same code runs on a phone (ADR-mobile-stack).
// A probe answers `ok` or says why not; nothing here stores a business value.

export interface ProbeResult {
  ok: boolean;
  /** Machine-readable reason when not ok; shown through the message catalogue, never as raw text. */
  reason?: string;
}

/** The slice of expo-sqlite the probe uses. */
export interface ProbeDatabase {
  execAsync(sql: string): Promise<void>;
  getFirstAsync<T>(sql: string): Promise<T | null>;
  closeAsync(): Promise<void>;
}

export type OpenDatabase = (name: string) => Promise<ProbeDatabase>;

const rawKey = (hex: string) => `PRAGMA key = "x'${hex}'"`;
const HEX_KEY = /^[0-9a-f]{64}$/;

/**
 * Writes a value into an encrypted database opened with a 256-bit key, reads it back, then opens the same file with a WRONG key and requires the open
 * to be refused (OFF-02: "a stolen database file is unreadable without the key"). A database engine without encryption would read the file and fail
 * this probe.
 */
export async function databaseProbe(open: OpenDatabase, name: string, key: string, wrongKey: string): Promise<ProbeResult> {
  if (!HEX_KEY.test(key) || !HEX_KEY.test(wrongKey) || key === wrongKey) {
    return { ok: false, reason: 'bad_key' };
  }
  const db = await open(name);
  try {
    await db.execAsync(rawKey(key));
    await db.execAsync('create table if not exists probe (id integer primary key, note text); delete from probe; insert into probe (id, note) values (1, \'spike\')');
    const back = await db.getFirstAsync<{ note: string }>('select note from probe where id = 1');
    if (back?.note !== 'spike') {
      return { ok: false, reason: 'no_read_back' };
    }
  } finally {
    await db.closeAsync();
  }
  const intruder = await open(name);
  try {
    await intruder.execAsync(rawKey(wrongKey));
    await intruder.getFirstAsync('select count(*) as n from sqlite_master');
    return { ok: false, reason: 'readable_without_key' };
  } catch {
    return { ok: true };
  } finally {
    await intruder.closeAsync().catch(() => undefined);
  }
}

export interface ProbeSecureStore {
  setItemAsync(key: string, value: string): Promise<void>;
  getItemAsync(key: string): Promise<string | null>;
  deleteItemAsync(key: string): Promise<void>;
}

export async function secureStoreProbe(store: ProbeSecureStore, value: string): Promise<ProbeResult> {
  const key = 'spike.secure';
  await store.setItemAsync(key, value);
  const back = await store.getItemAsync(key);
  await store.deleteItemAsync(key);
  const gone = await store.getItemAsync(key);
  return back === value && gone === null ? { ok: true } : { ok: false, reason: back === value ? 'not_deleted' : 'no_read_back' };
}

export interface ProbeCamera {
  requestPermissionAsync(): Promise<{ granted: boolean }>;
}

export async function cameraProbe(camera: ProbeCamera): Promise<ProbeResult> {
  const answer = await camera.requestPermissionAsync();
  return answer.granted ? { ok: true } : { ok: false, reason: 'denied' };
}

export interface ProbeBackground {
  registerTaskAsync(name: string, options: { minimumInterval: number }): Promise<void>;
  getStatusAsync(): Promise<number>;
  /** The numeric value the platform uses for "available". */
  available: number;
}

export async function backgroundProbe(background: ProbeBackground, taskName: string): Promise<ProbeResult> {
  if ((await background.getStatusAsync()) !== background.available) {
    return { ok: false, reason: 'restricted' };
  }
  await background.registerTaskAsync(taskName, { minimumInterval: 15 });
  return { ok: true };
}
