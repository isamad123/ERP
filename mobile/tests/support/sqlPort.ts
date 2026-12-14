// An in-memory SQLite as the `SqlPort` of the client layer's tests (no encryption: the encrypted engine is proved on the device, ADR-mobile-stack).
import { DatabaseSync } from 'node:sqlite';
import type { SqlPort } from '../../packages/api-client/src/index.ts';

export function sqlitePort(): SqlPort {
  const db = new DatabaseSync(':memory:');
  const port: SqlPort = {
    run: async (sql, params = []) => { db.prepare(sql).run(...params); },
    all: async <T,>(sql: string, params: ReadonlyArray<string | number | null> = []) => db.prepare(sql).all(...params) as T[],
    transaction: async (steps) => {
      db.exec('begin');
      try { const r = await steps(port); db.exec('commit'); return r; } catch (e) { db.exec('rollback'); throw e; }
    },
  };
  return port;
}
