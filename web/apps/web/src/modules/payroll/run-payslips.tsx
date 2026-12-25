// The payslips of one pay run (slice S1.40b Build items 7 and 8; FR-HRM-PAY-28, GHR-06): who has a payslip and whose notice went out, making the missing ones (or every one again, as a new version) and
// sending a notice again. Making them is a job that runs as the person who asked; the page shows the state as it is and never assumes. No amount is on this page.
import { useState } from 'react';
import { Link, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, Skeleton, StatusChip, useToast } from '@erp/ui';
import { formatDateTime, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { payRunApi } from '../../api/payruns';
import { payslipsApi, type RunSlipRow } from '../../api/payslips';
import { useShell } from '../../shell/context';
import { isDenied, useRefusal } from './payslips-support';
import './payslips-messages';

const PAGE = 100;

export default function RunPayslipsPage() {
  const { id = '' } = useParams();
  const { t } = useText();
  const { can } = useShell();
  const [offset, setOffset] = useState(0);
  const run = useQuery({ queryKey: ['hrm', 'payrun', id], queryFn: ({ signal }) => payRunApi.summary(id, signal) });
  const status = useQuery({ queryKey: ['hrm', 'run-payslips', id, offset], queryFn: ({ signal }) => payslipsApi.runStatus(id, PAGE, offset, signal), retry: false, refetchInterval: (q) => (q.state.data && q.state.data.summary.missing > 0 ? 5000 : false) });
  useDocumentTitle(run.data ? t('psl.run.heading', { run: run.data.runNo }) : t('psl.run.title'));
  const back = <Link className="erp-link" to={`/payroll/runs/${id}`}>{t('psl.run.back')}</Link>;
  if (!can('hrm.pay.payslip.read_all')) return <div className="erp-page"><ErrorPanel level={1} message={t('psl.run.denied')} action={back} /></div>;
  if (status.isPending) return <div className="erp-page"><Skeleton lines={8} /><span className="erp-visually-hidden" role="status">{t('psl.run.loading')}</span></div>;
  if (status.error) {
    return (
      <div className="erp-page">
        <ErrorPanel level={1} message={isDenied(status.error) ? t('psl.run.denied') : t('psl.run.error')} reference={status.error instanceof ApiProblem ? status.error.reference : null}
          action={isDenied(status.error) ? back : <Button variant="secondary" onPress={() => { void status.refetch(); }}>{t('psl.retry')}</Button>} />
      </div>
    );
  }
  return (
    <div className="erp-page">
      <PageHeader title={t('psl.run.heading', { run: run.data?.runNo ?? '' })} actions={back} />
      <RunSlips runId={id} data={status.data} offset={offset} onPage={setOffset} />
    </div>
  );
}

function RunSlips({ runId, data, offset, onPage }: { runId: string; data: Awaited<ReturnType<typeof payslipsApi.runStatus>>; offset: number; onPage: (n: number) => void }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [problem, setProblem] = useState<string | null>(null);
  const count = (n: number) => formatInteger(n, numbers);
  const when = (at: string | null | undefined) => (at ? formatDateTime(at, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : '');
  const refresh = () => queryClient.invalidateQueries({ queryKey: ['hrm', 'run-payslips', runId] });
  const make = useMutation({
    mutationFn: (regenerate: boolean) => payslipsApi.generate(runId, regenerate),
    onSuccess: async () => { setProblem(null); toast.success(t('psl.run.queued')); await refresh(); },
    onError: (e) => setProblem(refusal(e)),
  });
  const resend = useMutation({
    mutationFn: (id: string) => payslipsApi.resend(id),
    onSuccess: async () => { setProblem(null); toast.success(t('psl.run.resent')); await refresh(); },
    onError: (e) => setProblem(refusal(e)),
  });
  const mayMake = writable && can('hrm.pay.payslip.generate') && data.canGenerate;
  const mayResend = writable && can('hrm.pay.payslip.resend');
  const s = data.summary;
  return (
    <>
      {!writable && <Banner tone="info">{t('psl.run.readonly')}</Banner>}
      {!data.canGenerate && <Banner tone="info">{t('psl.run.notfinal')}</Banner>}
      {problem && <Banner tone="danger">{problem}</Banner>}
      <section aria-label={t('psl.run.summary')} className="erp-stack">
        <h2 className="erp-h3">{t('psl.run.summary')}</h2>
        <dl className="erp-run-facts">
          <dt>{t('psl.run.results')}</dt><dd>{count(s.results)}</dd>
          <dt>{t('psl.run.generated')}</dt><dd>{count(s.generated)}</dd>
          <dt>{t('psl.run.missing')}</dt><dd>{count(s.missing)}</dd>
          <dt>{t('psl.run.notices')}</dt><dd>{count(s.noticesQueued)}</dd>
          <dt>{t('psl.run.skipped')}</dt><dd>{count(s.noticesSkipped)}</dd>
        </dl>
        {mayMake && (
          <div className="erp-row erp-wrap">
            <Button variant="primary" isDisabled={make.isPending || s.missing === 0} onPress={() => make.mutate(false)}>{t('psl.run.make')}</Button>
            <Button variant="secondary" isDisabled={make.isPending || s.results === 0} onPress={() => make.mutate(true)}>{t('psl.run.again')}</Button>
            <Button variant="secondary" onPress={() => { void refresh(); }}>{t('psl.run.refresh')}</Button>
          </div>
        )}
        {mayMake && <p className="erp-muted">{t('psl.run.again.help')}</p>}
      </section>
      <section aria-label={t('psl.run.table')} className="erp-stack">
        {data.items.length === 0 ? <EmptyState title={t('psl.run.empty')} /> : (
          <ScrollRegion label={t('psl.run.table')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('psl.run.table')}</caption>
              <thead><tr>
                <th scope="col">{t('psl.run.col.no')}</th><th scope="col">{t('psl.run.col.slip')}</th><th scope="col">{t('psl.run.col.notice')}</th><th scope="col">{t('psl.run.col.opened')}</th>
                {mayResend && <th scope="col">{t('psl.run.col.actions')}</th>}
              </tr></thead>
              <tbody>{data.items.map((row) => <Row key={row.resultId} row={row} when={when} mayResend={mayResend} busy={resend.isPending} onResend={(id) => resend.mutate(id)} />)}</tbody>
            </table>
          </ScrollRegion>
        )}
        {(offset > 0 || data.items.length === PAGE) && (
          <div className="erp-row">
            <Button variant="secondary" isDisabled={offset === 0} onPress={() => onPage(Math.max(0, offset - PAGE))}>{'‹'}</Button>
            <Button variant="secondary" isDisabled={data.items.length < PAGE} onPress={() => onPage(offset + PAGE)}>{'›'}</Button>
          </div>
        )}
      </section>
    </>
  );
}

function Row({ row, when, mayResend, busy, onResend }: { row: RunSlipRow; when: (at: string | null | undefined) => string; mayResend: boolean; busy: boolean; onResend: (id: string) => void }) {
  const { t, server } = useText();
  const slip = row.payslip;
  const notice = row.notice;
  const chip = notice?.status === 'queued' ? 'active' : notice?.status === 'failed' ? 'blocked' : notice ? 'inactive' : 'draft';
  const label = notice ? t(`psl.notice.${notice.status}` as MessageKey) : t('psl.notice.none');
  return (
    <tr>
      <th scope="row"><bdi>{row.employeeNo}</bdi></th>
      <td>{row.payslip ? t('psl.run.version', { n: row.payslip.version }) : <span className="erp-muted">{t('psl.run.none')}</span>}</td>
      <td>
        <StatusChip status={chip} label={label} />
        {notice?.reason && <span className="erp-muted"> {server(notice.reason) ?? ''}</span>}
        {notice && <span className="erp-muted"> {when(notice.at)}</span>}
      </td>
      <td>{when(row.payslip?.readAt)}</td>
      {mayResend && (
        <td>{slip && <Button variant="secondary" aria-label={t('psl.run.resend.aria', { no: row.employeeNo })} isDisabled={busy} onPress={() => onResend(slip.id)}>{t('psl.run.resend')}</Button>}</td>
      )}
    </tr>
  );
}
