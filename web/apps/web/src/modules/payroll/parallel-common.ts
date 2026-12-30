// Shared parts of the parallel-run screens (slice S1.62a; FR-HRM-PAY-35, GHR-06): the formatters, the refusal in the server's words and the amount rule (an amount the server did not send is "not shown", never zero).
import { formatDate, formatDecimal, formatMoney, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import type { Amount } from '../../api/parallel';
import './parallel-messages';

export function useShown() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    lang,
    money: (value: Amount | null | undefined, currency: string) => (value === null || value === undefined || value === '' ? '' : formatMoney(String(value), currency, lang, numbers)),
    day: (value: string | null | undefined) => (value ? formatDate(`${value.slice(0, 10)}T12:00:00Z`, lang, timeZone, numbers) : ''),
    count: (value: number) => formatDecimal(String(value), numbers),
    /** A fraction 0..1 as a percentage with one place; display only. */
    fraction: (value: number | null | undefined) => (value === null || value === undefined ? '' : formatDecimal((Math.round(value * 1000) / 10).toFixed(1), numbers)),
    /** A fraction as exact decimal text (0.0125) shown as a percentage (1.25): the decimal point moves two places, nothing is calculated. */
    percentOfFraction: (value: Amount | null | undefined) => {
      if (value === null || value === undefined || value === '') return '';
      const text = String(value);
      const m = /^(\d+)(?:\.(\d+))?$/.exec(text);
      if (!m) return formatDecimal(text, numbers);
      const whole = m[1] ?? '0';
      const fraction = (m[2] ?? '').padEnd(2, '0');
      const moved = (whole + fraction.slice(0, 2)).replace(/^0+(?=\d)/, '');
      const rest = fraction.slice(2).replace(/0+$/, '');
      return formatDecimal(rest ? `${moved}.${rest}` : moved, numbers);
    },
  };
}

/** A refusal in the server's words (its error key is a server text); the plain refusal when the key has no text. */
export function useRefusal() {
  const { t, server } = useText();
  return (e: unknown): string => {
    if (!(e instanceof ApiProblem)) return t('par.err.other');
    const facts = Object.fromEntries(Object.entries(e.extensions).filter(([, v]) => typeof v === 'string' || typeof v === 'number')) as Record<string, string | number>;
    return server(e.key, facts) ?? t('par.err.other');
  };
}

/** The text of a server key (an import error key, say), else the key itself. */
export function useKeyText() {
  const { server } = useText();
  return (key: string): string => server(key) ?? key;
}
