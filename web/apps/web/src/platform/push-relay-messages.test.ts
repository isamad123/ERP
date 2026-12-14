// Slice S1.77a: the console's push relay texts exist in English and Urdu with the same placeholders, every text the push relay page asks for is there, every
// status, key state, outcome and refusal the server answers with has a text, and so do the menu entry, the request kind and the page's error keys.
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import en from '@erp/i18n/messages/platformPushRelay.en.json';
import ur from '@erp/i18n/messages/platformPushRelay.ur.json';
import consoleEn from '@erp/i18n/messages/platform.en.json';
import consoleUr from '@erp/i18n/messages/platform.ur.json';
import customersEn from '@erp/i18n/messages/platformCustomers.en.json';
import customersUr from '@erp/i18n/messages/platformCustomers.ur.json';
import { KEY_STATES, LICENCE_STATUSES, OUTCOMES, REFUSALS, SETTINGS, WINDOW_STATES } from './push-relay-model';

const english = en as Record<string, string>;
const urdu = ur as Record<string, string>;
const keysOf = (catalogue: Record<string, string>) => Object.keys(catalogue).sort();
const placeholders = (text: string) => [...text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort();
const arabicScript = /[؀-ۿ]/;

describe('the console push relay catalogue', () => {
  it('has the same keys and placeholders in English and Urdu, and every Urdu text is written in Urdu', () => {
    expect(keysOf(urdu)).toEqual(keysOf(english));
    for (const key of keysOf(english)) {
      expect(placeholders(urdu[key] ?? ''), key).toEqual(placeholders(english[key] ?? ''));
      expect(arabicScript.test(urdu[key] ?? ''), key).toBe(true);
    }
  });

  it('has every text the push relay page asks for by a fixed key', () => {
    const source = readFileSync(join(import.meta.dirname, 'push-relay.tsx'), 'utf8');
    const used = [...source.matchAll(/['"`](pcp\.[A-Za-z0-9_.]+)['"`]/g)].map((m) => m[1] ?? '').filter((k) => !k.endsWith('.'));
    expect(used.length).toBeGreaterThan(50);
    expect(used.filter((k) => !(k in english))).toEqual([]);
  });

  it('has a text for every value the server answers with and every family the page builds keys from', () => {
    const families: Record<string, readonly string[]> = {
      'pcp.status': LICENCE_STATUSES,
      'pcp.keyState': KEY_STATES,
      'pcp.outcome': OUTCOMES,
      'pcp.refusal': REFUSALS,
      'pcp.setting': SETTINGS,
      'pcp.windowState': WINDOW_STATES,
      'pcp.ask': ['block', 'unblock', 'revoke', 'limits', 'close', 'window'],
      'pcp.help': ['block', 'unblock', 'revoke', 'limits', 'close'],
      'pcp.submit': ['block', 'unblock', 'revoke', 'limits', 'close', 'window'],
      'pcp.done': ['block', 'unblock', 'revoke', 'limits', 'close', 'window'],
    };
    const missing = Object.entries(families).flatMap(([family, values]) => values.map((v) => `${family}.${v}`)).filter((k) => !(k in english));
    expect(missing).toEqual([]);
  });

  it('says plainly that a setting or limit that is not set makes the relay refuse', () => {
    expect(english['pcp.notSet']).toBe('Not set, the relay refuses');
    expect(english['pcp.relay.settingMissing']).toContain('not set, the relay refuses');
  });

  it('names the refusals of the registration window rule (review H1) and explains what a window is for', () => {
    expect(english['pcp.refusal.registration_closed']).toBe('No key in use and no registration window open');
    expect(english['pcp.refusal.licence_stale']).toBe('The licence must be presented again (newer licence issued, or not refreshed for 7 days)');
    expect(english['pcp.windows.help']).toContain('only while a registration window is open');
    expect(english['pcp.windows.help']).toContain('admits one key');
  });

  it('has the menu entry, the request kind and the error keys of the page in the console catalogues, in English and Urdu', () => {
    const core = { en: consoleEn as Record<string, string>, ur: consoleUr as Record<string, string> };
    const customers = { en: customersEn as Record<string, string>, ur: customersUr as Record<string, string> };
    for (const lang of ['en', 'ur'] as const) {
      expect(core[lang]['pc.nav.pushRelay'], lang).toBeTruthy();
      expect(customers[lang]['pcc.kind.push_relay_unblock'], lang).toBeTruthy();
      expect(placeholders(customers[lang]['pcc.requests.licence'] ?? ''), lang).toEqual(['code']);
      // The refusals of the page's actions (and of approving an unblock on the requests page) are shown in the server's words.
      const errors = ['push_relay.not_blocked', 'push_relay.already_blocked', 'push_relay.key_already_revoked', 'push_relay.limit_invalid', 'push_relay.window_invalid',
        'push_relay.window_not_open', 'reason_required', 'request_already_open'];
      expect(errors.filter((e) => !(`errors.platform.${e}` in customers[lang]) && !(`errors.platform.${e}` in core[lang])), lang).toEqual([]);
    }
  });
});
