// Shared parts of the benefit screens (slice S1.44a; FR-HRM-CMP-05, GHR-06): the money and date formatters, the refusal in the server's words and the status text.
import type { ReactNode } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Button, EmptyState, ErrorPanel, Skeleton } from '@erp/ui';
import { formatDate, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem, lost } from '../../api/client';
import { StaleNote, useAnswerWords, useChange } from '../../app/answer';
import { exactMoney } from './salary-model';
import './benefits-messages';

export const KEY = ['hrm', 'benefits'];

export function useShown() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang: 'en' | 'ur' = locale === 'ur' ? 'ur' : 'en';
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

/** One list's loading, error and empty states in one place. */
export function Listed<T>({ query, rows, empty, children }: { query: { isPending: boolean; isError: boolean; error: unknown; data: unknown; refetch: () => unknown }; rows: T[] | undefined; empty: string; children: (rows: T[]) => ReactNode }) {
  const { t } = useText();
  if (query.isPending) return <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('ben.loading')}</span></>;
  if (lost(query) || !rows) {
    const denied = query.error instanceof ApiProblem && query.error.status === 403;
    return <ErrorPanel message={denied ? t('ben.denied') : t('ben.error')} reference={query.error instanceof ApiProblem ? query.error.reference : null}
      action={denied ? undefined : <Button variant="secondary" onPress={() => { void query.refetch(); }}>{t('ben.retry')}</Button>} />;
  }
  return <><StaleNote query={query} />{rows.length === 0 ? <EmptyState title={empty} /> : children(rows)}</>;
}

/** One change of this page: when its answer is lost or the record moved on, every list here is read again before the next press (R-3083). */
export function useBenefitChange() {
  const queryClient = useQueryClient();
  return useChange(useRefusal(), () => queryClient.invalidateQueries({ queryKey: KEY }));
}
