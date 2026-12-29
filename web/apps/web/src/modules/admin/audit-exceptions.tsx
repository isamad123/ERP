// Every decision where a rule was overridden, in one list (gap part G7, B77, R-3766; FR-XM-32): when, what in plain words, what it is about, who decided, who asked and why. A tab of the audit page for
// administrators and auditors, with a file; payroll shows the same list for the runs its reader may see. The words and the numbers come from the server; no name of an employee and no amount is part of it.
import { useMemo, useState, type FormEvent, type ReactNode } from 'react';
import { keepPreviousData, useInfiniteQuery } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Button, DateField, EmptyState, ErrorPanel, ScrollRegion, Skeleton } from '@erp/ui';
import { EngineProvider, ExportButton, type EngineApi } from '@erp/engine';
import { formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, sendText } from '../../api/client';
import { access, type ExceptionFilters, type ExceptionPage } from '../../api/access';
import { useShell } from '../../shell/context';
import '../payroll/runs-messages';
import './audit-exceptions-messages';

const PAGE = 50;
const exportApi: EngineApi = { send: sendText };
const dayStart = (d: CalendarDate | null) => (d ? `${d.toString()}T00:00:00Z` : undefined);
const dayAfter = (d: CalendarDate | null) => (d ? `${d.add({ days: 1 }).toString()}T00:00:00Z` : undefined);

export function ExceptionList({ name, read, intro, actions }: {
  name: string; read: (filters: ExceptionFilters, signal?: AbortSignal) => Promise<ExceptionPage>; intro: string; actions?: (applied: ExceptionFilters) => ReactNode;
}) {
  const { t, has, server } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const [from, setFrom] = useState<CalendarDate | null>(null);
  const [to, setTo] = useState<CalendarDate | null>(null);
  const [applied, setApplied] = useState<ExceptionFilters>({});
  const list = useInfiniteQuery({
    queryKey: ['exceptions', name, applied], queryFn: ({ pageParam, signal }) => read({ ...applied, cursor: pageParam, limit: PAGE }, signal),
    initialPageParam: null as string | null, getNextPageParam: (last) => last.next, placeholderData: keepPreviousData, refetchOnMount: 'always', retry: false,
  });
  const rows = useMemo(() => list.data?.pages.flatMap((p) => p.items) ?? [], [list.data]);
  const problem = list.error instanceof ApiProblem ? list.error : null;
  const submit = (event: FormEvent) => { event.preventDefault(); setApplied({ from: dayStart(from), to: dayAfter(to) }); };
  const flag = (word: string) => (has(`run.flags.flag.${word}`) ? t(`run.flags.flag.${word}` as MessageKey) : word);
  return (
    <div className="erp-stack">
      <p className="erp-muted">{intro}</p>
      <form className="erp-filters" role="search" aria-label={t('exc.filters')} onSubmit={submit}>
        <DateField label={t('exc.from')} value={from} onChange={(v) => setFrom(v ? parseDate(v.toString()) : null)} />
        <DateField label={t('exc.to')} value={to} onChange={(v) => setTo(v ? parseDate(v.toString()) : null)} />
        <Button type="submit" variant="primary">{t('exc.show')}</Button>
        {actions?.(applied)}
      </form>
      {list.isPending ? <Skeleton lines={6} /> : list.isError && rows.length === 0 ? (
        <ErrorPanel message={t(problem?.status === 403 ? 'exc.denied' : 'exc.error')} reference={problem?.reference ?? null}
          action={problem?.status === 403 ? undefined : <Button variant="primary" onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>} />
      ) : rows.length === 0 ? <EmptyState title={t('exc.none')} /> : (
        <>
          <ScrollRegion label={t('exc.title')}>
            <table className="erp-table erp-table-stack">
              <caption className="erp-visually-hidden">{t('exc.title')}</caption>
              <thead><tr>
                <th scope="col">{t('exc.col.when')}</th><th scope="col">{t('exc.col.what')}</th><th scope="col">{t('exc.col.about')}</th>
                <th scope="col">{t('exc.col.decided')}</th><th scope="col">{t('exc.col.asked')}</th><th scope="col">{t('exc.col.reason')}</th>
              </tr></thead>
              <tbody>
                {rows.map((r) => (
                  <tr key={r.id}>
                    <th scope="row">{formatDateTime(r.occurredAt, locale === 'ur' ? 'ur' : 'en', timeZone, numbers)}</th>
                    <td>{(r.whatKey && server(r.whatKey)) ?? <bdi className="erp-code">{r.eventType}</bdi>}{r.flag && <div className="erp-small erp-muted">{flag(r.flag)}</div>}</td>
                    <td><bdi>{r.about.join(' · ')}</bdi></td>
                    <td><bdi>{r.decidedByName ?? t('exc.unknown')}</bdi></td>
                    <td>{r.requestedByName ? <bdi>{r.requestedByName}</bdi> : <span className="erp-muted">{t('exc.same')}</span>}</td>
                    <td dir="auto">{r.reason ?? ''}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
          {list.hasNextPage && <div><Button variant="secondary" isPending={list.isFetchingNextPage} onPress={() => { void list.fetchNextPage(); }}>{t('exc.more')}</Button></div>}
        </>
      )}
    </div>
  );
}

export function ExceptionsTab() {
  const { t } = useText();
  const { can } = useShell();
  return (
    <ExceptionList name="all" read={access.exceptions} intro={t('exc.intro')} actions={(applied) => can('itg.exports.run') && (
      <EngineProvider api={exportApi}><ExportButton source="aud.exceptions" title={t('exc.title')} companyId={null} query={{ from: applied.from, to: applied.to }} search={null}
        columns={[
          { field: 'occurredAt', label: t('exc.col.when') }, { field: 'eventType', label: t('exc.col.what') }, { field: 'flag', label: t('exc.col.flag') }, { field: 'about', label: t('exc.col.about') },
          { field: 'decidedByName', label: t('exc.col.decided') }, { field: 'requestedByName', label: t('exc.col.asked') }, { field: 'reason', label: t('exc.col.reason') },
        ]} /></EngineProvider>
    )} />
  );
}
