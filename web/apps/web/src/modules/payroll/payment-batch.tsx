// One payment batch (slice S1.40a; FR-HRM-PAY-23 to PAY-25, GHR-06): header, the checks and their findings, the bank file download (with its checksum), cancelling, the lines with the
// account shown in full only on request, the manual marks of cheque and cash lines, the bank's reply, payments made without a file of the bank, and paying again. Every decision is the server's; the page refreshes after each.
import { useState } from 'react';
import { Link, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, ErrorPanel, PageHeader, ScrollRegion, Skeleton, StatusChip, TextAreaField, useToast } from '@erp/ui';
import { formatDate, formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { accountOptions } from './payment-accounts';
import { paymentsApi, type BatchDetail, type BatchSummary, type DownloadAnswer, type ValidationResult } from '../../api/payments';
import { useShell } from '../../shell/context';
import { ConfirmPart, PayAgain, RepliesAlone } from './payment-again';
import { LinesPart, ReplyPart } from './payment-parts';
import { BATCH_CHIP, FILE_MODES, isDenied, runPaymentsPath, useAmount, useCodeText, useRefusal, useWhen } from './payments-support';
import './payments-messages';
import './runs.css';

const PAGE = 100;

export default function PaymentBatchPage() {
  const { id = '' } = useParams();
  const { t } = useText();
  const { can } = useShell();
  const [limit, setLimit] = useState(PAGE);
  const detail = useQuery({ queryKey: ['hrm', 'payment-batch', id, limit], queryFn: ({ signal }) => paymentsApi.detail(id, limit, 0, signal) });
  useDocumentTitle(detail.data ? t('payx.batch.heading', { no: detail.data.batch.batchNo }) : t('payx.title'));
  if (!can('hrm.payment_batches.read')) return <div className="erp-page"><ErrorPanel level={1} message={t('payx.batch.denied')} /></div>;
  if (detail.isPending) return <div className="erp-page"><Skeleton lines={8} /><span className="erp-visually-hidden" role="status">{t('payx.batch.loading')}</span></div>;
  if (detail.isError) {
    const denied = isDenied(detail.error);
    return (
      <div className="erp-page">
        <ErrorPanel level={1} message={denied ? t('payx.batch.denied') : t('payx.error')} reference={detail.error instanceof ApiProblem ? detail.error.reference : null}
          action={denied ? undefined : <Button variant="secondary" onPress={() => { void detail.refetch(); }}>{t('payx.retry')}</Button>} />
      </div>
    );
  }
  return <Batch data={detail.data} onMore={() => setLimit((n) => n + PAGE)} />;
}

function Batch({ data, onMore }: { data: BatchDetail; onMore: () => void }) {
  const { batch } = data;
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const codes = useCodeText();
  const when = useWhen();
  // The company's account by name rather than its internal number (gap part G2); the same answer the run's payments page reads.
  const coverage = useQuery({ queryKey: ['hrm', 'payments', batch.payRunId, 'coverage'], queryFn: ({ signal }) => paymentsApi.coverage(batch.payRunId, signal), retry: false });
  const { locale, timeZone, numbers } = useLocaleSettings();
  const account = accountOptions(coverage.data?.companyAccounts ?? [], locale).find((x) => x.id === batch.companyBankAccountId)?.label;
  const queryClient = useQueryClient();
  const { can, writable } = useShell();
  const amount = useAmount(batch.currencyCode);
  const [checked, setChecked] = useState<ValidationResult | null>(null);
  const [downloaded, setDownloaded] = useState<DownloadAnswer | null>(null);
  const [problem, setProblem] = useState<{ text: string; items: ValidationResult['items'] } | null>(null);
  const [cancelling, setCancelling] = useState(false);
  const refresh = () => queryClient.invalidateQueries({ queryKey: ['hrm', 'payment-batch', batch.id] });
  const validation = checked ?? data.validation;
  const open = batch.status !== 'cancelled';
  const mayCreate = writable && can('hrm.payment_batches.create') && open;
  const mayDownload = writable && can('hrm.pay.bankfile.download') && open && FILE_MODES.has(batch.mode);
  const validate = useMutation({
    mutationFn: () => paymentsApi.validate(batch.id),
    onSuccess: async (answer) => { setChecked(answer); setProblem(null); await refresh(); },
    onError: (e) => setProblem({ text: refusal(e), items: [] }),
  });
  const download = useMutation({
    mutationFn: async () => {
      const answer = await paymentsApi.download(batch.id);
      const blob = await paymentsApi.fileBytes(answer.fileId);
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = `${batch.batchNo}.txt`;
      document.body.appendChild(link);
      link.click();
      link.remove();
      URL.revokeObjectURL(url);
      return answer;
    },
    onSuccess: async (answer) => { setDownloaded(answer); setProblem(null); toast.success(t('payx.download.done')); await refresh(); },
    onError: (e) => {
      const items = e instanceof ApiProblem && Array.isArray(e.extensions.items) ? (e.extensions.items as ValidationResult['items']) : [];
      setProblem({ text: refusal(e), items });
    },
  });
  const day = (d: string | null) => (d ? formatDate(`${d.slice(0, 10)}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : '—');
  return (
    <div className="erp-page">
      <PageHeader title={t('payx.batch.heading', { no: batch.batchNo })} actions={<Link className="erp-link" to={runPaymentsPath(batch.payRunId)}>{t('payx.batch.openRun')}</Link>} />
      <div className="erp-row erp-wrap"><StatusChip status={BATCH_CHIP[batch.status] ?? 'info'} label={codes.batch(batch.status)} /></div>
      {!writable && <Banner tone="info">{t('payx.readonly')}</Banner>}
      {batch.status === 'cancelled' && <Banner tone="warning">{t('payx.batch.cancelled', { reason: batch.cancelReason ?? '' })}</Banner>}
      {problem && (
        <Banner tone="danger">
          <p>{problem.text}</p>
          {problem.items.length > 0 && <><p>{t('payx.download.blocked')}</p><ul>{problem.items.map((i, k) => <li key={`${i.code}-${k}`}>{codes.code(i.code)}</li>)}</ul></>}
        </Banner>
      )}
      <section aria-label={t('payx.batch.facts')} className="erp-stack">
        <dl className="erp-run-facts">
          <dt>{t('payx.batch.mode')}</dt><dd>{codes.mode(batch.mode)}</dd>
          <dt>{t('payx.batch.kind')}</dt><dd>{codes.kind(batch.kind)}</dd>
          <dt>{t('payx.batch.lines')}</dt><dd>{formatInteger(batch.lineCount, numbers)}</dd>
          <dt>{t('payx.batch.total')}</dt><dd>{amount(batch.totalAmount)}</dd>
          <dt>{t('payx.batch.date')}</dt><dd>{day(batch.valueDate)}</dd>
          {batch.companyBankAccountId && account && <><dt>{t('payx.batch.account')}</dt><dd><bdi>{account}</bdi></dd></>}
        </dl>
        <div className="erp-row erp-wrap">
          {mayCreate && <Button variant="secondary" isPending={validate.isPending} onPress={() => validate.mutate()}>{t('payx.validate')}</Button>}
          {mayDownload && <Button variant="primary" isPending={download.isPending} onPress={() => download.mutate()}>{t('payx.download')}</Button>}
          {mayCreate && batch.status !== 'paid' && !batch.downloadedAt && <Button variant="secondary" onPress={() => setCancelling(true)}>{t('payx.cancel.button')}</Button>}
        </div>
        <FileFacts batch={batch} fresh={downloaded} when={when} />
      </section>
      {validation && <ValidationPart result={validation} />}
      <LinesPart data={data} onChanged={refresh} onMore={onMore} />
      <ReplyPart batch={batch} answer={data.confirm?.answer} onChanged={refresh} />
      <RepliesAlone data={data} />
      <ConfirmPart data={data} onChanged={refresh} />
      <PayAgain data={data} onChanged={refresh} />
      {cancelling && <CancelDialog batch={batch} onClose={() => setCancelling(false)} onDone={async () => { setCancelling(false); toast.success(t('payx.cancel.done')); await refresh(); }} />}
    </div>
  );
}

/** What is known of the bank file: the checksum (to compare with what the bank received) and who downloaded it first. */
function FileFacts({ batch, fresh, when }: { batch: BatchSummary; fresh: DownloadAnswer | null; when: (at: string | null | undefined) => string }) {
  const { t } = useText();
  const checksum = fresh?.checksum ?? batch.fileChecksum;
  const at = fresh?.downloadedAt ?? batch.downloadedAt;
  const by = batch.downloadedByName;
  if (!checksum && !at) return null;
  return (
    <div className="erp-stack" role="status">
      {at && <p>{t('payx.download.by', { when: when(at), who: by ?? '' })}</p>}
      {fresh && <p className="erp-muted">{fresh.first ? t('payx.download.first') : t('payx.download.again')}</p>}
      {checksum && <p>{t('payx.download.checksum')}: <span className="erp-code"><bdi>{checksum}</bdi></span></p>}
    </div>
  );
}

/** The result of the checks: passed or not, and each finding as words with its line number. */
function ValidationPart({ result }: { result: ValidationResult }) {
  const { t } = useText();
  const codes = useCodeText();
  const when = useWhen();
  const { numbers } = useLocaleSettings();
  const passed = result.passed ?? result.blocking === 0;
  return (
    <section aria-label={t('payx.validate.title')} className="erp-stack">
      <h2 className="erp-h3">{t('payx.validate.title')}</h2>
      <Banner tone={passed ? 'success' : 'warning'}>{passed ? t('payx.validate.passed') : t('payx.validate.failed', { blocking: formatInteger(result.blocking, numbers), warnings: formatInteger(result.warnings, numbers) })}</Banner>
      {result.at && <p className="erp-muted">{t('payx.validate.at', { when: when(result.at) })}</p>}
      {result.items.length > 0 && (
        <ScrollRegion label={t('payx.validate.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('payx.validate.table')}</caption>
            <thead><tr><th scope="col">{t('payx.validate.col.code')}</th><th scope="col">{t('payx.validate.col.line')}</th><th scope="col">{t('payx.validate.col.kind')}</th></tr></thead>
            <tbody>
              {result.items.map((i, k) => (
                <tr key={`${i.code}-${i.lineNo ?? 'x'}-${k}`}>
                  <th scope="row">{codes.code(i.code)}</th>
                  <td>{i.lineNo === null || i.lineNo === undefined ? t('payx.validate.whole') : formatInteger(i.lineNo, numbers)}</td>
                  <td><StatusChip status={i.blocking ? 'blocked' : 'pending'} label={i.blocking ? t('payx.validate.blocking') : t('payx.validate.warning')} /></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
    </section>
  );
}

function CancelDialog({ batch, onClose, onDone }: { batch: BatchSummary; onClose: () => void; onDone: () => Promise<void> }) {
  const { t } = useText();
  const refusal = useRefusal();
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const send = useMutation({ mutationFn: () => paymentsApi.cancel(batch.id, reason.trim()), onSuccess: onDone, onError: (e) => setProblem(refusal(e)) });
  return (
    <Dialog title={t('payx.cancel.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={onClose}>{t('payx.close')}</Button>
          <Button variant="primary" isPending={send.isPending} isDisabled={reason.trim().length === 0} onPress={() => send.mutate()}>{t('payx.cancel.confirm')}</Button>
        </>
      )}>
      <div className="erp-stack">
        {problem && <Banner tone="danger">{problem}</Banner>}
        <p>{t(batch.kind === 'repayment' ? 'payx.cancel.help.again' : 'payx.cancel.help')}</p>
        <TextAreaField label={t('payx.cancel.reason')} value={reason} onChange={setReason} maxLength={500} isRequired />
      </div>
    </Dialog>
  );
}
