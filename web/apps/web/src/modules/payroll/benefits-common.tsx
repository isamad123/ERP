// Shared parts of the benefit screens (slice S1.44a; FR-HRM-CMP-05, GHR-06): the money and date formatters, the refusal in the server's words and the status text.
import { formatDate, formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, unclear } from '../../api/client';
import './benefits-messages';

export function useShown() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    lang,
    money: (value: number | string | null | undefined, currency: string | null | undefined) => (value === null || value === undefined ? '' : currency ? formatMoney(String(value), currency, lang, numbers) : String(value)),
    day: (value: string | null) => (value ? formatDate(`${value.slice(0, 10)}T12:00:00Z`, lang, timeZone, numbers) : ''),
  };
}

/** A refusal in the server's words: its key when this screen has a text for it, else the plain refusal. */
export function useRefusal() {
  const { t, server } = useText();
  return (e: unknown): string => {
    if (unclear(e)) return t('ben.unsure');
    const key = e instanceof ApiProblem ? e.key : '';
    const text = key ? `ben.err.${key}` : '';
    const known = text ? t(text as MessageKey) : '';
    return known && known !== text ? known : (key ? server(key) : null) ?? t('ben.err.other');
  };
}

/** The name of a plan in the person's language, else any language it has, else its code. */
export function planName(name: Record<string, string> | null | undefined, code: string | null | undefined, lang: string): string {
  return (name?.[lang] ?? Object.values(name ?? {})[0] ?? code ?? '').toString();
}
