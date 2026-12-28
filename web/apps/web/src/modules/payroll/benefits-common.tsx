// Shared parts of the benefit screens (slice S1.44a; FR-HRM-CMP-05, GHR-06): the money and date formatters, the refusal in the server's words and the status text.
import { formatDate, useLocaleSettings, useText } from '@erp/i18n';
import { useAnswerWords } from '../../app/answer';
import { exactMoney } from './salary-model';
import './benefits-messages';

export function useShown() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    lang,
    money: (value: number | string | null | undefined, currency: string | null | undefined) => (value === null || value === undefined ? '' : currency ? exactMoney(String(value), currency, lang, numbers) : String(value)),
    day: (value: string | null) => (value ? formatDate(`${value.slice(0, 10)}T12:00:00Z`, lang, timeZone, numbers) : ''),
  };
}

/** What a page says after a change that did not get a yes. */
export function useRefusal() {
  const { t } = useText();
  return useAnswerWords(t('ben.err.other'), 'ben');
}

/** The name of a plan in the person's language, else any language it has, else its code. */
export function planName(name: Record<string, string> | null | undefined, code: string | null | undefined, lang: string): string {
  return (name?.[lang] ?? Object.values(name ?? {})[0] ?? code ?? '').toString();
}
