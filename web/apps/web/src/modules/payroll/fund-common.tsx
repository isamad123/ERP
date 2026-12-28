// Shared parts of the fund screens (slice S1.44b; FR-HRM-CMP-04, GHR-06): the formatters, the refusal in the server's words and the saved document.
import { formatDate, formatMoney, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import './fund-messages';

export function useShown() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    lang,
    money: (value: number | null | undefined, currency: string | null | undefined) => (value === null || value === undefined ? '' : currency ? formatMoney(String(value), currency, lang, numbers) : String(value)),
    day: (value: string | null) => (value ? formatDate(`${value.slice(0, 10)}T12:00:00Z`, lang, timeZone, numbers) : ''),
  };
}

/** A refusal in the server's words, which the server's own catalogue holds; else the plain refusal. */
export function useRefusal() {
  const { t, server } = useText();
  return (e: unknown): string => (e instanceof ApiProblem ? server(e.key) : null) ?? t('fnd.err.other');
}

/** Opens a document the server made in a new tab (the object address is revoked a minute later). */
export function openBlob(blob: Blob): void {
  const url = URL.createObjectURL(blob);
  window.open(url, '_blank', 'noopener');
  setTimeout(() => URL.revokeObjectURL(url), 60_000);
}
