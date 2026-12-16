// The what-if form's rules (slice S1.75a item 1; FR-HRM-PAY-36): what is asked is checked before it is sent, and a draft becomes exactly the change the server takes.
import { describe, expect, it } from 'vitest';
import { canAsk, direction, emptyDraft, parseCount, parsePercent, problem, toChange, type Draft } from './whatif-model';

const raise = (percent: string, from = ''): Draft => ({ ...emptyDraft(1, 'raise'), percent, from });

describe('FR_HRM_PAY_36 the what-if form', () => {
  it('reads a percentage typed by a person and nothing else', () => {
    expect(parsePercent('10')).toBe(10);
    expect(parsePercent(' -2.5 ')).toBe(-2.5);
    expect(parsePercent('10%')).toBeNull();
    expect(parsePercent('1e3')).toBeNull();
    expect(parsePercent('')).toBeNull();
    expect(parsePercent('1.23456')).toBeNull(); // more places than a pay amount keeps
    expect(parseCount('12')).toBe(12);
    expect(parseCount('1.5')).toBeNull();
    expect(parseCount('-1')).toBeNull();
  });

  it('names what is wrong with each kind of change, and nothing when it can be sent', () => {
    expect(problem(raise(''))).toBe('wif.error.percent');
    expect(problem(raise('-100.5'))).toBe('wif.error.percentRange');
    expect(problem(raise('1000.5'))).toBe('wif.error.percentRange');
    expect(problem(raise('5'))).toBeNull();
    expect(problem({ ...emptyDraft(2, 'policy_version') })).toBe('wif.error.version');
    expect(problem({ ...emptyDraft(2, 'policy_version'), versionId: 'v1' })).toBeNull();
    expect(problem(emptyDraft(3, 'headcount'))).toBe('wif.error.headcount');
    expect(problem({ ...emptyDraft(3, 'headcount'), count: '2' })).toBe('wif.error.template');
    expect(problem({ ...emptyDraft(3, 'headcount'), count: '1001', template: 'e1' })).toBe('wif.error.count');
    expect(problem({ ...emptyDraft(3, 'headcount'), count: 'two', template: 'e1' })).toBe('wif.error.count');
    expect(problem({ ...emptyDraft(3, 'headcount'), count: '2', template: 'e1' })).toBeNull();
    expect(problem({ ...emptyDraft(3, 'headcount'), remove: ['e2'] })).toBeNull();
  });

  it('turns a draft into exactly the change the server takes', () => {
    expect(toChange(raise('10'))).toEqual({ kind: 'raise', percent: 10 });
    expect(toChange(raise('-5', '2027-01-01'))).toEqual({ kind: 'raise', percent: -5, from: '2027-01-01' });
    expect(toChange({ ...emptyDraft(2, 'policy_version'), versionId: 'v9' })).toEqual({ kind: 'policy_version', versionId: 'v9' });
    expect(toChange({ ...emptyDraft(3, 'headcount'), remove: ['e2'], count: '3', template: 'e1' })).toEqual({ kind: 'headcount', remove: ['e2'], templateEmploymentId: 'e1', count: 3 });
    expect(toChange({ ...emptyDraft(3, 'headcount'), remove: ['e2'] })).toEqual({ kind: 'headcount', remove: ['e2'] });
  });

  it('asks only with a run, at least one change and every change valid, within the most the server takes', () => {
    expect(canAsk('', [raise('5')])).toBe(false);
    expect(canAsk('r1', [])).toBe(false);
    expect(canAsk('r1', [raise('')])).toBe(false);
    expect(canAsk('r1', [raise('5')])).toBe(true);
    expect(canAsk('r1', Array.from({ length: 11 }, (_, i) => ({ ...raise('5'), key: i })))).toBe(false);
  });

  it('says in a word whether a difference is more, less or none, without reading signs', () => {
    expect([direction('13050.00'), direction('-1.00'), direction('0.00')]).toEqual(['up', 'down', 'same']);
  });
});
