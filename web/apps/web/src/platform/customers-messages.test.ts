// Slice S1.17b: the console's customer texts exist in English and Urdu, with the same placeholders, and every text a screen asks for is there.
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import en from '@erp/i18n/messages/platformCustomers.en.json';
import ur from '@erp/i18n/messages/platformCustomers.ur.json';
import start from '@erp/i18n/messages/platform.en.json';
import leaving from '@erp/i18n/messages/platformLeaving.en.json';
import { EDITIONS, HEALTHS, LICENCE_STATES, SIZE_PROFILES, SORTS, STATUSES, WIZARD_STEPS } from './customers-model';

const english = en as Record<string, string>;
const urdu = ur as Record<string, string>;
const keysOf = (catalogue: Record<string, string>) => Object.keys(catalogue).filter((k) => !k.startsWith('_')).sort();
const placeholders = (text: string) => [...text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort();

describe('the console customer catalogues', () => {
  it('has the same keys and placeholders in English and Urdu', () => {
    expect(keysOf(urdu)).toEqual(keysOf(english));
    for (const key of keysOf(english)) expect(placeholders(urdu[key] ?? ''), key).toEqual(placeholders(english[key] ?? ''));
  });

  it('has every text the screens ask for by a fixed key', () => {
    const folder = join(import.meta.dirname);
    const used = new Set<string>();
    for (const file of readdirSync(folder).filter((f) => /\.(tsx|ts)$/.test(f) && !f.includes('.test.'))) {
      for (const match of readFileSync(join(folder, file), 'utf8').matchAll(/['"`]((?:pcc|errors\.platform)\.[A-Za-z0-9_.]+)['"`]/g)) if (match[1]) used.add(match[1]);
    }

    // The texts of the console's start are always there; the pages of a customer who leaves (G19) have a catalogue of their own.
    const missing = [...used].filter((k) => !(k in english) && !(k in start) && !(k in leaving) && !k.endsWith('.'));
    expect(missing).toEqual([]);
  });

  it('has a text for every value of the families the screens build keys from', () => {
    const families: Record<string, readonly string[]> = {
      'pcc.status': [...STATUSES, 'deleted'], 'pcc.edition': EDITIONS, 'pcc.licence': LICENCE_STATES, 'pcc.health': HEALTHS, 'pcc.size': SIZE_PROFILES, 'pcc.sort': SORTS,
      'pcc.wizard.step': WIZARD_STEPS, 'pcc.entStatus': ['active', 'warning', 'grace', 'read_only', 'locked', 'superseded', 'scheduled'],
      'pcc.kind': ['platform_user_create', 'platform_user_reset', 'platform_user_role', 'entitlement_change', 'tenant_suspend', 'tenant_resume', 'fleet_run', 'tenant_maintenance', 'fleet_rollback', 'push_relay_unblock', 'tenant_move', 'licence_clock_reset'],
      'pcc.op': ['running', 'succeeded', 'failed', 'unknown'], 'pcc.requests.status': ['pending', 'approved', 'rejected', 'withdrawn', 'expired', 'applied', 'failed'],
      'pcc.requests.view': ['open', 'mine', 'all'], 'pcc.requests.dialog': ['approve', 'reject', 'apply'], 'pcc.audit': ['success', 'refused', 'failed'],
      'pcc.run.step': ['register', 'database', 'migrate', 'entitlement', 'seed', 'packs', 'smoke_test', 'activate', 'invitation'],
      'pcc.smoke.check': ['domains', 'database', 'health', 'sign_in_page', 'invitation'], 'pcc.dialog': ['suspend', 'suspendBody', 'resume', 'resumeBody', 'hold', 'holdBody', 'release', 'releaseBody'],
      'pcc.backup.action': ['tenant_backup', 'tenant_restore_test', 'platform_backup_start', 'platform_backup_failed'],
      'pcc.wizard.err': ['code', 'name', 'legalName', 'countryCode', 'currencyCode', 'sizeProfile', 'cluster', 'hosts', 'adminEmail', 'adminName', 'signed'],
    };
    const missing = Object.entries(families).flatMap(([family, values]) => values.map((v) => `${family}.${v}`)).filter((k) => !(k in english));
    expect(missing).toEqual([]);
  });

  it('has a text for every error key the server answers with in this part', () => {
    const errors = ['tenant_unknown', 'tenant_state', 'backup_not_configured', 'operation_running', 'entitlement_invalid', 'entitlement_mismatch', 'provisioning_invalid', 'view_invalid',
      'request_not_pending', 'request_expired', 'request_own', 'request_may_not_approve', 'request_asker_made_approver', 'request_already_open', 'request_not_approved'];
    expect(errors.filter((e) => !(`errors.platform.${e}` in english))).toEqual([]);
  });
});
