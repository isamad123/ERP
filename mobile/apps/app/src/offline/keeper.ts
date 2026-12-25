// The keeper of the encrypted database (S1.65c item 16; FR-HRM-OFF-02, OFF-11, SYN-05, slice S1.65b R-867). The database key is a random 256-bit value kept in the Android
// Keystore-backed secure store, created at the first sign-in of this phone and deleted at sign-out or wipe: deleting the key makes the file unreadable even before it is deleted.
// The key is released (read from the store) only while the policy's offline limit has not locked the data (OFF-11): a locked phone never opens the database.
import { OfflineStore, outboxStoreOf } from '@erp/mobile-api-client';
import type { SqlPort } from '@erp/mobile-api-client';
import type { SecureKeyStore } from '../auth/ports';

export const DATABASE_KEY = 'erp.db.key';

export interface EncryptedDatabase extends SqlPort {
  close(): Promise<void>;
}

export interface KeeperPorts {
  keys: SecureKeyStore;
  randomBytes(count: number): Uint8Array;
  /** Opens (or creates) the database file with the 256-bit key as 64 hex characters. Rejects when the key is wrong. */
  open(name: string, keyHex: string): Promise<EncryptedDatabase>;
  /** Deletes the database file(s) from the phone. */
  deleteFiles(): Promise<void>;
}

/** What SQLCipher says when the key does not fit the file (SQLITE_NOTADB); seen on emulators of Android 8.0 and 14, S1.76a. */
const wrongKey = (error: unknown): boolean => /not a database/i.test(error instanceof Error ? error.message : String(error));

const toHex = (bytes: Uint8Array) => Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');

export class DatabaseKeeper {
  private db: EncryptedDatabase | null = null;
  private opened: OfflineStore | null = null;
  /** The last known count of actions not yet sent, kept in memory so a wipe can warn even when the database is locked (OFF-12). */
  private lastUnsynced = 0;

  private erased: (() => void) | null = null;
  /** The close under way: a file is deleted only after it (the library refuses to delete an open database). */
  private closing: Promise<void> = Promise.resolve();

  constructor(private readonly ports: KeeperPorts, private readonly name: string) {}

  /** Told at every erase (sign-out, another person's sign-in, wipe): what the running app still remembers of the person goes with their data (R-1802). */
  onErased(listener: () => void): void {
    this.erased = listener;
  }

  get store(): OfflineStore | null {
    return this.opened;
  }

  get isOpen(): boolean {
    return this.opened !== null;
  }

  /**
   * Opens the database. `locked` (the policy's offline limit ran out) leaves it closed and the key untouched. A key that does not open the file (a restored backup, a changed
   * key) makes the keeper erase the unreadable file and start an empty one: the data was never readable, and the server has the truth. Any other failure (a full or busy phone) erases
   * nothing: the file may hold actions not yet sent (S1.76a, R-1797), so it is tried once more and then left closed for this session.
   */
  async open(locked: boolean): Promise<OfflineStore | null> {
    if (locked) {
      await this.close();
      return null;
    }
    if (this.opened) return this.opened;
    let hex = await this.ports.keys.get(DATABASE_KEY);
    if (!hex || !/^[0-9a-f]{64}$/.test(hex)) {
      hex = toHex(this.ports.randomBytes(32));
      await this.ports.keys.set(DATABASE_KEY, hex);
    }
    try {
      this.db = await this.ports.open(this.name, hex);
    } catch (error) {
      if (wrongKey(error)) await this.ports.deleteFiles();
      try {
        this.db = await this.ports.open(this.name, hex);
      } catch (again) {
        if (wrongKey(error) || wrongKey(again)) throw again;
        return null;
      }
    }
    const store = new OfflineStore(this.db);
    await store.open();
    this.opened = store;
    this.lastUnsynced = await this.countUnsynced(store);
    return store;
  }

  /** Closes the database and forgets the key from memory (the lock screen, a locked phone). The key stays in the secure store for the next unlock. */
  async close(): Promise<void> {
    this.opened = null;
    const db = this.db;
    this.db = null;
    if (db) this.closing = db.close().catch(() => undefined);
    await this.closing;
  }

  private async countUnsynced(store: OfflineStore): Promise<number> {
    return (await outboxStoreOf(store).all()).filter((i) => i.state === 'captured' || i.state === 'uploading').length;
  }

  /** Actions captured here and not yet sent: asked by the wipe and the sign-out warning. */
  async unsynced(): Promise<number> {
    if (this.opened) this.lastUnsynced = await this.countUnsynced(this.opened);
    return this.lastUnsynced;
  }

  /**
   * Whether anything not yet sent waits here, counted in the file itself: after a restart nobody has opened it, and the number in memory says 0. Asked before another person's session erases it
   * (R-1980); only the queue is counted, and the file is closed again. One that cannot be opened now may hold something.
   */
  async holdsUnsent(): Promise<boolean> {
    if (this.opened) return (await this.unsynced()) > 0;
    if (!(await this.ports.keys.get(DATABASE_KEY))) return false;
    const store = await this.open(false).catch(() => null);
    const count = store ? await this.unsynced() : 1;
    await this.close();
    return count > 0;
  }

  /** Erases the database for good: closed, key deleted, file deleted. Each step runs even if an earlier one fails; the first failure is thrown after all ran. */
  async erase(): Promise<void> {
    let failure: unknown = null;
    this.erased?.();
    for (const step of [() => this.close(), () => this.ports.keys.remove(DATABASE_KEY), () => this.ports.deleteFiles()]) {
      try {
        await step();
      } catch (e) {
        failure ??= e;
      }
    }
    this.lastUnsynced = 0;
    if (failure) throw failure;
  }
}
