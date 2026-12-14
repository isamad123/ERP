import { backgroundProbe, cameraProbe, databaseProbe, secureStoreProbe } from './probes';
import type { ProbeDatabase } from './probes';

const KEY = 'a'.repeat(64);
const OTHER = 'b'.repeat(64);

/** An in-memory model of an encrypted database file: it answers only to the key it was created with. */
function fakeEngine(encrypting: boolean) {
  const file: { key: string | null; note: string | null } = { key: null, note: null };
  const open = async (): Promise<ProbeDatabase> => {
    let keyed: string | null = null;
    return {
      async execAsync(sql: string) {
        const key = /x'([0-9a-f]+)'/.exec(sql)?.[1];
        if (sql.startsWith('PRAGMA key') && key) { keyed = key; return; }
        if (encrypting && file.key !== null && keyed !== file.key) throw new Error('file is not a database');
        if (sql.includes('insert')) { file.key = keyed; file.note = 'spike'; }
      },
      async getFirstAsync(sql: string) {
        if (encrypting && file.key !== null && keyed !== file.key) throw new Error('file is not a database');
        return (sql.includes('probe') ? { note: file.note } : { n: 1 }) as never;
      },
      async closeAsync() { /* nothing to release */ },
    };
  };
  return open;
}

describe('stack spike probes (S1.65a item 1)', () => {
  it('FR-HRM-OFF-02: an encrypted database answers to its key and refuses a wrong one', async () => {
    expect(await databaseProbe(fakeEngine(true), 'p.db', KEY, OTHER)).toEqual({ ok: true });
  });

  it('FR-HRM-OFF-02: an engine that reads the file without the key fails the probe', async () => {
    expect(await databaseProbe(fakeEngine(false), 'p.db', KEY, OTHER)).toEqual({ ok: false, reason: 'readable_without_key' });
  });

  it('FR-HRM-OFF-02: a key that is not 256-bit hex, or a wrong key equal to the key, is refused before anything is opened', async () => {
    const open = jest.fn();
    expect(await databaseProbe(open, 'p.db', 'short', OTHER)).toEqual({ ok: false, reason: 'bad_key' });
    expect(await databaseProbe(open, 'p.db', KEY, KEY)).toEqual({ ok: false, reason: 'bad_key' });
    expect(open).not.toHaveBeenCalled();
  });

  it('FR-HRM-MSEC-02: the secure store keeps a value and forgets it on delete', async () => {
    const map = new Map<string, string>();
    const store = {
      setItemAsync: async (k: string, v: string) => void map.set(k, v),
      getItemAsync: async (k: string) => map.get(k) ?? null,
      deleteItemAsync: async (k: string) => void map.delete(k),
    };
    expect(await secureStoreProbe(store, 'value')).toEqual({ ok: true });
    expect(map.size).toBe(0);
  });

  it('FR-HRM-MOB-04: camera permission denied is reported, granted passes', async () => {
    expect(await cameraProbe({ requestPermissionAsync: async () => ({ granted: false }) })).toEqual({ ok: false, reason: 'denied' });
    expect(await cameraProbe({ requestPermissionAsync: async () => ({ granted: true }) })).toEqual({ ok: true });
  });

  it('FR-HRM-OFF-10: background work registers only where the system allows it', async () => {
    const registered: string[] = [];
    const base = { available: 2, registerTaskAsync: async (n: string) => void registered.push(n) };
    expect(await backgroundProbe({ ...base, getStatusAsync: async () => 1 }, 'sync')).toEqual({ ok: false, reason: 'restricted' });
    expect(await backgroundProbe({ ...base, getStatusAsync: async () => 2 }, 'sync')).toEqual({ ok: true });
    expect(registered).toEqual(['sync']);
  });
});
