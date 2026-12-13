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
    percent: (value: Amount | null | undefined) => (value === null || value === undefined || value === '' ? '' : formatDecimal(String(value), numbers)),
  };
}

/** A refusal in the server's words (its error key is a server text); the plain refusal when the key has no text. */
export function useRefusal() {
  const { t, server } = useText();
  return (e: unknown): string => (e instanceof ApiProblem ? server(e.key) ?? t('par.err.other') : t('par.err.other'));
}

/** The text of a server key (an import error key, say), else the key itself. */
export function useKeyText() {
  const { server } = useText();
  return (key: string): string => server(key) ?? key;
}
