// Slice S1.63a: the console's fleet texts exist in English and Urdu with the same placeholders, every text the fleet page asks for is there, and every
// status, outcome and error the server answers with has a text (FR-ADM-PLT-05).
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import en from '@erp/i18n/messages/platformFleet.en.json';
import ur from '@erp/i18n/messages/platformFleet.ur.json';
import customersEn from '@erp/i18n/messages/platformCustomers.en.json';

const english = en as Record<string, string>;
const urdu = ur as Record<string, string>;
const keysOf = (catalogue: Record<string, string>) => Object.keys(catalogue).sort();
const placeholders = (text: string) => [...text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort();

describe('the console fleet catalogue', () => {
  it('has the same keys and placeholders in English and Urdu', () => {
    expect(keysOf(urdu)).toEqual(keysOf(english));
    for (const key of keysOf(english)) expect(placeholders(urdu[key] ?? ''), key).toEqual(placeholders(english[key] ?? ''));
  });

  it('has every text the fleet page asks for by a fixed key', () => {
    const source = readFileSync(join(import.meta.dirname, 'fleet.tsx'), 'utf8');
    const used = [...source.matchAll(/['"`](pcf\.[A-Za-z0-9_.]+)['"`]/g)].map((m) => m[1] ?? '').filter((k) => !k.endsWith('.'));
    expect(used.filter((k) => !(k in english))).toEqual([]);
  });

  it('has a text for every value the server answers with', () => {
    const families: Record<string, readonly string[]> = {
      'pcf.run.status': ['planned', 'approval', 'running', 'paused', 'completed', 'aborted'],
      'pcf.tenant.status': ['pending', 'running', 'succeeded', 'failed', 'maintenance', 'skipped'],
      'pcf.resolution': ['held', 'rolling_back', 'rolled_back', 'rollback_failed', 'released'],
      'pcf.error': ['backup_failed', 'migration_failed', 'checksum_changed', 'setup_failed', 'unreachable', 'failed'],
      'pcf.stop': ['canary_failed', 'failure_limit', 'paused', 'aborted', 'entitlement_check'],
      'pcf.stopHelp': ['canary_failed', 'failure_limit', 'entitlement_check'],
      'pcf.env': ['production', 'uat', 'sandbox'],
      'pcf.db.status': ['ready', 'migrating', 'maintenance', 'creating', 'retired'],
      'pcf.filter': ['all', 'pending', 'maintenance'],
      'pcf.ask.help': ['start', 'rollback', 'maintenance'],
    };
    const missing = Object.entries(families).flatMap(([family, values]) => values.map((v) => `${family}.${v}`)).filter((k) => !(k in english));
    expect(missing).toEqual([]);
    const errors = ['limit_required', 'parallel_required', 'batch_size', 'nothing_to_migrate', 'unknown_canary', 'run_state', 'tenant_state', 'canary_failed', 'failure_limit', 'busy', 'no_backup', 'open_run'];
    expect(errors.filter((e) => !(`errors.platform.fleet_${e}` in customersEn))).toEqual([]);
  });
});
