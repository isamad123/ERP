// Pure helpers of the salary pages (slice S1.86): how a typed amount becomes exact decimal text, which value a component's calculation method takes, and the bodies sent to the server. Nothing here
// decides whether a salary is right: the server checks every rule (R-2411).
import { currencyDecimals, formatDecimal, formatMoney, isolate, type NumberPreferences } from '@erp/i18n';
import type { Method, SalaryRow, StructureLine, VersionRow } from '../../api/salary';

/** Digits of the person's keyboard (Urdu or Arabic) as Western digits. */
const western = (text: string) => text.replace(/[۰-۹]/g, (d) => String(d.charCodeAt(0) - 0x06f0)).replace(/[٠-٩]/g, (d) => String(d.charCodeAt(0) - 0x0660)).replace(/٬/g, ',').replace(/٫/g, '.');

/**
 * The exact decimal text of what was typed, or null when it is not a plain number of at most four decimals. Thousands may be separated in the international (1,250,000) or the lakh way (12,50,000);
 * anything else with a comma ("1,5") is refused, never guessed, as in a file of the import centre.
 */
export function decimalText(typed: string): string | null {
  const text = western(typed).trim();
  if (/^\d{1,15}(\.\d{1,4})?$/.test(text)) return text;
  const plain = text.replace(/,/g, '');
  return /^(\d{1,3}(,\d{3})*|\d{1,2}(,\d{2})*),\d{3}(\.\d{1,4})?$/.test(text) && /^\d{1,15}(\.|$)/.test(plain) ? plain : null;
}

/** The whole number typed (digits only, any keyboard), or null: "1.5", "1,000", "1e3" or a word is never turned into another number. */
export function wholeNumber(typed: string, least = 1): number | null {
  const text = western(typed).trim();
  return /^\d{1,9}$/.test(text) && Number(text) >= least ? Number(text) : null;
}

/** An amount with every digit that is kept: 1,250.5075 is not 1,250.51 (review S1.86 L3, R-3091). */
export function exactMoney(value: string, currency: string, lang: 'en' | 'ur', numbers: NumberPreferences): string {
  const digits = (value.includes('.') ? value.replace(/0+$/, '').split('.')[1] ?? '' : '').length;
  if (digits <= currencyDecimals(currency)) return formatMoney(value, currency, lang, numbers);
  const text = formatDecimal(value.replace(/0+$/, ''), numbers);
  return isolate(lang === 'ur' ? `${text} ${currency}` : `${currency} ${text}`);
}

/** Whether a day is complete: while a year is being typed the field gives the years 2, 20 and 202 first (review M5). */
export const isDay = (iso: string) => iso >= '1900-01-01' && iso < '2200-01-01';

export type ValueField = 'amount' | 'percent';

/** The value of a salary line the method uses, or null when payroll works the component out (a formula, a table) or takes it from inputs (manual). */
export function valueField(method: Method | undefined): ValueField | null {
  if (method === 'percent_of') return 'percent';
  return method === undefined || method === 'formula' || method === 'table_lookup' || method === 'manual' ? null : 'amount';
}

export interface FormLine { componentId: string; code: string; field: ValueField; required: boolean; value: string; standard: string | null; standardHidden: boolean }

/**
 * The lines the salary form asks for: the components of the structure on the day that take a value, and any the structure says must have one. A line starts from the salary in force; a
 * structure's own default is only named beside the field (payroll falls back to it), except where a value must be given.
 */
export function formLines(structure: readonly StructureLine[], methods: ReadonlyMap<string, VersionRow>, inForce: SalaryRow | null): FormLine[] {
  return structure.flatMap((row) => {
    const own = valueField(methods.get(row.componentId)?.method);
    if (own === null && !row.isMandatory) return [];
    const field = own ?? 'amount';
    const standard = (field === 'percent' ? row.defaultPercent : row.defaultAmount) ?? null;
    const now = inForce?.lines.find((l) => l.componentId === row.componentId)?.[field] ?? null;
    return [{
      componentId: row.componentId, code: row.componentCode, field, required: row.isMandatory, value: now ?? (row.isMandatory ? standard ?? '' : ''), standard,
      standardHidden: row.defaultAmount === undefined && row.defaultPercent === undefined,
    }];
  });
}

/** What is wrong with the typed lines: component id to the reason (a missing or an unreadable value). */
export function lineProblems(lines: readonly FormLine[]): Map<string, 'missing' | 'number'> {
  const found = new Map<string, 'missing' | 'number'>();
  for (const l of lines) {
    if (l.value.trim() === '') { if (l.required) found.set(l.componentId, 'missing'); } else if (decimalText(l.value) === null) found.set(l.componentId, 'number');
  }
  return found;
}

export const lineBodies = (lines: readonly FormLine[]) => lines.filter((l) => l.value.trim() !== '').map((l) => ({ componentId: l.componentId, [l.field]: decimalText(l.value) ?? '' }));

/** Codes typed in one field, separated by commas or spaces. */
export const codesOf = (text: string): string[] => [...new Set(text.split(/[\s,،]+/).filter(Boolean))];

