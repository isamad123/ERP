import type { OutboxItem, OutboxStore } from './outbox.ts';
import type { SyncRow, SyncSink } from './sync.ts';
import type { KeyValueStore } from './types.ts';

/** One SQL statement runner: the encrypted database in the app (SQLCipher through expo-sqlite), an in-memory SQLite in the tests. */
export interface SqlPort {
  run(sql: string, params?: ReadonlyArray<string | number | null>): Promise<void>;
  all<T>(sql: string, params?: ReadonlyArray<string | number | null>): Promise<T[]>;
  /** Runs the steps as one unit: all or none. The steps use the port they are given (`tx`), never the outer one, so statements of other callers cannot join the unit. */
  transaction<T>(steps: (tx: SqlPort) => Promise<T>): Promise<T>;
}

/** An entity the server offers (`GET /api/sync/entities`). */
export interface SyncEntityInfo {
  entity: string;
  conflict: string;
  allowed: boolean;
  pageSize: number;
}

/**
 * The table name of an entity. It is derived from the manifest's entity code and checked, never taken from anywhere else, because it goes into SQL text:
 * only lower-case letters, digits, dots and underscores are accepted.
 */
export function tableOf(entity: string): string {
  if (!/^[a-z][a-z0-9_.]{0,79}$/.test(entity)) {
    throw new Error(`errors.client.entity_name_invalid`);
  }
  return `e_${entity.replace(/\./g, '__')}`;
}

/**
 * The offline store (S1.65c item 16; FR-HRM-OFF-01, OFF-02, OFF-07, FR-KRN-SYN-05). Tables are made from the server's sync manifest: one per allowed entity, holding the
 * row id, its change time and the row as the server sent it (hidden and masked fields were never sent). The app writes no entity table by hand. The database itself is
 * encrypted by the SqlPort (SQLCipher, key in the Keystore); this class never sees a key.
 */
export class OfflineStore implements SyncSink, KeyValueStore {
  constructor(private readonly db: SqlPort) {}

  async open(): Promise<void> {
    await this.db.run('create table if not exists kv (k text primary key, v text not null)');
    await this.db.run('create table if not exists outbox (k text primary key, captured_at text not null, state text not null, item text not null)');
    await this.db.run('create table if not exists entities (entity text primary key, conflict text not null, page_size integer not null)');
  }

  /**
   * Makes the tables of the entities the person may hold and drops the local copy of any entity they no longer may (data limited to what the user may hold).
   * An entity the server says is not allowed gets no table.
   */
  async ensureEntities(entities: readonly SyncEntityInfo[]): Promise<{ created: string[]; dropped: string[] }> {
    const wanted = entities.filter((e) => e.allowed);
    const have = await this.db.all<{ entity: string }>('select entity from entities');
    const created: string[] = [];
    const dropped: string[] = [];
    await this.db.transaction(async (tx) => {
      for (const e of wanted) {
        const table = tableOf(e.entity);
        await tx.run(`create table if not exists ${table} (id text primary key, changed_at text not null, data text not null)`);
        if (!have.some((h) => h.entity === e.entity)) created.push(e.entity);
        await tx.run('insert into entities (entity, conflict, page_size) values (?, ?, ?) on conflict (entity) do update set conflict = excluded.conflict, page_size = excluded.page_size', [e.entity, e.conflict, e.pageSize]);
      }
      for (const h of have) {
        if (!wanted.some((e) => e.entity === h.entity)) {
          await tx.run(`drop table if exists ${tableOf(h.entity)}`);
          await tx.run('delete from entities where entity = ?', [h.entity]);
          await tx.run('delete from kv where k = ?', [`sync.token.${h.entity}`]);
          dropped.push(h.entity);
        }
      }
    });
    return { created, dropped };
  }

  async entityList(): Promise<string[]> {
    return (await this.db.all<{ entity: string }>('select entity from entities order by entity')).map((r) => r.entity);
  }

  /** The conflict rule the manifest declares for an entity (for the plain-language conflict message). */
  async conflictRule(entity: string): Promise<string | null> {
    return (await this.db.all<{ conflict: string }>('select conflict from entities where entity = ?', [entity]))[0]?.conflict ?? null;
  }

  // ---- SyncSink
  async reset(entity: string): Promise<void> {
    await this.db.run(`delete from ${tableOf(entity)}`);
  }

  async apply(entity: string, rows: SyncRow[]): Promise<void> {
    const table = tableOf(entity);
    await this.db.transaction(async (tx) => {
      for (const row of rows) {
        if (row.removed) {
          await tx.run(`delete from ${table} where id = ?`, [row.id]);
        } else {
          // A row that arrives again replaces the held one but never with an older change time (rows may repeat, runbook section 5).
          await tx.run(
            `insert into ${table} (id, changed_at, data) values (?, ?, ?) on conflict (id) do update set changed_at = excluded.changed_at, data = excluded.data where excluded.changed_at >= ${table}.changed_at`,
            [row.id, row.changedAt, JSON.stringify(row.data ?? {})],
          );
        }
      }
    });
  }

  async read(entity: string, limit = 200): Promise<{ id: string; changedAt: string; data: Record<string, unknown> }[]> {
    const rows = await this.db.all<{ id: string; changed_at: string; data: string }>(`select id, changed_at, data from ${tableOf(entity)} order by changed_at desc, id limit ?`, [limit]);
    return rows.map((r) => ({ id: r.id, changedAt: r.changed_at, data: JSON.parse(r.data) as Record<string, unknown> }));
  }

  async count(entity: string): Promise<number> {
    return (await this.db.all<{ n: number }>(`select count(*) as n from ${tableOf(entity)}`))[0]?.n ?? 0;
  }

  /** Keeps at most the newest `maxRows` rows of an entity: the policy's selective limit (OFF-15). Returns the rows removed. */
  async limit(entity: string, maxRows: number): Promise<number> {
    const before = await this.count(entity);
    if (before <= maxRows) return 0;
    const table = tableOf(entity);
    await this.db.run(`delete from ${table} where id not in (select id from ${table} order by changed_at desc, id limit ?)`, [Math.max(0, maxRows)]);
    return before - (await this.count(entity));
  }

  // ---- KeyValueStore (sync tokens, upload state; never a secret)
  async get(key: string): Promise<string | null> {
    return (await this.db.all<{ v: string }>('select v from kv where k = ?', [key]))[0]?.v ?? null;
  }

  async set(key: string, value: string): Promise<void> {
    await this.db.run('insert into kv (k, v) values (?, ?) on conflict (k) do update set v = excluded.v', [key, value]);
  }

  async remove(key: string): Promise<void> {
    await this.db.run('delete from kv where k = ?', [key]);
  }

  // ---- outbox rows (use `outboxStoreOf`: a key-value `remove` and an outbox `remove` would clash)
  async all(): Promise<OutboxItem[]> {
    return (await this.db.all<{ item: string }>('select item from outbox')).map((r) => JSON.parse(r.item) as OutboxItem);
  }

  async put(item: OutboxItem): Promise<void> {
    await this.db.run('insert into outbox (k, captured_at, state, item) values (?, ?, ?, ?) on conflict (k) do update set state = excluded.state, item = excluded.item', [item.key, item.capturedAt, item.state, JSON.stringify(item)]);
  }

  async removeItem(key: string): Promise<void> {
    await this.db.run('delete from outbox where k = ?', [key]);
  }
}

/** The outbox store is the same object; this keeps the `remove` of the two interfaces apart (a key-value `remove` and an outbox `remove` take the same argument). */
export function outboxStoreOf(store: OfflineStore): OutboxStore {
  return { all: () => store.all(), put: (i) => store.put(i), remove: (k) => store.removeItem(k) };
}
