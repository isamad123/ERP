// What the compliance screens share (slice S1.46a): query keys, the text of a refusal and dates the way the person reads them.
import { formatDate, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';

export const TASKS_KEY = ['hrm', 'compliance', 'tasks'] as const;
export const OBLIGATIONS_KEY = ['hrm', 'compliance', 'obligations'] as const;

export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) return error.status === 0 ? t('cpl.error.network') : server(error.key) ?? t('cpl.error.generic');
    return t('cpl.error.generic');
  };
}

/** One date the way the person reads dates. */
export function useDateText() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang: 'en' | 'ur' = locale === 'ur' ? 'ur' : 'en';
  return { lang, numbers, timeZone, date: (iso: string) => formatDate(`${iso}T12:00:00Z`, lang, timeZone, numbers) };
}

