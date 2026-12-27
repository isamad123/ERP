// Shared parts of the self-service pages (slice S1.95): the words of a refusal, a time as the person reads it, a list that loads, and the name of a browser.
import type { ReactNode } from 'react';
import type { UseQueryResult } from '@tanstack/react-query';
import { Button, ErrorPanel, Skeleton } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import './self-messages';
import './self.css';

/** Where a person is signed in and from which address is forgotten as soon as it is off the screen (R-2906). */
export const CONFIDENTIAL = { gcTime: 0, retry: false, refetchOnMount: 'always' } as const;

/** A refusal in the server's own words: the texts of its list, else its title; else the network or a plain sentence. */
export function useSelfRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (!(error instanceof ApiProblem)) return t('self.error.act');
    if (error.status === 0) return t('self.error.network');
    return error.errors.map((k) => server(k)).filter(Boolean).join(' ') || (server(error.key) ?? t('self.error.act'));
  };
}

export function useWhen(): (value: string) => string {
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (value) => formatDateTime(value, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
}

/** Loading, a failure with "Try again", or the data. */
export function Loaded<T>({ query, children }: { query: UseQueryResult<T>; children: (data: T) => ReactNode }) {
  const { t } = useText();
  const refusal = useSelfRefusal();
  if (query.isPending) return <div role="status" aria-label={t('common.loading')}><Skeleton lines={3} /></div>;
  if (query.isError) {
    return <ErrorPanel title={t('self.error')} message={refusal(query.error)} reference={query.error instanceof ApiProblem ? query.error.reference : null}
      action={<Button variant="primary" onPress={() => { void query.refetch(); }}>{t('common.retry')}</Button>} />;
  }
  return <>{children(query.data)}</>;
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
