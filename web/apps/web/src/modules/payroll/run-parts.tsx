// The parts of the payroll run page (slice S1.38c Build item 11): flags with their resolve actions, the variance report with the drill-down to the trace, the review document and the
// stage log. Each part reads its own answer and has its own loading, empty, error and permission-denied state. Amounts shown are the server's (salary class: a part the person may not read says so).
import { lazy, Suspense, useState } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, useToast } from '@erp/ui';
import { formatDate, formatDateTime, formatInteger, formatDecimal, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { payRunApi, type ClaimsLeftOut, type FlagChoice, type FlagItem, type RunSummary, type VarianceEmployee } from '../../api/payruns';
import { useShell } from '../../shell/context';
import { approvalPermission, isApprovalFlag, isBlockingFlag, isWarningFlag, OUTSIDE, useCodeText, useMoney, useRefusal } from './run-support';
import './runs-messages';
import './runs.css';

// S1.36b: the income tax of a result in plain words, loaded with the trace (its texts are a lazy catalogue of their own).
const TaxExplained = lazy(() => import('./tax-explain'));

const ALL = 'all';
const PAGE = 100;
const denied = (e: unknown) => e instanceof ApiProblem && e.status === 403;

function Failed({ error, deniedText, retry }: { error: unknown; deniedText: string; retry: () => void }) {
  const { t } = useText();
  const isDenied = denied(error);
  return (
    <ErrorPanel message={isDenied ? deniedText : t('run.page.error')} reference={error instanceof ApiProblem ? error.reference : null}
      action={isDenied ? undefined : <Button variant="secondary" onPress={retry}>{t('run.page.retry')}</Button>} />
  );
}

/** Claims that wait for this month although the run leaves the person out (R-3539): each kind with what can be done about it. */
function LeftOutClaims({ claims }: { claims: ClaimsLeftOut }) {
  const { t } = useText();
  const benefit = claims.items.filter((c) => c.source === 'benefit_claim');
  const expense = claims.items.filter((c) => c.source !== 'benefit_claim');
  const hidden = claims.total - claims.items.length;
  return (
    <Banner tone="warning" title={t('run.leftOut.title')}>
      <p>{t('run.leftOut.text')}</p>
      <ul>
        {benefit.map((c) => <li key={c.claimNo}>{t('run.leftOut.benefit', { claim: c.claimNo, employee: c.employeeNo })}</li>)}
        {expense.map((c) => <li key={c.claimNo}>{t('run.leftOut.expense', { claim: c.claimNo, employee: c.employeeNo })}</li>)}
      </ul>
      {benefit.length > 0 && <p>{t('run.leftOut.move')}</p>}
      {expense.length > 0 && <p>{t('run.leftOut.noMove')}</p>}
      {hidden > 0 && <p>{t('run.leftOut.hidden', { count: hidden })}</p>}
    </Banner>
  );
}

// ---------------------------------------------------------------------------------------------------------------- flags
export function FlagsPart({ run, onChanged }: { run: RunSummary; onChanged: () => Promise<unknown> }) {
  const { t } = useText();
  const codes = useCodeText();
  const { can, writable } = useShell();
  const { numbers, locale, timeZone } = useLocaleSettings();
  const day = (d: string) => formatDate(`${d}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
  const [flag, setFlag] = useState(ALL);
  const [acting, setActing] = useState<{ action: FlagChoice; item: FlagItem } | null>(null);
  const flags = useQuery({ queryKey: ['hrm', 'payrun', run.id, 'flags', flag, run.rowVersion, run.status], queryFn: ({ signal }) => payRunApi.flags(run.id, flag === ALL ? null : flag, signal) });
  const mayResolve = writable && can('hrm.pay.run') && ['calculated', 'validated'].includes(run.status);
  const mayAccept = mayResolve && can('hrm.pay.flags.accept');
  if (flags.isPending) return <Skeleton lines={5} />;
  if (flags.isError) return <Failed error={flags.error} deniedText={t('run.flags.denied')} retry={() => { void flags.refetch(); }} />;
  const data = flags.data;
  const options = [{ id: ALL, label: t('run.flags.filter.all') }, ...Object.entries(data.counts).filter(([, n]) => n.raised > 0 || n.accepted > 0).map(([code, n]) => ({ id: code, label: `${codes.flag(code)} (${formatInteger(n.raised, numbers)})` }))];
  return (
    <div className="erp-stack">
      <h2 className="erp-h3">{t('run.flags.title')}</h2>
      <p role="status">{t('run.flags.summary', { blocking: formatInteger(data.blocking, numbers), excluded: formatInteger(data.excluded, numbers) })}</p>
      {data.claimsLeftOut && data.claimsLeftOut.total > 0 && <LeftOutClaims claims={data.claimsLeftOut} />}
      <SelectField label={t('run.flags.filter')} options={options} value={flag} onChange={setFlag} />
      {data.items.length === 0 ? <EmptyState title={t('run.flags.empty')} /> : (
        <ScrollRegion label={t('run.flags.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('run.flags.table')}</caption>
            <thead><tr><th scope="col">{t('run.flags.col.employee')}</th><th scope="col">{t('run.flags.col.flags')}</th><th scope="col">{t('run.flags.col.actions')}</th></tr></thead>
            <tbody>
              {data.items.map((item) => (
                <tr key={item.employmentId}>
                  <th scope="row"><bdi>{item.employeeNo ?? item.employmentId}</bdi></th>
                  <td>
                    <ul className="erp-row erp-wrap">
                      {item.excludedAs && <li><StatusChip status="on_hold" label={`${codes.flag(item.excludedAs)} · ${t('run.flags.excluded')}`} /></li>}
                      {item.open.map((f) => <li key={f}><StatusChip status={isBlockingFlag(f) ? 'blocked' : 'pending'} label={`${codes.flag(f)} · ${isBlockingFlag(f) ? t('run.flags.blocking') : isApprovalFlag(f) ? t('run.flags.approval') : t('run.flags.warning')}`} /></li>)}
                      {(item.approved ?? []).map((f) => <li key={`p-${f}`}><StatusChip status="approved" label={`${codes.flag(f)} · ${t('run.flags.approved')}`} /></li>)}
                      {item.accepted.map((f) => <li key={`a-${f}`}><StatusChip status="approved" label={`${codes.flag(f)} · ${t('run.flags.accepted')}`} /></li>)}
                    </ul>
                    {item.taxWordParts && item.taxWordParts.length > 0 && <p>{t('run.flags.taxWord', { parts: item.taxWordParts.join(', ') })}</p>}
                    {item.lockedMonths?.map((m) => <p key={m.start}>{t('run.flags.lockedMonth', { from: day(m.start), to: day(m.end) })}</p>)}
                  </td>
                  <td>
                    <div className="erp-row erp-wrap">
                      {mayResolve && item.status !== 'excluded' && <Button variant="secondary" aria-label={t('run.flags.act.aria', { action: t('run.flags.act.exclude'), employee: item.employeeNo ?? '' })} onPress={() => setActing({ action: 'exclude', item })}>{t('run.flags.act.exclude')}</Button>}
                      {mayResolve && item.status === 'excluded' && <Button variant="secondary" aria-label={t('run.flags.act.aria', { action: t('run.flags.act.include'), employee: item.employeeNo ?? '' })} onPress={() => setActing({ action: 'include', item })}>{t('run.flags.act.include')}</Button>}
                      {writable && ['calculated', 'validated'].includes(run.status) && item.open.some((f) => isApprovalFlag(f) && can(approvalPermission(f) ?? '')) && <Button variant="secondary" aria-label={t('run.flags.act.aria', { action: t('run.flags.act.approve'), employee: item.employeeNo ?? '' })} onPress={() => setActing({ action: 'approve', item })}>{t('run.flags.act.approve')}</Button>}
                      {mayAccept && item.open.some(isWarningFlag) && <Button variant="secondary" aria-label={t('run.flags.act.aria', { action: t('run.flags.act.accept'), employee: item.employeeNo ?? '' })} onPress={() => setActing({ action: 'accept', item })}>{t('run.flags.act.accept')}</Button>}
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {data.outside && data.outside.total > 0 && (
        <section className="erp-stack" aria-labelledby="erp-run-outside">
          <h3 id="erp-run-outside" className="erp-h4">{codes.flag(OUTSIDE)}</h3>
          <p>{t('run.flags.outside', { count: formatInteger(data.outside.total, numbers) })}</p>
          <ul className="erp-stack">
            {data.outside.items.map((p) => (
              <li key={p.employmentId} className="erp-row erp-wrap">
                <bdi>{p.employeeNo}</bdi>
                {p.hasSalary && <StatusChip status="pending" label={t('run.flags.outside.salary')} />}
                {mayAccept && <Button variant="secondary" aria-label={t('run.flags.act.aria', { action: t('run.flags.act.accept'), employee: p.employeeNo })}
                  onPress={() => setActing({ action: 'accept', item: { ...p, status: '', flags: [OUTSIDE], open: [OUTSIDE], accepted: [], blocking: false, excludedAs: null } })}>{t('run.flags.act.accept')}</Button>}
              </li>
            ))}
          </ul>
        </section>
      )}
      {acting && <ResolveDialog run={run} {...acting} onClose={() => setActing(null)} onDone={async () => { setActing(null); await flags.refetch(); await onChanged(); }} />}
    </div>
  );
}

function ResolveDialog({ run, action, item, onClose, onDone }: { run: RunSummary; action: FlagChoice; item: FlagItem; onClose: () => void; onDone: () => Promise<void> }) {
  const { t } = useText();
  const toast = useToast();
  const codes = useCodeText();
  const refusal = useRefusal();
  const { numbers } = useLocaleSettings();
  // S1.54b: approve picks among the approval flags and is sent as accept of that flag; accept picks among the warnings.
  const picking = action === 'accept' || action === 'approve';
  const warnings = item.open.filter(action === 'approve' ? isApprovalFlag : isWarningFlag);
  const [reason, setReason] = useState('');
  const [picked, setPicked] = useState<string>(warnings[0] ?? '');
  const [problem, setProblem] = useState<string | null>(null);
  const send = useMutation({
    mutationFn: () => payRunApi.resolve(run.id, { action: action === 'approve' ? 'accept' : action, employmentIds: [item.employmentId], reason: reason.trim(), ...(picking ? { flag: picked } : {}) }),
    onSuccess: async (answer) => { toast.success(t('run.flags.done', { count: formatInteger((answer as { employeeCount?: number }).employeeCount ?? 0, numbers) })); await onDone(); },
    onError: (e) => setProblem(refusal(e)),
  });
  const label = t(`run.flags.act.${action}` as MessageKey);
  return (
    <Dialog title={t('run.flags.reason.title', { action: label, employee: item.employeeNo ?? '' })} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={onClose}>{t('run.cancel')}</Button>
          <Button variant="primary" isPending={send.isPending} isDisabled={reason.trim().length === 0 || (picking && !picked)} onPress={() => send.mutate()}>{t('run.flags.confirm')}</Button>
        </>
      )}>
      <div className="erp-stack">
        {problem && <Banner tone="danger">{problem}</Banner>}
        <p>{t((picked === OUTSIDE ? 'run.flags.reason.outside' : `run.flags.reason.${action}`) as MessageKey)}</p>
        {picking && <SelectField label={t(action === 'approve' ? 'run.flags.approvalPick' : 'run.flags.flagPick')} options={warnings.map((f) => ({ id: f, label: codes.flag(f) }))} value={picked} onChange={setPicked} />}
        <TextAreaField label={t('run.flags.reason')} help={t('run.flags.reason.help')} value={reason} onChange={setReason} maxLength={500} isRequired />
      </div>
    </Dialog>
  );
}

// ---------------------------------------------------------------------------------------------------------------- variance
export function VariancePart({ run }: { run: RunSummary }) {
  const { t } = useText();
  const codes = useCodeText();
  const money = useMoney(run.currencyCode);
  const { can } = useShell();
  const { numbers } = useLocaleSettings();
  const [limit, setLimit] = useState(PAGE);
  const [trace, setTrace] = useState<VarianceEmployee | null>(null);
  const variance = useQuery({ queryKey: ['hrm', 'payrun', run.id, 'variance', limit, run.rowVersion, run.status], queryFn: ({ signal }) => payRunApi.variance(run.id, limit, signal) });
  if (variance.isPending) return <Skeleton lines={5} />;
  if (variance.isError) return <Failed error={variance.error} deniedText={t('run.variance.denied')} retry={() => { void variance.refetch(); }} />;
  const v = variance.data;
  const pct = (p: number | null | undefined) => (p === null || p === undefined ? '—' : `${formatDecimal(String(p), numbers, 1)}%`);
  // S1.82b (CR-201): what this month's run takes off for early payments, per person and in total; the nets compared are those before it (R-2177).
  const early = v.employees.some((e) => e.alreadyPaid);
  const changed = v.employees.filter((e) => e.alreadyPaid || e.difference !== 0 || e.components.some((c) => c.current !== c.previous) || e.causes.length > 0);
  return (
    <div className="erp-stack">
      <h2 className="erp-h3">{t('run.variance.title')}</h2>
      {!v.compareTo ? <p className="erp-muted" role="status">{t('run.variance.none')}</p> : <p>{t('run.variance.compare', { run: v.compareTo.runNo })}</p>}
      {v.earlyPaid && (
        <>
          <p>{t('early.variance.mine', { amount: money(v.earlyPaid.alreadyPaid) })}</p>
          <ScrollRegion label={t('early.variance.col')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('early.variance.col')}</caption>
              <thead><tr><th scope="col">{t('run.variance.col.employee')}</th><th scope="col" className="erp-run-num">{t('early.variance.col')}</th></tr></thead>
              <tbody>{v.earlyPaid.employees.map((e) => <tr key={e.employmentId}><th scope="row"><bdi>{e.employeeNo ?? e.employmentId}</bdi></th><td className="erp-run-num">{money(e.alreadyPaid)}</td></tr>)}</tbody>
            </table>
          </ScrollRegion>
          {v.earlyPaid.total > v.earlyPaid.employees.length && (
            <div className="erp-row erp-wrap">
              <span className="erp-muted">{t('run.variance.showing', { shown: formatInteger(v.earlyPaid.employees.length, numbers), total: formatInteger(v.earlyPaid.total, numbers) })}</span>
              {limit < 1000 && <Button variant="secondary" onPress={() => setLimit(limit + PAGE)}>{t('run.variance.more')}</Button>}
            </div>
          )}
        </>
      )}
      {v.totals && <p role="status">{t('run.variance.totals', { net: money(v.totals.net), previous: money(v.totals.previousNet), difference: money(v.totals.difference), percent: pct(v.totals.percent) })}</p>}
      {v.totals?.alreadyPaid ? <p>{t('early.variance.mine', { amount: money(v.totals.alreadyPaid) })}</p> : null}
      {v.compareTo && changed.length === 0 ? <EmptyState title={t('run.variance.empty')} /> : changed.length > 0 && (
        <ScrollRegion label={t('run.variance.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('run.variance.table')}</caption>
            <thead>
              <tr>
                <th scope="col">{t('run.variance.col.employee')}</th><th scope="col" className="erp-run-num">{t('run.variance.col.net')}</th><th scope="col" className="erp-run-num">{t('run.variance.col.previous')}</th>
                <th scope="col" className="erp-run-num">{t('run.variance.col.difference')}</th><th scope="col" className="erp-run-num">{t('run.variance.col.percent')}</th>
                {early && <th scope="col" className="erp-run-num">{t('early.variance.col')}</th>}
                <th scope="col">{t('run.variance.col.causes')}</th><th scope="col">{t('run.variance.col.trace')}</th>
              </tr>
            </thead>
            <tbody>
              {changed.map((e) => (
                <tr key={e.employmentId}>
                  <th scope="row"><bdi>{e.employeeNo ?? e.employmentId}</bdi></th>
                  <td className="erp-run-num">{money(e.net)}</td><td className="erp-run-num">{money(e.previousNet)}</td><td className="erp-run-num">{money(e.difference)}</td><td className="erp-run-num">{pct(e.percent)}</td>
                  {early && <td className="erp-run-num">{money(e.alreadyPaid)}</td>}
                  <td>{e.causes.map((c) => codes.cause(c)).join(' · ')}</td>
                  <td>{e.resultId && can('hrm.pay.trace.read') && <Button variant="secondary" aria-label={t('run.variance.trace.aria', { employee: e.employeeNo ?? '' })} onPress={() => setTrace(e)}>{t('run.variance.trace')}</Button>}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {v.total > v.employees.length && (
        <div className="erp-row erp-wrap">
          <span className="erp-muted">{t('run.variance.showing', { shown: formatInteger(v.employees.length, numbers), total: formatInteger(v.total, numbers) })}</span>
          <Button variant="secondary" onPress={() => setLimit(limit + PAGE)}>{t('run.variance.more')}</Button>
        </div>
      )}
      {trace && <TraceDialog employee={trace} currency={v.currencyCode} onClose={() => setTrace(null)} />}
    </div>
  );
}

/** The working of one result (the S1.35 trace): the engine's steps in order, the engine version and the fingerprint. It holds salary data, so the server refuses it without that field class. */
function TraceDialog({ employee, currency, onClose }: { employee: VarianceEmployee; currency: string; onClose: () => void }) {
  const { t } = useText();
  const trace = useQuery({ queryKey: ['hrm', 'paytrace', employee.resultId], queryFn: ({ signal }) => payRunApi.trace(employee.resultId ?? '', signal), enabled: employee.resultId !== null, retry: false });
  const steps = ((trace.data?.trace as { steps?: { component: string | null; step: string; text: string }[] } | undefined)?.steps) ?? [];
  return (
    <Dialog title={t('run.trace.title', { employee: employee.employeeNo ?? '' })} isOpen onOpenChange={(open) => { if (!open) onClose(); }} drawer
      actions={(close) => <Button variant="secondary" onPress={close}>{t('run.close.dialog')}</Button>}>
      <div className="erp-stack">
        {trace.isPending && <Skeleton lines={5} />}
        {trace.isError && <Failed error={trace.error} deniedText={t('run.trace.denied')} retry={() => { void trace.refetch(); }} />}
        {trace.data && (
          <>
            <p className="erp-muted">{t('run.trace.engine', { version: trace.data.engineVersion })}</p>
            <h3 className="erp-h4">{t('run.trace.steps')}</h3>
            <ScrollRegion label={t('run.trace.steps')}>
              <ol className="erp-run-trace">{steps.map((s, i) => <li key={`${s.step}-${i}`}><bdi>{s.component ?? s.step}</bdi>: {s.text}</li>)}</ol>
            </ScrollRegion>
            <p className="erp-muted"><bdi>{t('run.trace.hash', { hash: trace.data.traceHash.slice(0, 16) })}</bdi></p>
          </>
        )}
        {employee.resultId && <Suspense fallback={<Skeleton lines={3} />}><TaxExplained resultId={employee.resultId} currency={currency} /></Suspense>}
      </div>
    </Dialog>
  );
}

// ---------------------------------------------------------------------------------------------------------------- review
export function ReviewPart({ run }: { run: RunSummary }) {
  const { t } = useText();
  const money = useMoney(run.currencyCode);
  const { locale, timeZone, numbers } = useLocaleSettings();
  const sent = ['in_review', 'approved', 'locked', 'paid', 'posted', 'closed'].includes(run.status) || run.stageLog.some((s) => s.stage === 'in_review');
  const review = useQuery({ queryKey: ['hrm', 'payrun', run.id, 'review', run.status], queryFn: ({ signal }) => payRunApi.reviewDocument(run.id, signal), enabled: sent, retry: false });
  if (!sent) return <EmptyState title={t('run.review.doc.none')} />;
  if (review.isPending) return <Skeleton lines={4} />;
  if (review.isError) {
    if (review.error instanceof ApiProblem && review.error.status === 409) return <EmptyState title={t('run.review.doc.none')} />;
    return <Failed error={review.error} deniedText={t('run.page.denied')} retry={() => { void review.refetch(); }} />;
  }
  const r = review.data;
  const doc = (r.document ?? {}) as { warningsOpen?: number; accepted?: number; resultsFingerprint?: string; alreadyPaid?: number; preparersPaid?: unknown[] };
  return (
    <div className="erp-stack">
      <h2 className="erp-h3">{t('run.review.doc.title')}</h2>
      <p>{r.dualApproval ? t('run.review.doc.dual') : t('run.review.doc.single')}</p>
      {r.reviewedAt && <p>{t('run.review.doc.reviewedAt', { at: formatDateTime(r.reviewedAt, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) })}</p>}
      {doc.warningsOpen !== undefined && <p>{t('run.review.doc.warnings', { count: formatInteger(doc.warningsOpen, numbers), accepted: formatInteger(doc.accepted ?? 0, numbers) })}</p>}
      {doc.alreadyPaid ? <p>{t('early.variance.total', { amount: money(doc.alreadyPaid) })}</p> : null}
      {doc.preparersPaid?.length ? <Banner tone="warning">{t('early.review.preparerPaid')}</Banner> : null}
      {doc.resultsFingerprint && <p className="erp-muted"><bdi>{t('run.review.doc.fingerprint', { hash: doc.resultsFingerprint.slice(0, 16) })}</bdi></p>}
    </div>
  );
}

// ---------------------------------------------------------------------------------------------------------------- stage log
export function LogPart({ run }: { run: RunSummary }) {
  const { t, server } = useText();
  const codes = useCodeText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const entries = run.stageLog.filter((s) => !['lane_done', 'sweep'].includes(s.stage));
  if (entries.length === 0) return <EmptyState title={t('run.log.empty')} />;
  return (
    <div className="erp-stack">
      <h2 className="erp-h3">{t('run.log.title')}</h2>
      <ScrollRegion label={t('run.log.table')}>
        <table className="erp-table erp-run-table">
          <caption className="erp-visually-hidden">{t('run.log.table')}</caption>
          <thead><tr><th scope="col">{t('run.log.col.stage')}</th><th scope="col">{t('run.log.col.time')}</th><th scope="col">{t('run.log.col.reason')}</th></tr></thead>
          <tbody>
            {entries.map((s, i) => (
              <tr key={`${s.stage}-${s.at ?? ''}-${i}`}>
                <th scope="row">{codes.stage(s.stage)}</th>
                <td>{s.at ? formatDateTime(s.at, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : ''}</td>
                <td>{typeof s.reason === 'string' ? (s.reason.startsWith('errors.') ? server(s.reason) ?? s.reason : s.reason) : ''}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </ScrollRegion>
    </div>
  );
}
