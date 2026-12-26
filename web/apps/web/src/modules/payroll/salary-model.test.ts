// The pure helpers of the salary pages (slice S1.86; FR-HRM-PAY-03, -04, -06): a typed amount becomes exact text or is refused, and the lines a salary asks for.
import { describe, expect, it } from 'vitest';
import type { SalaryRow, StructureLine, VersionRow } from '../../api/salary';
import { codesOf, decimalText, formLines, lineBodies, lineProblems, valueField } from './salary-model';

const row = (componentId: string, change: Partial<StructureLine> = {}): StructureLine =>
  ({ id: componentId, componentId, componentCode: componentId.toUpperCase(), kind: 'earning', evaluationOrder: 1, isMandatory: false, currencyCode: 'PKR', validFrom: '2026-01-01', validTo: null, defaultAmount: null, defaultPercent: null, ...change });
const methods = (of: Record<string, string>) => new Map(Object.entries(of).map(([k, method]) => [k, { method } as VersionRow]));

describe('FR-HRM-PAY-04 a typed amount is exact or refused, never guessed', () => {
  it.each([
    ['50000', '50000'], ['50,000', '50000'], ['1,50,000.25', '150000.25'], ['1,500,000', '1500000'], [' 12.5 ', '12.5'], ['999999999999999.9999', '999999999999999.9999'], ['۱۲٬۵۰۰٫۵', '12500.5'], ['٤٢', '42'], ['0', '0'],
  ])('%s is %s', (typed, exact) => expect(decimalText(typed)).toBe(exact));
  it.each(['1,5', '1.234,50', '12.34567', '-5', '5e3', 'PKR 5', '', '1,,000', '.5', '1,50,00'])('%s is refused', (typed) => expect(decimalText(typed)).toBeNull());
});

describe('FR-HRM-PAY-03 the salary asks for what the method uses', () => {
  it('knows the value of each method', () => {
    expect(['fixed', 'per_day', 'per_hour', 'attendance_linked'].map((m) => valueField(m as 'fixed'))).toEqual(['amount', 'amount', 'amount', 'amount']);
    expect(valueField('percent_of')).toBe('percent');
    expect(['formula', 'table_lookup', 'manual', undefined].map((m) => valueField(m as 'formula'))).toEqual([null, null, null, null]);
  });

  it('leaves out what payroll works out, names a default without copying it, and starts a must-have value from it', () => {
    const lines = formLines([row('basic', { isMandatory: true, defaultAmount: '40000' }), row('house', { defaultPercent: '45' }), row('tax'), row('odd', { isMandatory: true })],
      methods({ basic: 'fixed', house: 'percent_of', tax: 'formula', odd: 'formula' }), null);
    expect(lines.map((l) => [l.code, l.field, l.value, l.standard])).toEqual([['BASIC', 'amount', '40000', '40000'], ['HOUSE', 'percent', '', '45'], ['ODD', 'amount', '', null]]);
    expect([...lineProblems(lines)]).toEqual([['odd', 'missing']]);
    expect(lineBodies(lines)).toEqual([{ componentId: 'basic', amount: '40000' }]);
  });

  it('starts a change from the salary in force', () => {
    const now = { lines: [{ componentId: 'basic', amount: '55000.5', percent: null }, { componentId: 'gone', amount: '1', percent: null }] } as unknown as SalaryRow;
    const lines = formLines([row('basic', { isMandatory: true, defaultAmount: '40000' })], methods({ basic: 'fixed' }), now);
    expect(lines.map((l) => l.value)).toEqual(['55000.5']);
    expect([...lineProblems([{ ...lines[0]!, value: '55,00' }])]).toEqual([['basic', 'number']]);
  });

  it('reads codes typed with commas or spaces once each', () => expect(codesOf('taxable, eobi_base  taxable،pf_base')).toEqual(['taxable', 'eobi_base', 'pf_base']));
});
