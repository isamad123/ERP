// The people of an early salary run (slice S1.82b; CR-201, FR-HRM-PAY-15, GHR-06): per person the projected month, the share, the provisional tax and contributions, what is paid early and what is
// still to be taken off, and how many matched people were left out. Every figure is the server's; amounts the person's field class does not allow are absent and the page says so.
import { useInfiniteQuery } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, ScrollRegion, Skeleton, StatusChip } from '@erp/ui';
import { formatDecimal, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { offCycleApi, type EarlyRelease } from '../../api/offcycle';
import type { RunSummary } from '../../api/payruns';
import { useShell } from '../../shell/context';
import { useDay } from './offcycle-support';
import { useMoney } from './run-support';

const PAGE = 200;
const STATUS: Record<string, 'draft' | 'approved' | 'inactive'> = { reserved: 'draft', released: 'approved', reversed: 'inactive' };
const AMOUNTS = ['projectedGross', 'projectedDeductions', 'projectedNet', 'provisionalTax', 'provisionalContributions', 'amount', 'balance'] as const;

export function EarlyReleasesPart({ run }: { run: RunSummary }) {
  const { t } = useText();
  const { can } = useShell();
  const { numbers } = useLocaleSettings();
  const money = useMoney(run.currencyCode);
  const day = useDay();
  const list = useInfiniteQuery({
    queryKey: ['hrm', 'payrun', run.id, 'early', run.rowVersion, run.status],
    queryFn: ({ pageParam, signal }) => offCycleApi.earlyReleases(run.id, pageParam, PAGE, signal),
    initialPageParam: 0,
    getNextPageParam: (last, all) => { const shown = all.reduce((n, p) => n + p.items.length, 0); return last.items.length > 0 && shown < last.total ? shown : null; },
    enabled: can('hrm.pay.results.read'),
    retry: false,
  });
  // The start of the run says how many of the matched people were not taken (the server gives no names).
  const leftOut = Number(run.stageLog.find((s) => s.stage === 'created')?.leftOut ?? 0);
  if (!can('hrm.pay.results.read')) return <ErrorPanel message={t('early.denied')} />;
  if (list.isPending) return <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('early.loading')}</span></>;
  if (list.isError) {
    const denied = list.error instanceof ApiProblem && (list.error.status === 403 || list.error.status === 404);
    return <ErrorPanel message={denied ? t('early.denied') : t('early.error')} reference={list.error instanceof ApiProblem ? list.error.reference : null}
      action={denied ? undefined : <Button variant="secondary" onPress={() => { void list.refetch(); }}>{t('run.page.retry')}</Button>} />;
  }
  const items: EarlyRelease[] = list.data.pages.flatMap((p) => p.items);
  const hidden = items.some((r) => r.amount === undefined);
  const share = (r: EarlyRelease) => (r.sharePercent != null ? `${formatDecimal(String(r.sharePercent), numbers)}%` : money(r.capAmount));
  return (
    <div className="erp-stack">
      <h2 className="erp-h3">{t('early.title')}</h2>
      {leftOut > 0 && <Banner tone="warning">{t('early.leftOut', { count: formatInteger(leftOut, numbers) })}</Banner>}
      {hidden && <p className="erp-muted" role="status">{t('run.amounts.hidden')}</p>}
      {items.length === 0 ? <EmptyState title={t('early.empty')} /> : (
        <>
          <p className="erp-muted">{t('early.provisional')}</p>
          <ScrollRegion label={t('early.table')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('early.table')}</caption>
              <thead><tr>
                <th scope="col">{t('early.col.employee')}</th><th scope="col">{t('early.col.status')}</th><th scope="col">{t('early.col.date')}</th><th scope="col" className="erp-run-num">{t('early.col.share')}</th>
                {AMOUNTS.map((a) => <th key={a} scope="col" className="erp-run-num">{t(`early.col.${a}`)}</th>)}
              </tr></thead>
              <tbody>
                {items.map((r) => (
                  <tr key={r.id}>
                    <th scope="row"><bdi>{r.employeeNo ?? ''}</bdi></th>
                    <td><StatusChip status={STATUS[r.status] ?? 'draft'} label={STATUS[r.status] ? t(`early.status.${r.status}` as MessageKey) : r.status} /></td>
                    <td>{day(r.releaseDate)}</td>
                    <td className="erp-run-num">{share(r)}</td>
                    {AMOUNTS.map((a) => <td key={a} className="erp-run-num">{money(r[a])}</td>)}
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        </>
      )}
      {list.hasNextPage && <div className="erp-row"><Button variant="secondary" isDisabled={list.isFetchingNextPage} onPress={() => { void list.fetchNextPage(); }}>{t('early.more')}</Button></div>}
    </div>
  );
}
