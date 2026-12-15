import { format, formatMoney, formatNumber, translate } from './index.ts';

describe('message formatter (FR-HRM-MUX-07)', () => {
  it('fills placeholders and leaves an unknown one as written', () => {
    expect(format('Hello {name}, {missing}', { name: 'Sara' })).toBe('Hello Sara, {missing}');
  });

  it('plural: =0, one and other, with # for the number, in both languages', () => {
    const t = '{count, plural, =0 {nothing} one {# item} other {# items}}';
    expect([0, 1, 2, 11].map((count) => format(t, { count }))).toEqual(['nothing', '1 item', '2 items', '11 items']);
    expect(translate('ur', 'status.waiting', { count: 1 })).toContain('1');
    expect(translate('en', 'status.waiting', { count: 3 })).toBe('3 items waiting to send');
  });

  it('select picks the named form and falls back to other', () => {
    expect(format('{kind, select, a {Alpha} other {Other}}', { kind: 'a' })).toBe('Alpha');
    expect(format('{kind, select, a {Alpha} other {Other}}', { kind: 'z' })).toBe('Other');
  });

  it('nested placeholders inside a plural form are filled', () => {
    expect(format('{n, plural, one {{who} has # task} other {{who} has # tasks}}', { n: 2, who: 'Ali' })).toBe('Ali has 2 tasks');
  });

  it('numbers go through Intl in the person\'s language', () => {
    expect(formatNumber('en', 1234)).toBe('1,234');
  });

  it('S1.68d: money is an exact decimal, grouped by Intl, every fraction digit kept, never rounded through a float', () => {
    expect(formatMoney('en', '50000.0000', 'PKR')).toBe('PKR 50,000.00');
    expect(formatMoney('en', '123456789012345.6789')).toBe('123,456,789,012,345.6789');
    expect(formatMoney('en', '-12.5')).toBe('-12.50');
    expect(formatMoney('en', '-0.0000')).toBe('0.00');
    expect(formatMoney('en', '1234567890123456789.10')).toBe('1234567890123456789.10'); // longer than Intl can hold exactly: shown as written
    expect(formatMoney('en', 'not money')).toBe('not money');
    expect(formatMoney('ur', '1500.5', 'PKR')).toContain('PKR');
  });
});
