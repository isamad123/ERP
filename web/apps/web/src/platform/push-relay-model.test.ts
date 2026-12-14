// Slice S1.77a: the push relay page's pure rules: a relay setting that is not set makes the relay refuse, and raised limits are checked as the server checks
// them (positive whole numbers, per minute not above per day, at most 10,000,000; empty = back to the relay's setting).
import { describe, expect, it } from 'vitest';
import { checkLimits, isKnownRefusal, MAX_LIMIT, missingSettings, parseLimit, relayReady } from './push-relay-model';

const ready = { enabled: true, providerConfigured: true, ratePerMinute: 60, ratePerDay: 5000, nonceWindowSeconds: 300, deliveryRetentionDays: 30 };

describe('the push relay status', () => {
  it('is ready only when switched on, with a provider and every setting set', () => {
    expect(relayReady(ready)).toBe(true);
    expect(relayReady({ ...ready, enabled: false })).toBe(false);
    expect(relayReady({ ...ready, providerConfigured: false })).toBe(false);
    expect(relayReady({ ...ready, ratePerDay: null })).toBe(false);
  });

  it('names every setting that is not set, and a zero is a value', () => {
    expect(missingSettings(ready)).toEqual([]);
    expect(missingSettings({ ...ready, ratePerMinute: null, deliveryRetentionDays: null })).toEqual(['ratePerMinute', 'deliveryRetentionDays']);
    expect(missingSettings({ ...ready, nonceWindowSeconds: 0 })).toEqual([]);
  });

  it('knows the relay refusal codes and leaves any other as a code', () => {
    expect(isKnownRefusal('rate_limited')).toBe(true);
    expect(isKnownRefusal('content_refused')).toBe(true);
    expect(isKnownRefusal('licence_blocked')).toBe(true);
    expect(isKnownRefusal('something_new')).toBe(false);
  });
});

describe('raised limits of a licence', () => {
  it('reads empty as the relay setting and whole numbers as given', () => {
    expect(parseLimit('')).toEqual({ value: null, problem: null });
    expect(parseLimit('  ')).toEqual({ value: null, problem: null });
    expect(parseLimit(' 120 ')).toEqual({ value: 120, problem: null });
    expect(parseLimit('۱۲۰')).toEqual({ value: 120, problem: null });
    expect(parseLimit('١٢٠')).toEqual({ value: 120, problem: null });
    expect(parseLimit(String(MAX_LIMIT))).toEqual({ value: MAX_LIMIT, problem: null });
  });

  it('refuses zero, negatives, fractions, text and more than 10,000,000', () => {
    for (const text of ['0', '-5', '1.5', '1e3', 'ten', '1,000']) expect(parseLimit(text).problem, text).toBe('whole');
    expect(parseLimit('10000001').problem).toBe('max');
  });

  it('refuses a limit per minute above the limit per day, and sends nulls for empty fields', () => {
    expect(checkLimits('100', '50')).toEqual({ limits: null, minute: 'order', day: null });
    expect(checkLimits('50', '50')).toEqual({ limits: { ratePerMinute: 50, ratePerDay: 50 }, minute: null, day: null });
    expect(checkLimits('', '')).toEqual({ limits: { ratePerMinute: null, ratePerDay: null }, minute: null, day: null });
    expect(checkLimits('500', '')).toEqual({ limits: { ratePerMinute: 500, ratePerDay: null }, minute: null, day: null });
    expect(checkLimits('x', '0')).toEqual({ limits: null, minute: 'whole', day: 'whole' });
  });
});
