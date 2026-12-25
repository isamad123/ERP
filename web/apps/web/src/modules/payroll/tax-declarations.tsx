// The verifier's side of tax declarations (slice S1.36b Build item 8; FR-HRM-PAY-19, GHR-06, FR-XM-32): the queue (sent for verification first) and one declaration with its lines and proof
// files. Each pending line is verified (at most the declared amount; a reason when less) or rejected (with a reason) by someone other than the employee; the request itself is then finished in
// Approvals (document type hrm.tax_declaration), where the server refuses it while a line is pending. Amounts the person may not read are hidden by the server and said so here.
import { useState } from 'react';
import { Link, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, TextAreaField, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { PROOF_OWNER } from '../../api/attendance-requests';
import { taxApi, type Declaration, type DeclarationLine } from '../../api/tax';
import { useShell } from '../../shell/context';
import { compareDecimal, countOf, isDecimal } from './tax-model';
import { FileList, StatusOf, TAX_PATH, UnitsOf, declarationPath, isDenied, useAmount, useDates, useTaxRefusal } from './tax-support';
import './tax-messages';
import './tax.css';

const PAGE_SIZE = 50;
const STATUSES = ['submitted', 'draft', 'verified', 'rejected'] as const;
const ALL = 'all';

export function QueueTab() {
  const { t } = useText();
  const dates = useDates();
  const [status, setStatus] = useState<string>('submitted');
  const [page, setPage] = useState(1);
  const queue = useQuery({
    queryKey: ['hrm', 'tax', 'queue', status, page],
    queryFn: ({ signal }) => taxApi.queue({ ...(status === ALL ? {} : { status }), page, pageSize: PAGE_SIZE }, signal),
  });
  const pages = queue.data ? Math.max(1, Math.ceil(queue.data.total / PAGE_SIZE)) : 1;
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('tax.queue.help')}</p>
      <SelectField label={t('tax.queue.status')} options={[...STATUSES.map((s) => ({ id: s, label: t(`tax.status.${s}` as MessageKey) })), { id: ALL, label: t('tax.queue.all') }]} value={status}
        onChange={(s) => { setStatus(s); setPage(1); }} />
      {queue.isPending && <><Skeleton lines={5} /><span className="erp-visually-hidden" role="status">{t('tax.loading')}</span></>}
      {queue.isError && (
        <ErrorPanel message={isDenied(queue.error) ? t('tax.queue.denied') : t('tax.queue.error')} reference={queue.error instanceof ApiProblem ? queue.error.reference : null}
          action={isDenied(queue.error) ? undefined : <Button variant="secondary" onPress={() => { void queue.refetch(); }}>{t('tax.retry')}</Button>} />
      )}
      {queue.data && (queue.data.items.length === 0 ? <EmptyState title={t('tax.queue.empty')} /> : (
        <ScrollRegion label={t('tax.queue.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('tax.queue.table')}</caption>
            <thead><tr>
              <th scope="col">{t('tax.col.employee')}</th><th scope="col">{t('tax.col.year')}</th><th scope="col">{t('tax.col.status')}</th><th scope="col">{t('tax.col.submittedAt')}</th>
              <th scope="col">{t('tax.col.lines')}</th><th scope="col"><span className="erp-visually-hidden">{t('tax.queue.open')}</span></th>
            </tr></thead>
            <tbody>
              {queue.data.items.map((d) => (
                <tr key={d.id}>
                  <th scope="row"><bdi>{d.employeeNo ?? d.employmentId}</bdi></th>
                  <td>{dates.year(d.taxYear)}</td>
                  <td><StatusOf status={d.status} /></td>
                  <td>{dates.at(d.submittedAt)}</td>
                  <td>{t('tax.counts', { verified: dates.count(d.verified), rejected: dates.count(d.rejected), pending: dates.count(d.pending) })}</td>
                  <td><Link className="erp-link" to={declarationPath(d.id)} aria-label={t('tax.queue.open.aria', { employee: d.employeeNo ?? '', year: dates.year(d.taxYear) })}>{t('tax.queue.open')}</Link></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      ))}
      {queue.data && queue.data.total > PAGE_SIZE && (
        <div className="erp-row erp-wrap">
          <Button variant="secondary" isDisabled={page <= 1} onPress={() => setPage(page - 1)}>{t('tax.page.previous')}</Button>
          <span role="status">{t('tax.page.of', { page: dates.count(page), pages: dates.count(pages) })}</span>
          <Button variant="secondary" isDisabled={page >= pages} onPress={() => setPage(page + 1)}>{t('tax.page.next')}</Button>
        </div>
      )}
    </div>
  );
}

/** One declaration (the queue's "Open" and the approval's link): lines, proof files and the decisions of pending lines. */
export function DeclarationPage() {
  const { id = '' } = useParams();
  const { t } = useText();
  const dates = useDates();
  useDocumentTitle(t('tax.decl.title'));
  const key = ['hrm', 'tax', 'declaration', id];
  const view = useQuery({ queryKey: key, queryFn: ({ signal }) => taxApi.declaration(id, signal), retry: false });
  const crumbs = [{ label: t('tax.title'), href: TAX_PATH }, { label: t('tax.decl.title') }];
  if (view.isPending) return <div className="erp-page"><PageHeader title={t('tax.decl.title')} breadcrumbs={crumbs} /><Skeleton lines={6} /><span className="erp-visually-hidden" role="status">{t('tax.loading')}</span></div>;
  if (view.isError) {
    const gone = view.error instanceof ApiProblem && view.error.status === 404;
    return (
      <div className="erp-page">
        <PageHeader title={t('tax.decl.title')} breadcrumbs={crumbs} />
        {gone ? <EmptyState title={t('tax.decl.gone')} /> : (
          <ErrorPanel message={isDenied(view.error) ? t('tax.queue.denied') : t('tax.decl.error')} reference={view.error instanceof ApiProblem ? view.error.reference : null}
            action={isDenied(view.error) ? undefined : <Button variant="secondary" onPress={() => { void view.refetch(); }}>{t('tax.retry')}</Button>} />
        )}
      </div>
    );
  }
  const d = view.data;
  const pending = d.lines.filter((l) => l.status === 'pending').length;
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('tax.decl.heading', { employee: d.employeeNo ?? '', year: dates.year(d.taxYear) })} breadcrumbs={crumbs} actions={<StatusOf status={d.status} />} />
      <dl className="erp-run-facts">
        <dt>{t('tax.col.employee')}</dt><dd><bdi>{d.employeeNo ?? ''}</bdi></dd>
        <dt>{t('tax.col.year')}</dt><dd>{dates.year(d.taxYear)}</dd>
        <dt>{t('tax.col.submittedAt')}</dt><dd>{dates.at(d.submittedAt)}</dd>
        <dt>{t('tax.col.decidedAt')}</dt><dd>{dates.at(d.decidedAt)}</dd>
      </dl>
      {d.amountsShown === false && <Banner tone="info">{t('tax.decl.amountsHidden')}</Banner>}
      {d.rejectReason && <Banner tone="warning" title={t('tax.my.rejected')}>{d.rejectReason}</Banner>}
      <Lines declaration={d} queryKey={key} />
      {d.status === 'submitted' && pending === 0 && (
        <Banner tone="success" title={t('tax.decl.allDecided')}>
          <p>{t('tax.decl.finish')}</p>
          <Link className="erp-link" to="/approvals">{t('tax.decl.toApprovals')}</Link>
        </Banner>
      )}
      {d.status === 'submitted' && pending > 0 && d.canDecide && <p className="erp-muted" role="status">{t('tax.decl.pendingLeft', { count: pending })}</p>}
      {d.status === 'submitted' && !d.canDecide && <p className="erp-muted" role="status">{t('tax.decl.cannotDecide')}</p>}
    </div>
  );
}

function Lines({ declaration, queryKey }: { declaration: Declaration; queryKey: string[] }) {
  const { t } = useText();
  const amount = useAmount();
  const { writable } = useShell();
  const [deciding, setDeciding] = useState<{ line: DeclarationLine; decision: 'verify' | 'reject' } | null>(null);
  const mayDecide = writable && declaration.canDecide === true;
  if (declaration.lines.length === 0) return <EmptyState title={t('tax.decl.noLines')} />;
  return (
    <>
      <ScrollRegion label={t('tax.decl.lines')}>
        <table className="erp-table erp-run-table">
          <caption>{t('tax.decl.lines')}</caption>
          <thead><tr>
            <th scope="col">{t('tax.col.kind')}</th><th scope="col" className="erp-run-num">{t('tax.col.declared')}</th><th scope="col" className="erp-run-num">{t('tax.col.verified')}</th>
            <th scope="col">{t('tax.col.status')}</th><th scope="col">{t('tax.col.reason')}</th><th scope="col">{t('tax.col.proof')}</th>
            {mayDecide && <th scope="col">{t('tax.col.actions')}</th>}
          </tr></thead>
          <tbody>
            {declaration.lines.map((l) => (
              <tr key={l.id}>
                <th scope="row"><bdi>{l.kind}</bdi><UnitsOf line={l} /></th>
                <td className="erp-run-num">{amount(l.declaredAmount)}</td>
                <td className="erp-run-num">{l.status === 'verified' ? amount(l.verifiedAmount) : '—'}</td>
                <td><StatusOf status={l.status} /></td>
                <td>{l.reason ?? '—'}</td>
                <td><FileList owner={PROOF_OWNER.tax} ownerId={declaration.id} ids={l.fileIds} /></td>
                {mayDecide && (
                  <td>
                    {l.status === 'pending' && (
                      <div className="erp-row erp-wrap">
                        <Button variant="primary" aria-label={t('tax.decide.verify.aria', { kind: l.kind })} onPress={() => setDeciding({ line: l, decision: 'verify' })}>{t('tax.decide.verify')}</Button>
                        <Button variant="secondary" aria-label={t('tax.decide.reject.aria', { kind: l.kind })} onPress={() => setDeciding({ line: l, decision: 'reject' })}>{t('tax.decide.reject')}</Button>
                      </div>
                    )}
                  </td>
                )}
              </tr>
            ))}
          </tbody>
        </table>
      </ScrollRegion>
      {deciding && <DecideDialog declarationId={declaration.id} line={deciding.line} decision={deciding.decision} queryKey={queryKey} onClose={() => setDeciding(null)} />}
    </>
  );
}

function DecideDialog({ declarationId, line, decision, queryKey, onClose }: { declarationId: string; line: DeclarationLine; decision: 'verify' | 'reject'; queryKey: string[]; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useTaxRefusal();
  const amount = useAmount();
  const dates = useDates();
  const [verified, setVerified] = useState(line.declaredAmount ?? '');
  // S1.54c G3: a line that declared a count is verified with a count, never above the declared one (a reason when below).
  const declaredUnits = line.declaredUnits ?? null;
  const [units, setUnits] = useState(declaredUnits == null ? '' : String(declaredUnits));
  const verifiedUnits = declaredUnits == null ? null : countOf(units, 0, declaredUnits);
  const unitsBad = decision === 'verify' && declaredUnits != null && verifiedUnits === null;
  const [reason, setReason] = useState('');
  const [shown, setShown] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const declared = line.declaredAmount ?? '0';
  const amountBad = decision === 'verify' && (!isDecimal(verified) || compareDecimal(verified, declared) > 0);
  const less = decision === 'verify' && ((isDecimal(verified) && compareDecimal(verified, declared) < 0) || (declaredUnits != null && verifiedUnits != null && verifiedUnits < declaredUnits));
  const reasonNeeded = decision === 'reject' || less;
  const reasonBad = reasonNeeded && reason.trim() === '';
  const decide = useMutation({
    mutationFn: () => taxApi.decide(declarationId, line.id, decision === 'verify'
      ? { decision, verifiedAmount: verified.trim(), ...(verifiedUnits === null ? {} : { verifiedUnits }), ...(reason.trim() ? { reason: reason.trim() } : {}) }
      : { decision, reason: reason.trim() }),
    onSuccess: async (view) => {
      queryClient.setQueryData(queryKey, view);
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'tax', 'queue'] });
      toast.success(decision === 'verify' ? t('tax.decide.verified') : t('tax.decide.rejected'));
      onClose();
    },
    onError: (e) => setProblem(refusal(e)),
  });
  const send = () => { setShown(true); if (!amountBad && !unitsBad && !reasonBad) decide.mutate(); };
  return (
    <Dialog title={decision === 'verify' ? t('tax.decide.verify.title', { kind: line.kind }) : t('tax.decide.reject.title', { kind: line.kind })} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('tax.cancel')}</Button>
          <Button variant="primary" isPending={decide.isPending} onPress={send}>{decision === 'verify' ? t('tax.decide.verify') : t('tax.decide.reject')}</Button>
        </>
      )}>
      <div className="erp-stack">
        <p>{t('tax.decide.declared', { amount: amount(line.declaredAmount) })}</p>
        {decision === 'verify' && (
          <TextField label={t('tax.decide.amount')} isRequired isCode inputMode="text" maxLength={20} value={verified} onChange={setVerified}
            help={t('tax.decide.amount.help')} error={shown && amountBad ? t('tax.decide.err.amount') : null} />
        )}
        {decision === 'verify' && declaredUnits != null && (
          <TextField label={t('tax.decide.units')} isRequired isCode inputMode="numeric" maxLength={2} value={units} onChange={setUnits}
            help={t('tax.decide.units.help', { declared: dates.count(declaredUnits) })} error={shown && unitsBad ? t('tax.decide.err.units', { declared: dates.count(declaredUnits) }) : null} />
        )}
        <TextAreaField label={t('tax.decide.reason')} isRequired={reasonNeeded} value={reason} onChange={setReason} maxLength={500}
          help={decision === 'verify' ? t('tax.decide.reason.help') : undefined} error={shown && reasonBad ? t('tax.decide.err.reason') : null} />
        {problem && <Banner tone="danger">{problem}</Banner>}
      </div>
    </Dialog>
  );
}
