// The payments of one pay run (slice S1.40a; FR-HRM-PAY-23, GHR-06): coverage of the run's net pay by payment lines, the dialog that makes the payment batches (a refusal is shown in the
// server's words with the people whose payment instruction is incomplete) and the run's batches with a way to each batch page. Every decision is the server's.
import { useState, type ReactNode } from 'react';
import { Link, useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, Skeleton, StatusChip, useToast } from '@erp/ui';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { formatDate, formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { accountOptions } from './payment-accounts';
import { paymentsApi, type BatchSummary, type Coverage, type InstructionProblem, type MakeBody } from '../../api/payments';
import { payRunApi } from '../../api/payruns';
import { useShell } from '../../shell/context';
import { BATCH_CHIP, BATCH_PATH, FAILED_PATH, RUNS_PATH, isDenied, useAmount, useCodeText, useRefusal, useWhen } from './payments-support';
import './payments-messages';
import './runs.css';
import { RecordPicker } from '../organization/org-record-picker';

export default function RunPaymentsPage() {
  const { id = '' } = useParams();
  const { t } = useText();
  const { can } = useShell();
  const run = useQuery({ queryKey: ['hrm', 'payrun', id], queryFn: ({ signal }) => payRunApi.summary(id, signal) });
  const coverage = useQuery({ queryKey: ['hrm', 'payments', id, 'coverage'], queryFn: ({ signal }) => paymentsApi.coverage(id, signal) });
  const batches = useQuery({ queryKey: ['hrm', 'payments', id, 'batches'], queryFn: ({ signal }) => paymentsApi.batches(id, signal) });
  useDocumentTitle(run.data ? t('payx.run.heading', { run: run.data.runNo }) : t('payx.title'));
  const back = <Link className="erp-link" to={`${RUNS_PATH}/${id}`}>{t('payx.back.run')}</Link>;
  if (!can('hrm.payment_batches.read')) return <div className="erp-page"><ErrorPanel level={1} message={t('payx.run.denied')} action={back} /></div>;
  if (coverage.isPending || batches.isPending) return <div className="erp-page"><Skeleton lines={8} /><span className="erp-visually-hidden" role="status">{t('payx.run.loading')}</span></div>;
  const failure = coverage.error ?? batches.error;
  if (failure) {
    const denied = isDenied(failure);
    return (
      <div className="erp-page">
        <ErrorPanel level={1} message={denied ? t('payx.run.denied') : t('payx.error')} reference={failure instanceof ApiProblem ? failure.reference : null}
          action={denied ? back : <Button variant="secondary" onPress={() => { void coverage.refetch(); void batches.refetch(); }}>{t('payx.retry')}</Button>} />
      </div>
    );
  }
  if (!coverage.data || !batches.data) return null;
  return <RunPayments runId={id} runNo={run.data?.runNo ?? ''} currency={run.data?.currencyCode ?? ''} coverage={coverage.data} batches={batches.data.items} back={back} />;
}

function RunPayments({ runId, runNo, currency, coverage, batches, back }: { runId: string; runNo: string; currency: string; coverage: Coverage; batches: BatchSummary[]; back: ReactNode }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { numbers } = useLocaleSettings();
  const codes = useCodeText();
  const amount = useAmount(currency);
  const [making, setMaking] = useState(false);
  const count = (n: number) => formatInteger(n, numbers);
  const mayMake = writable && can('hrm.payment_batches.create');
  return (
    <div className="erp-page">
      <PageHeader title={t('payx.run.heading', { run: runNo })} actions={back} />
      {!writable && <Banner tone="info">{t('payx.readonly')}</Banner>}
      <section aria-label={t('payx.cov.title')} className="erp-stack">
        <h2 className="erp-h3">{t('payx.cov.title')}</h2>
        <dl className="erp-run-facts">
          <dt>{t('payx.cov.net')}</dt><dd>{coverage.net == null ? <span>{t('payx.amount.hidden')}</span> : amount(coverage.net)}</dd>
          <dt>{t('payx.cov.active')}</dt><dd>{coverage.active == null ? <span>{t('payx.amount.hidden')}</span> : amount(coverage.active)}</dd>
          <dt>{t('payx.cov.covered')}</dt><dd><StatusChip status={coverage.covered ? 'approved' : 'pending'} label={coverage.covered ? t('payx.yes') : t('payx.no')} /></dd>
          <dt>{t('payx.cov.paid')}</dt><dd>{coverage.paid == null ? <span>{t('payx.amount.hidden')}</span> : amount(coverage.paid)}</dd>
          <dt>{t('payx.cov.failed')}</dt><dd>{count(coverage.failed)}</dd>
        </dl>
        <h3 className="erp-h4">{t('payx.cov.lines')}</h3>
        {Object.keys(coverage.lines).length === 0 ? <p className="erp-muted">{t('payx.none')}</p> : (
          <ul className="erp-row erp-wrap">{Object.entries(coverage.lines).map(([s, n]) => <li key={s}>{t('payx.cov.line', { status: codes.line(s), count: count(n) })}</li>)}</ul>
        )}
        {coverage.failed > 0 && <Link className="erp-link" to={`${FAILED_PATH}?runId=${runId}`}>{t('payx.cov.failed.link')}</Link>}
        {mayMake && <div className="erp-row"><Button variant="primary" onPress={() => setMaking(true)}>{t('payx.make')}</Button></div>}
      </section>
      <BatchList batches={batches} currency={currency} />
      {making && <MakeDialog runId={runId} coverage={coverage} onClose={() => setMaking(false)} />}
    </div>
  );
}

function BatchList({ batches, currency }: { batches: BatchSummary[]; currency: string }) {
  const { t } = useText();
  const navigate = useNavigate();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const codes = useCodeText();
  const amount = useAmount(currency);
  const when = useWhen();
  const day = (d: string | null) => (d ? formatDate(`${d.slice(0, 10)}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : '');
  return (
    <section aria-label={t('payx.batches.title')} className="erp-stack">
      <h2 className="erp-h3">{t('payx.batches.title')}</h2>
      {batches.length === 0 ? <EmptyState title={t('payx.batches.empty')} /> : (
        <ScrollRegion label={t('payx.batches.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('payx.batches.table')}</caption>
            <thead><tr>
              <th scope="col">{t('payx.batches.col.no')}</th><th scope="col">{t('payx.batches.col.mode')}</th><th scope="col">{t('payx.batches.col.kind')}</th><th scope="col">{t('payx.batches.col.status')}</th>
              <th scope="col">{t('payx.batches.col.lines')}</th><th scope="col">{t('payx.batches.col.total')}</th><th scope="col">{t('payx.batches.col.date')}</th>
              <th scope="col">{t('payx.batches.col.downloaded')}</th><th scope="col">{t('payx.batches.col.actions')}</th>
            </tr></thead>
            <tbody>
              {batches.map((b) => (
                <tr key={b.id}>
                  <th scope="row"><bdi>{b.batchNo}</bdi></th>
                  <td>{codes.mode(b.mode)}</td>
                  <td>{codes.kind(b.kind)}</td>
                  <td><StatusChip status={BATCH_CHIP[b.status] ?? 'info'} label={codes.batch(b.status)} /></td>
                  <td>{formatInteger(b.lineCount, numbers)}</td>
                  <td>{amount(b.totalAmount)}</td>
                  <td>{day(b.valueDate)}</td>
                  <td>{b.downloadedAt ? t('payx.batches.downloaded', { when: when(b.downloadedAt), who: b.downloadedByName ?? '' }) : ''}</td>
                  <td><Button variant="secondary" aria-label={t('payx.batches.open.aria', { no: b.batchNo })} onPress={() => { void navigate(`${BATCH_PATH}/${b.id}`); }}>{t('payx.batches.open')}</Button></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
    </section>
  );
}

const NONE = '__none';

/** Make the batches: the company bank account (chosen by name, gap part G2) for bank transfers, optional wallet account, layouts and value date. A 409 with problems lists the people to fix first. */
function MakeDialog({ runId, coverage, onClose }: { runId: string; coverage: Coverage; onClose: () => void }) {
  const { locale } = useLocaleSettings();
  const accounts = accountOptions(coverage.companyAccounts ?? [], locale);
  const layouts = (coverage.bankTemplates ?? []).map((x) => ({ id: x.id, label: `${x.code} (${x.language})` }));
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const codes = useCodeText();
  const queryClient = useQueryClient();
  const [account, setAccount] = useState('');
  const [wallet, setWallet] = useState('');
  const [template, setTemplate] = useState('');
  const [walletTemplate, setWalletTemplate] = useState('');
  const [date, setDate] = useState<CalendarDate | null>(null);
  const [problem, setProblem] = useState<{ text: string; people: InstructionProblem[] } | null>(null);
  const send = useMutation({
    mutationFn: () => {
      const body: MakeBody = {
        ...(account.trim() ? { companyBankAccountId: account.trim() } : {}), ...(wallet.trim() ? { walletBankAccountId: wallet.trim() } : {}),
        ...(template.trim() ? { templateId: template.trim() } : {}), ...(walletTemplate.trim() ? { walletTemplateId: walletTemplate.trim() } : {}), ...(date ? { valueDate: date.toString() } : {}),
      };
      return paymentsApi.make(runId, body);
    },
    onSuccess: async (answer) => {
      toast.success(answer.nothingToPay ? t('payx.make.nothing') : t('payx.make.done', { count: formatInteger(answer.items.length) }));
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'payrun', runId] });
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'payments', runId] });
      onClose();
    },
    onError: (e) => {
      const people = e instanceof ApiProblem && e.key === 'errors.hrm.payment.instructions_incomplete' && Array.isArray(e.extensions.problems) ? (e.extensions.problems as InstructionProblem[]) : [];
      setProblem({ text: refusal(e), people });
    },
  });
  return (
    <Dialog title={t('payx.make.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={onClose}>{t('payx.cancel')}</Button>
          <Button variant="primary" isPending={send.isPending} onPress={() => { setProblem(null); send.mutate(); }}>{t('payx.make.send')}</Button>
        </>
      )}>
      <div className="erp-stack">
        {problem && (
          <Banner tone="danger">
            <p>{problem.text}</p>
            {problem.people.length > 0 && (
              <ScrollRegion label={t('payx.problems.table')}>
                <table className="erp-table erp-run-table">
                  <caption>{t('payx.problems.title')}</caption>
                  <thead><tr><th scope="col">{t('payx.problems.col.employee')}</th><th scope="col">{t('payx.problems.col.problem')}</th></tr></thead>
                  <tbody>
                    {problem.people.map((p, i) => <tr key={`${p.employmentId}-${i}`}><th scope="row"><bdi>{p.employeeNo ?? p.employmentId}</bdi></th><td>{codes.problem(p.code)}</td></tr>)}
                  </tbody>
                </table>
              </ScrollRegion>
            )}
          </Banner>
        )}
        <p>{t('payx.make.intro')}</p>
        <RecordPicker label={t('payx.make.account')} help={t(accounts.length === 0 ? 'payx.make.account.none' : 'payx.make.account.help')} options={accounts} value={account || null} onChange={setAccount} />
        <RecordPicker emptyId={NONE} label={t('payx.make.wallet')} options={[{ id: NONE, label: t('payx.make.sameOrNone') }, ...accounts]} value={wallet || NONE} onChange={(v) => setWallet(v === NONE ? '' : v)} />
        <RecordPicker emptyId={NONE} label={t('payx.make.template')} options={[{ id: NONE, label: t('payx.make.template.default') }, ...layouts]} value={template || NONE} onChange={(v) => setTemplate(v === NONE ? '' : v)} />
        <RecordPicker emptyId={NONE} label={t('payx.make.walletTemplate')} options={[{ id: NONE, label: t('payx.make.template.default') }, ...layouts]} value={walletTemplate || NONE} onChange={(v) => setWalletTemplate(v === NONE ? '' : v)} />
        <DateField label={t('payx.make.date')} value={date} onChange={(v) => setDate(v ? parseDate(v.toString()) : null)} />
      </div>
    </Dialog>
  );
}
