// Small shared pieces of the contribution and gratuity screens (slice S1.37b; GHR-06): the text of a refusal in plain words and money through the exact-decimal formatter.
// Nothing is worked out here: every figure is the server's.
import { formatMoney, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';

export const isDenied = (e: unknown) => e instanceof ApiProblem && (e.status === 403 || e.status === 404);

/** The text of a refused request: the server's text for its key, never the raw key. */
export function useRefusal() {
  const { t, server } = useText();
  return (error: unknown): string => (error instanceof ApiProblem && error.status !== 0 ? server(error.errors[0] ?? error.key) ?? server(error.key) ?? t('pay.contrib.error') : t('pay.contrib.error'));
}

/** An amount of the currency as an exact decimal string (empty when the answer has none: hidden or not worked out). */
export function useAmount(currency: string) {
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (value: number | null | undefined): string => (value === null || value === undefined ? '' : formatMoney(String(value), currency, lang, numbers));
}
