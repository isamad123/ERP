// Shared parts of the self-service pages (slice S1.95): the words of a refusal, a change whose answer never came (R-3001), a time as the person reads it, a list that loads and is never taken away by a failed reading (R-3000), and
// the name of a browser.
import type { ReactNode } from 'react';
import type { UseQueryResult } from '@tanstack/react-query';
import { Banner, Button, ErrorPanel, Skeleton } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem, CANCELLED } from '../../api/client';
import { isUnclear, wordsOf } from './self-answer';
import './self-messages';
import './self.css';

/** Where a person is signed in and from which address is forgotten as soon as it is off the screen (R-2906). */
export const CONFIDENTIAL = { gcTime: 0, retry: false, refetchOnMount: 'always' } as const;

/**
 * What came back from the server. `refusal`: its own words (the texts of its list, else its title), else the network or a plain sentence. `unclear`: no answer, or one nobody understands: after a change nobody knows then
 * whether it was made, so `refusal(error, unsure)` says that instead (R-2810, R-3001). A person who chose not to change production sent nothing.
 */
export function useSelfAnswer() {
  const { t, server } = useText();
  const unclear = (e: unknown) => isUnclear(e, server);
  const refusal = (e: unknown, unsure?: string) => {
    if (e instanceof ApiProblem && e.key === CANCELLED) return t(CANCELLED);
    if (unsure && unclear(e)) return unsure;
    if (!(e instanceof ApiProblem)) return t('error.generic');
    return e.status === 0 ? t('error.network') : wordsOf(e, server) ?? t('error.generic');
  };
  return { refusal, unclear };
}

export function useWhen(): (value: string) => string {
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (value) => formatDateTime(value, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
}

/** Said above a page whose repeated reading failed: it shows what it read before. */
export function Stale({ query }: { query: Pick<UseQueryResult, 'isRefetchError' | 'isFetching' | 'refetch'> }) {
  const { t } = useText();
  return query.isRefetchError ? <Banner tone="warning" action={<div><Button isPending={query.isFetching} onPress={() => { void query.refetch(); }}>{t('common.retry')}</Button></div>}>{t('self.error.again')}</Banner> : null;
}

/** Loading, a failure with "Try again", or the data. Once there is data a failed reading only says so above it: what the person is typing stays (R-3000). */
export function Loaded<T>({ query, children }: { query: UseQueryResult<T>; children: (data: T) => ReactNode }) {
  const { t } = useText();
  const { refusal } = useSelfAnswer();
  if (query.isPending) return <div role="status" aria-label={t('common.loading')}><Skeleton lines={3} /></div>;
  if (query.data === undefined) {
    return <ErrorPanel title={t('self.error')} message={refusal(query.error)} reference={query.error instanceof ApiProblem ? query.error.reference : null}
      action={<Button variant="primary" onPress={() => { void query.refetch(); }}>{t('common.retry')}</Button>} />;
  }
  return <><Stale query={query} />{children(query.data)}</>;
}

const BROWSERS: [RegExp, string][] = [[/\bEdg(A|iOS)?\//, 'Edge'], [/\bOPR\//, 'Opera'], [/\bSamsungBrowser\//, 'Samsung Internet'], [/\b(Firefox|FxiOS)\//, 'Firefox'], [/\b(Chrome|CriOS|HeadlessChrome)\//, 'Chrome'], [/\bSafari\//, 'Safari']];
const SYSTEMS: [RegExp, string][] = [[/\bWindows\b/, 'Windows'], [/\bAndroid\b/, 'Android'], [/\b(iPhone|iPad|iOS)\b/, 'iOS'], [/\bMac OS X\b/, 'macOS'], [/\bLinux\b/, 'Linux']];

/** "Chrome on Windows" from what the browser sent; a browser nobody knows keeps the start of its own words. */
export function useBrowserName(): (agent: string | null) => string {
  const { t } = useText();
  return (agent) => {
    if (!agent?.trim()) return t('self.places.unknown');
    const browser = BROWSERS.find(([is]) => is.test(agent))?.[1];
    const system = SYSTEMS.find(([is]) => is.test(agent))?.[1];
    return browser && system ? t('self.places.on', { browser, system }) : browser ?? agent.slice(0, 60);
  };
}
