// The queue of failed payments (slice S1.40a; FR-HRM-PAY-25, GHR-06): every payment line the bank could not make, with its reason and whether the employee's account was corrected since,
// and a link to its batch where it is paid again. Optional filter by run (`?runId=`).
import { useState } from 'react';
import { Link, useSearchParams } from 'react-router';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, Skeleton, StatusChip } from '@erp/ui';
import { formatDecimal, formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { paymentsApi } from '../../api/payments';
import { useShell } from '../../shell/context';
import { BATCH_PATH, isDenied, useCodeText, useWhen } from './payments-support';
import './payments-messages';
import './runs.css';

const PAGE = 100;

export default function FailedPaymentsPage() {
  const { t } = useText();
  const { can } = useShell();
  const { numbers } = useLocaleSettings();
  const [params] = useSearchParams();
  const runId = params.get('runId');
  const [limit, setLimit] = useState(PAGE);
  const codes = useCodeText();
  const when = useWhen();
  const queue = useQuery({ queryKey: ['hrm', 'payments', 'failed', runId, limit], queryFn: ({ signal }) => paymentsApi.failed(runId, limit, 0, signal) });
  useDocumentTitle(t('payx.failed.title'));
  if (!can('hrm.payment_batches.read')) return <div className="erp-page"><ErrorPanel level={1} message={t('payx.failed.denied')} /></div>;
  if (queue.isPending) return <div className="erp-page"><Skeleton lines={6} /><span className="erp-visually-hidden" role="status">{t('payx.failed.loading')}</span></div>;
  if (queue.isError) {
    const denied = isDenied(queue.error);
    return (
      <div className="erp-page">
        <ErrorPanel level={1} message={denied ? t('payx.failed.denied') : t('payx.error')} reference={queue.error instanceof ApiProblem ? queue.error.reference : null}
          action={denied ? undefined : <Button variant="secondary" onPress={() => { void queue.refetch(); }}>{t('payx.retry')}</Button>} />
      </div>
    );
  }
  const { items, total } = queue.data;
  const hasAmounts = items.some((i) => i.amount !== undefined);
  return (
    <div className="erp-page">
      <PageHeader title={t('payx.failed.title')} description={t('payx.failed.description')} />
      {items.length === 0 ? <EmptyState title={t('payx.failed.empty')} /> : (
        <>
          <ScrollRegion label={t('payx.failed.table')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('payx.failed.table')}</caption>
              <thead><tr>
                <th scope="col">{t('payx.failed.col.reference')}</th><th scope="col">{t('payx.failed.col.employee')}</th><th scope="col">{t('payx.failed.col.reason')}</th><th scope="col">{t('payx.failed.col.at')}</th>
                {hasAmounts && <th scope="col">{t('payx.failed.col.amount')}</th>}<th scope="col">{t('payx.failed.col.account')}</th><th scope="col">{t('payx.failed.col.batch')}</th>
              </tr></thead>
              <tbody>
                {items.map((i) => (
                  <tr key={i.lineId}>
                    <th scope="row"><bdi>{i.reference}</bdi></th>
                    <td><bdi>{i.employeeNo ?? i.employmentId}</bdi></td>
                    <td>{i.reason ?? ''}{i.bankReference ? <> <bdi className="erp-muted">({i.bankReference})</bdi></> : null}</td>
                    <td>{when(i.failedAt)}</td>
                    {hasAmounts && <td>{i.amount === undefined || i.amount === null ? <span aria-label={t('payx.amount.hidden')}>—</span> : <bdi>{formatDecimal(String(i.amount), numbers)}</bdi>}</td>}
                    <td><StatusChip status={i.accountCorrected ? 'approved' : 'pending'} label={i.accountCorrected ? t('payx.failed.corrected') : t('payx.failed.corrected.no')} /></td>
                    <td><Link className="erp-link" aria-label={t('payx.failed.batch.aria', { no: i.batchNo })} to={`${BATCH_PATH}/${i.batchId}`}><bdi>{i.batchNo}</bdi></Link> <span className="erp-muted">{codes.mode(i.mode)}</span></td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
          <p className="erp-muted" role="status">{t('payx.failed.shown', { shown: formatInteger(items.length, numbers), total: formatInteger(total, numbers) })}</p>
          {items.length < total && <div className="erp-row"><Button variant="secondary" onPress={() => setLimit((n) => n + PAGE)}>{t('payx.failed.more')}</Button></div>}
        </>
      )}
    </div>
  );
}
