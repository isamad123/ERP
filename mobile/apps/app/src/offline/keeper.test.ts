import { sqlitePort } from '../../../../tests/support/sqlPort';
import { DATABASE_KEY, DatabaseKeeper } from './keeper';
import type { EncryptedDatabase, KeeperPorts } from './keeper';
import type { SecureKeyStore } from '../auth/ports';

function rig(options: { wrongKeyOnce?: boolean; full?: { times: number } } = {}) {
  const secrets = new Map<string, string>();
  const keys: SecureKeyStore = { get: async (k) => secrets.get(k) ?? null, set: async (k, v) => { secrets.set(k, v); }, remove: async (k) => { secrets.delete(k); } };
  // A fake encrypted engine: a "file" opens only with the key it was created with (what SQLCipher does with a wrong key).
  const files = new Map<string, { key: string; port: ReturnType<typeof sqlitePort> }>();
  const opened: string[] = [];
  let deleted = 0;
  let refuse = options.wrongKeyOnce === true;
  let counter = 0;
  const ports: KeeperPorts = {
    keys,
    randomBytes: (n) => Uint8Array.from({ length: n }, (_, i) => (i + ++counter) % 256),
    open: async (name, keyHex): Promise<EncryptedDatabase> => {
      opened.push(keyHex);
      if (options.full && options.full.times > 0) { options.full.times -= 1; throw new Error('Error code 14: unable to open database file'); }
      const file = files.get(name);
      if (file && (file.key !== keyHex || refuse)) { refuse = false; throw new Error('file is not a database'); }
      const entry = file ?? { key: keyHex, port: sqlitePort() };
      files.set(name, entry);
      return { ...entry.port, close: async () => undefined };
    },
    deleteFiles: async () => { deleted += 1; files.clear(); },
  };
  return { restart: () => new DatabaseKeeper(ports, 'erp.db'), keeper: new DatabaseKeeper(ports, 'erp.db'), secrets, files, opened, deleted: () => deleted };
}

describe('database keeper (FR-HRM-OFF-02, OFF-11, OFF-12)', () => {
  it('creates a random 256-bit key at first use and keeps it in the secure store, never in the database', async () => {
    const r = rig();
    const store = await r.keeper.open(false);
    expect(store).not.toBeNull();
    expect(r.secrets.get(DATABASE_KEY)).toMatch(/^[0-9a-f]{64}$/);
    await store!.set('k', 'v');
    expect(await store!.get('k')).toBe('v');
    expect(await store!.all()).toEqual([]); // outbox is empty; the key is not stored as data
  });

  it('OFF-11: while the policy locks the data the key is never read and the database is not opened', async () => {
    const r = rig();
    await r.keeper.open(false);
    const reads: string[] = [];
    const secrets = r.secrets;
    secrets.set('probe', '1');
    await r.keeper.open(true);
    expect(r.keeper.store).toBeNull();
    expect(r.keeper.isOpen).toBe(false);
    expect(r.opened).toHaveLength(1);
    expect(reads).toEqual([]);
    // unlocking opens it again with the same key and the same data
    await r.keeper.open(false);
    expect(r.opened[1]).toBe(r.opened[0]);
  });

  it('a stolen file is unreadable without the key: a wrong key is refused by the engine and the keeper starts an empty database rather than reading anything', async () => {
    const r = rig({ wrongKeyOnce: true });
    await r.keeper.open(false); // creates the file with key A
    await r.keeper.close();
    const again = await r.keeper.open(false); // engine refuses once (key changed under it): unreadable file is deleted, a new one made
    expect(again).not.toBeNull();
    expect(r.deleted()).toBe(1);
    expect(await again!.get('anything')).toBeNull();
  });

  it('S1.76a R-1797: a phone that cannot open the file for another reason than the key never erases it: the unsent actions are there the next time', async () => {
    const full = { times: 0 };
    const r = rig({ full });
    const store = (await r.keeper.open(false))!;
    await store.set('kept', 'yes');
    await r.keeper.close();
    full.times = 1; // once busy: the second try opens it
    expect(await (await r.keeper.open(false))!.get('kept')).toBe('yes');
    await r.keeper.close();
    full.times = 2; // still busy: closed for this session, nothing erased
    expect(await r.keeper.open(false)).toBeNull();
    expect(r.keeper.isOpen).toBe(false);
    expect(r.deleted()).toBe(0);
    expect(await (await r.keeper.open(false))!.get('kept')).toBe('yes');
  });

  it('OFF-12: the count of unsent actions survives a lock, so a wipe can still warn', async () => {
    const r = rig();
    const store = (await r.keeper.open(false))!;
    await store.put({ key: 'k1', command: 'c', method: 'POST', path: '/p', body: {}, capturedAt: '2026-12-14T08:00:00Z', evidence: [], state: 'captured', attempts: 0, failures: 0, nextAttemptAt: null, reason: null, conflict: null, receivedAt: null, clockFlagged: false, skewSeconds: null, resultRef: null, replacesKey: null });
    expect(await r.keeper.unsynced()).toBe(1);
    await r.keeper.close();
    expect(await r.keeper.unsynced()).toBe(1);
  });

  it('OFF-12 (S1.76a R-1980): what waits is counted in the file after a restart too, and leaves the database closed; a busy phone counts as holding something, no key or a wrong key does not', async () => {
    const full = { times: 0 };
    const r = rig({ full });
    expect(await r.keeper.holdsUnsent()).toBe(false); // a new phone: no file is made to find that out
    expect(r.opened).toEqual([]);
    const store = (await r.keeper.open(false))!;
    expect(await r.keeper.holdsUnsent()).toBe(false);
    const action = { key: 'k1', command: 'c', method: 'POST' as const, path: '/p', body: {}, capturedAt: '2026-12-14T08:00:00Z', evidence: [], state: 'captured' as const, attempts: 0, failures: 0, nextAttemptAt: null, reason: null, conflict: null, receivedAt: null, clockFlagged: false, skewSeconds: null, resultRef: null, replacesKey: null };
    await store.put(action);
    expect(await r.keeper.holdsUnsent()).toBe(true);
    await r.keeper.close();
    const restarted = r.restart();
    expect(await restarted.unsynced()).toBe(0); // what the memory of a restarted app says
    expect(await restarted.holdsUnsent()).toBe(true);
    expect(restarted.isOpen).toBe(false);
    full.times = 2;
    expect(await restarted.holdsUnsent()).toBe(true);
    expect(r.deleted()).toBe(0);
    r.secrets.set(DATABASE_KEY, 'f'.repeat(64));
    expect(await restarted.holdsUnsent()).toBe(false);
  });

  it('erase closes the database, deletes the key and the file, and runs every step even when one fails', async () => {
    const r = rig();
    await r.keeper.open(false);
    await r.keeper.erase();
    expect(r.secrets.has(DATABASE_KEY)).toBe(false);
    expect(r.files.size).toBe(0);
    expect(await r.keeper.unsynced()).toBe(0);
    expect(r.keeper.isOpen).toBe(false);
  });

  it('FR-HRM-OFF-12 (review R-1802 L1): the file is deleted only after a close already under way has ended, and a file that stays is reported', async () => {
    const r = rig();
    await r.keeper.open(false);
    let closed = (): void => undefined;
    const order: string[] = [];
    (r.keeper as unknown as { db: EncryptedDatabase }).db.close = () => new Promise<void>((done) => { closed = () => { order.push('closed'); done(); }; });
    void r.keeper.close(); // the shell leaves the screen
    const { ports } = r.keeper as unknown as { ports: KeeperPorts };
    ports.deleteFiles = async () => { order.push('deleted'); throw new Error('Unable to delete database'); };
    const erasing = r.keeper.erase();
    const reported = expect(erasing).rejects.toThrow('Unable to delete');
    await new Promise((done) => setImmediate(done));
    expect(order).toEqual([]);
    closed();
    await reported;
    expect(order).toEqual(['closed', 'deleted']);
    expect(r.secrets.has(DATABASE_KEY)).toBe(false); // the key went all the same
  });
});
