// The binding of the offline store to the encrypted SQLite of the phone (expo-sqlite with SQLCipher, ADR-mobile-stack). The key is applied with `PRAGMA key` before anything else;
// a wrong key makes the first read fail ("file is not a database"), which the keeper turns into a fresh database. Statements are run one at a time through a queue so a
// transaction on this connection never takes in another caller's statement.
import * as SQLite from 'expo-sqlite';
import type { SqlPort } from '@erp/mobile-api-client';
import type { EncryptedDatabase } from './keeper';

type Param = string | number | null;

export async function openEncrypted(name: string, keyHex: string): Promise<EncryptedDatabase> {
  if (!/^[0-9a-f]{64}$/.test(keyHex)) throw new Error('errors.client.database_key');
  const db = await SQLite.openDatabaseAsync(name);
  try {
    await db.execAsync(`PRAGMA key = "x'${keyHex}'"`);
    await db.getFirstAsync('select count(*) as n from sqlite_master'); // fails here, not later, when the key is wrong
    await db.execAsync('PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL');
  } catch (error) {
    await db.closeAsync().catch(() => undefined);
    throw error;
  }
  let tail: Promise<unknown> = Promise.resolve();
  const queued = <T,>(work: () => Promise<T>): Promise<T> => {
    const next = tail.then(work, work);
    tail = next.catch(() => undefined);
    return next;
  };
  const direct: SqlPort = {
    run: async (sql, params = []) => {
      await db.runAsync(sql, params as Param[]);
    },
    all: async <T,>(sql: string, params: ReadonlyArray<Param> = []) => (await db.getAllAsync(sql, params as Param[])) as T[],
    transaction: () => {
      throw new Error('a transaction cannot start inside a transaction');
    },
  };
  return {
    run: (sql, params) => queued(() => direct.run(sql, params)),
    all: <T,>(sql: string, params?: ReadonlyArray<Param>) => queued(() => direct.all<T>(sql, params)),
    transaction: <T,>(steps: (tx: SqlPort) => Promise<T>) =>
      queued(async () => {
        await db.execAsync('begin immediate');
        try {
          const result = await steps(direct);
          await db.execAsync('commit');
          return result;
        } catch (error) {
          await db.execAsync('rollback').catch(() => undefined);
          throw error;
        }
      }),
    close: () => queued(() => db.closeAsync()),
  };
}

/** Deletes a database file. Only "there is none" is fine: a file that stays (still open, not removable) is reported, so nobody is let in next to it (review R-1802 L1). */
export function dropDatabase(name: string): Promise<void> {
  return SQLite.deleteDatabaseAsync(name).catch((error: unknown) => {
    if (!/not found/.test(String(error))) throw error;
  });
}
