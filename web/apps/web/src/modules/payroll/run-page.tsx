// The payroll run page (slice S1.38c Build items 11 and 12; FR-HRM-PAY-10 to PAY-15, PAY-33, GHR-06, FR-XM-32): the stage bar, totals and counts, the calculation's progress (failed lanes are
// said, R-324), the actions each person may take at each stage, and the flags, variance, review and stage log parts. Every action is the server's decision: the page shows what it answered
// (a refusal in the server's words with the facts it sent), refreshes from the summary afterwards and never assumes a stage. Paid, posted and close wait for the payment and journal
// slices (R-337): their honest state is shown, nothing is pretended. Amounts are salary-class: absent from the answer means not allowed, and the page says so.
import { useState, type ReactNode } from 'react';
import { Link, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, ErrorPanel, PageHeader, Skeleton, StatusChip, Tabs, TextAreaField, useToast } from '@erp/ui';
import { formatInteger, formatDecimal, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { payApi } from '../../api/pay';
import { payRunApi, type RunSummary } from '../../api/payruns';
import { useShell } from '../../shell/context';
import { RunJournal, JOURNAL_STATUSES } from './run-journal';
import { FlagsPart, LogPart, ReviewPart, VariancePart } from './run-parts';
import { CancelRunButton, HoldsReversalsPart } from './run-offcycle';
import { EarlyReleasesPart } from './payroll-early';
import { useDay, useOffCycleCodes } from './offcycle-support';
import { RUNS_PATH, RUN_CHIP, STAGES, useCodeText, useMoney, useRefusal } from './run-support';
import './pay-messages';
import './runs-messages';
import './runs.css';

type Dialogue = 'review' | 'reopen' | 'close' | null;
/** What the last lock, reopen or close answered: kept on the page until the person acts again. */
interface Outcome { tone: 'danger' | 'info' | 'success' | 'warning'; text: string; lines?: string[]; link?: { to: string; text: string } }

export default function RunPage() {
  const { id = '' } = useParams();
  const { t } = useText();
  const queryClient = useQueryClient();
  const key = ['hrm', 'payrun', id];
  const summary = useQuery({
    queryKey: key,
    queryFn: ({ signal }) => payRunApi.summary(id, signal),
    refetchInterval: (q) => (q.state.data?.calculation?.running ? 3000 : false),
  });
  const refresh = () => queryClient.invalidateQueries({ queryKey: ['hrm', 'payrun', id] });
  useDocumentTitle(summary.data ? t('run.heading', { run: summary.data.runNo }) : t('run.title'));
  if (summary.isPending) return <div className="erp-page"><Skeleton lines={8} /><span className="erp-visually-hidden" role="status">{t('run.page.loading')}</span></div>;
  if (summary.isError) {
    const denied = summary.error instanceof ApiProblem && (summary.error.status === 403 || summary.error.status === 404);
    return (
      <div className="erp-page">
        <ErrorPanel level={1} message={denied ? t('run.page.denied') : t('run.page.error')}
          reference={summary.error instanceof ApiProblem ? summary.error.reference : null}
          action={denied ? <Link className="erp-link" to={RUNS_PATH}>{t('run.back')}</Link> : <Button variant="secondary" onPress={() => { void summary.refetch(); }}>{t('run.page.retry')}</Button>} />
      </div>
    );
  }
  return <Run run={summary.data} refresh={refresh} />;
}

function Run({ run, refresh }: { run: RunSummary; refresh: () => Promise<unknown> }) {
  const { t, server } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const money = useMoney(run.currencyCode);
  const codes = useCodeText();
  const offCycle = useOffCycleCodes();
  const { numbers } = useLocaleSettings();
  const { can, writable } = useShell();
  const [dialogue, setDialogue] = useState<Dialogue>(null);
  const [outcome, setOutcome] = useState<Outcome | null>(null);
  const early = run.kind === 'early_salary';
  const [tab, setTab] = useState(early ? 'early' : 'flags');
  const [fresh, setFresh] = useState(false);
  const [openItems, setOpenItems] = useState<OpenItems | null>(null);
  const canRun = writable && can('hrm.pay.run');
  const groups = useQuery({ queryKey: ['hrm', 'pay', 'groups'], queryFn: () => payApi.groups() });
  const calendar = useQuery({ queryKey: ['hrm', 'pay', 'calendar', run.payGroupId, null], queryFn: () => payApi.calendar(run.payGroupId, null) });
  const group = groups.data?.items.find((g) => g.id === run.payGroupId);
  const period = calendar.data?.items.find((p) => p.id === run.payPeriodId);
  const status = run.status;
  const stageIndex = STAGES.indexOf(status as (typeof STAGES)[number]);
  const hasAmounts = run.totalNet !== undefined;
  const lanesFailed = run.calculation?.lanes.filter((l) => l.status === 'failed' || l.status === 'dead') ?? [];
  const count = (n: number) => formatInteger(n, numbers);

  const act = useMutation({
    mutationFn: async (what: 'calculate' | 'recalculate' | 'cancelCalc' | 'validate' | 'lock') => {
      switch (what) {
        case 'calculate': return payRunApi.calculate(run.id, null);
        case 'recalculate': return payRunApi.recalculate(run.id, fresh, null);
        case 'cancelCalc': return payRunApi.cancelCalculation(run.id);
        case 'validate': return payRunApi.validate(run.id);
        default: return payRunApi.lock(run.id);
      }
    },
    onSuccess: async (answer, what) => {
      setOutcome(null);
      if (what === 'validate') {
        const blocking = (answer as { blocking?: number }).blocking ?? 0;
        if ((answer as { passed?: boolean }).passed === false) setOutcome({ tone: 'warning', text: t('run.action.done.validate.blocked', { count: count(blocking) }) });
        else toast.success(t('run.action.done.validate'));
        setTab('flags');
      } else {
        toast.success(t(`run.action.done.${what === 'cancelCalc' ? 'cancelCalc' : what}` as MessageKey));
      }
      await refresh();
    },
    onError: async (error, what) => {
      const open = what === 'calculate' || what === 'recalculate' ? openItemsOf(error, what) : null;
      if (open) { setOutcome(null); setOpenItems(open); return; }
      setOutcome(what === 'lock' ? lockRefusal(error) : { tone: 'danger', text: refusal(error) });
      await refresh();
    },
  });

  /** A refused lock: the key says why, and the facts the server sent say how much (the run may be back at calculated). */
  function lockRefusal(error: unknown): Outcome {
    if (!(error instanceof ApiProblem)) return { tone: 'danger', text: refusal(error) };
    const x = error.extensions;
    const text = server(error.key) ?? refusal(error);
    const lines: string[] = [];
    if (typeof x.pendingInputs === 'number' && x.pendingInputs > 0) lines.push(t('run.lock.pending', { count: count(x.pendingInputs) }));
    if (typeof x.blocking === 'number' && x.blocking > 0) lines.push(t('run.lock.blocking', { count: count(x.blocking) }));
    if (typeof x.yearToDateChanged === 'number' && x.yearToDateChanged > 0 && Array.isArray(x.employeeNumbers)) lines.push(t('run.lock.yearToDate', { count: count(x.yearToDateChanged), numbers: x.employeeNumbers.slice(0, 20).join(', ') + (x.yearToDateChanged > 20 ? ' …' : '') }));
    const cause = error.key.replace('errors.hrm.pay.run.', '');
    if (cause === 'inputs_waiting') return { tone: 'warning', text, link: { to: '/payroll/inputs', text: t('nav.payInputs' as MessageKey) }, ...(typeof x.employees === 'number' && Array.isArray(x.employeeNumbers) ? { lines: [t('run.lock.inputsWaiting', { count: x.employees, numbers: x.employeeNumbers.slice(0, 20).join(', ') + (x.employees > 20 ? ' …' : '') })] } : {}) };
    if (cause === 'not_live') return { tone: 'danger', text, link: { to: '/setup', text: t('run.lock.notLive.link') } };
    if (['changed_since_approval', 'blocking_at_lock', 'inputs_since_calculation', 'retro_changed', 'loan_changed', 'year_to_date_changed'].includes(cause)) {
      return { tone: 'warning', text: `${t('run.lock.sentBack')} ${text}`, lines: [...lines, t(`run.lock.sentBack.next.${cause}` as MessageKey)] };
    }
    return { tone: 'danger', text, lines };
  }

  const actions: ReactNode[] = [];
  const press = (what: Parameters<typeof act.mutate>[0], label: string, variant: 'primary' | 'secondary' = 'primary') => (
    <Button key={what} variant={variant} isPending={act.isPending && act.variables === what} isDisabled={act.isPending} onPress={() => act.mutate(what)}>{label}</Button>
  );
  if (canRun) {
    if (status === 'created' || status === 'inputs_imported') actions.push(press('calculate', t('run.action.calculate')));
    if (run.calculation?.running) actions.push(press('cancelCalc', t('run.action.cancelCalc'), 'secondary'));
    if (status === 'calculated') actions.push(press('validate', t('run.action.validate')));
    if (status === 'calculated' || status === 'validated') actions.push(press('recalculate', fresh ? t('run.action.recalculate.fresh') : t('run.action.recalculate'), 'secondary'));
    if (status === 'validated') actions.push(<Button key="review" variant="primary" onPress={() => setDialogue('review')}>{t('run.action.review')}</Button>);
    if (status === 'approved') actions.push(press('lock', t('run.action.lock')));
  }
  if (run.kind !== 'regular') actions.push(<CancelRunButton key="cancelRun" run={run} onDone={refresh} />);
  if (writable && can('hrm.pay.run.reopen') && !early && status === 'locked') actions.push(<Button key="reopen" variant="secondary" onPress={() => setDialogue('reopen')}>{t('run.action.reopen')}</Button>);
  if (writable && can('hrm.pay.run.close') && ['locked', 'paid', 'posted'].includes(status)) actions.push(<Button key="close" variant="secondary" onPress={() => setDialogue('close')}>{t('run.action.close')}</Button>);

  const lastLog = run.stageLog.at(-1);
  return (
    <div className="erp-page">
      <PageHeader title={t('run.heading', { run: run.runNo })} description={[group?.code, period ? `${period.periodNo}` : null].filter(Boolean).join(' · ')}
        actions={<>{['locked', 'paid', 'posted', 'closed'].includes(status) && can('hrm.payment_batches.read') && <Link className="erp-link" to={`${RUNS_PATH}/${run.id}/payments`}>{t('run.payments.link')}</Link>}{['locked', 'paid', 'posted', 'closed'].includes(status) && can('hrm.pay.payslip.read_all') && <Link className="erp-link" to={`${RUNS_PATH}/${run.id}/payslips`}>{t('run.payslips.link')}</Link>}<Link className="erp-link" to={RUNS_PATH}>{t('run.back')}</Link></>} />
      <div className="erp-row erp-wrap">
        <StatusChip status={RUN_CHIP[status] ?? 'info'} label={t('run.status.label', { status: codes.stage(status) })} />
        <StatusChip status={run.kind === 'regular' ? 'draft' : 'info'} label={t('ofc.run.kind', { kind: offCycle.kind(run.kind) })} />
        <span className="erp-muted">{t('run.currency')}: <bdi>{run.currencyCode}</bdi></span>
        {lastLog && ['lock_refused', 'reopen_requested', 'reopened'].includes(lastLog.stage) && <span className="erp-muted">{codes.stage(lastLog.stage)}</span>}
      </div>

      <nav aria-label={t('run.stages')}>
        <ol className="erp-row erp-wrap erp-stage-bar">
          {STAGES.map((stage, i) => {
            const current = stage === status;
            const done = stageIndex > i;
            return (
              <li key={stage} {...(current ? { 'aria-current': 'step' as const } : {})}>
                <StatusChip status={current ? 'info' : done ? 'approved' : 'draft'} label={current ? `${codes.stage(stage)} (${t('run.stage.current')})` : codes.stage(stage)} />
              </li>
            );
          })}
        </ol>
      </nav>

      {!writable && <Banner tone="info">{t('run.action.readonly')}</Banner>}
      {outcome && (
        <Banner tone={outcome.tone}>
          <p>{outcome.text}</p>
          {outcome.lines && <ul>{outcome.lines.map((l) => <li key={l}>{l}</li>)}</ul>}
          {outcome.link && <Link className="erp-link" to={outcome.link.to}>{outcome.link.text}</Link>}
        </Banner>
      )}
      {status === 'in_review' && (
        <Banner tone="info" action={<Link className="erp-link" to="/approvals">{t('run.waiting.review.link')}</Link>}>{t('run.waiting.review')}</Banner>
      )}

      <section aria-label={t('run.actions')} className="erp-stack">
        {actions.length > 0 && <div className="erp-row erp-wrap">{actions}</div>}
        {canRun && (status === 'calculated' || status === 'validated') && <CheckboxField label={t('run.action.recalculate.fresh')} isSelected={fresh} onChange={setFresh} />}
      </section>

      {run.calculation && (
        <section aria-label={t('run.progress.title')} className="erp-stack">
          <h2 className="erp-h3">{t('run.progress.title')}</h2>
          <p role="status">{t('run.progress.text', { done: count(run.calculation.employees - run.calculation.waiting), total: count(run.calculation.employees), percent: `${formatDecimal(String(run.calculation.percent), numbers, 1)}%` })}</p>
          {run.calculation.running && <p className="erp-muted">{t('run.progress.running')}</p>}
          {lanesFailed.length > 0 && (
            <Banner tone="danger">
              <p>{t('run.progress.lanes.failed', { count: count(lanesFailed.length) })}</p>
              <ul>{lanesFailed.filter((l) => l.error).map((l) => <li key={l.jobRunId}>{t('run.progress.lane.error', { error: server(l.error ?? '') ?? l.error ?? '' })}</li>)}</ul>
            </Banner>
          )}
        </section>
      )}

      <section aria-label={t('run.totals')} className="erp-stack">
        <h2 className="erp-h3">{t('run.totals')}</h2>
        {hasAmounts ? (
          <dl className="erp-run-facts">
            {run.totalGross !== undefined && run.totalGross !== null && <><dt>{t('run.total.gross')}</dt><dd>{money(run.totalGross)}</dd></>}
            {run.totalNet !== undefined && run.totalNet !== null && <><dt>{t('run.total.net')}</dt><dd>{money(run.totalNet)}</dd></>}
            {run.totalEmployer !== undefined && run.totalEmployer !== null && <><dt>{t('run.total.employer')}</dt><dd>{money(run.totalEmployer)}</dd></>}
          </dl>
        ) : <p className="erp-muted" role="status">{t('run.amounts.hidden')}</p>}
        <p>{t('run.employees.count', { count: count(run.employeeCount ?? 0) })}</p>
        {status === 'calculated' && run.employeeCount === 0 && !run.calculation?.running && <Banner tone="warning">{t('run.employees.nobody')}</Banner>}
        <ul className="erp-row erp-wrap">
          {Object.entries(run.employees).map(([s, n]) => <li key={s}>{t('run.employees.status', { status: statusText(t, s), count: count(n) })}</li>)}
        </ul>
        {run.incomplete && run.incomplete.length > 0 && (
          <div className="erp-stack">
            <h3 className="erp-h4">{t('run.incomplete.title')}</h3>
            <p className="erp-muted">{t('run.incomplete.help')}</p>
            <ul>{run.incomplete.map((e) => <li key={e.employmentId}>{e.problems.map((p) => server(p.key) ?? p.key).join(' · ')}{e.problems.some((p) => p.subject) ? ` (${e.problems.map((p) => p.subject).filter(Boolean).join(', ')})` : ''}</li>)}</ul>
          </div>
        )}
        {run.notEligible && run.notEligible.length > 0 && <p className="erp-muted">{t('run.notEligible.title')}: {count(run.notEligible.length)}</p>}
      </section>

      {JOURNAL_STATUSES.includes(status) && can('hrm.pay.journal.read') && <RunJournal runId={run.id} currency={run.currencyCode} refresh={refresh} />}

      {early && <Banner tone="info">{t('early.run.note')}</Banner>}

      <Tabs label={t('run.tab.label')} selectedKey={tab} onSelectionChange={setTab} tabs={[
        ...(early ? [{ id: 'early', title: t('early.tab'), content: <EarlyReleasesPart run={run} /> }] : []),
        { id: 'flags', title: t('run.tab.flags'), content: <FlagsPart run={run} onChanged={refresh} /> },
        { id: 'variance', title: t('run.tab.variance'), content: <VariancePart run={run} /> },
        { id: 'review', title: t('run.tab.review'), content: <ReviewPart run={run} /> },
        { id: 'holds', title: t(early ? 'ofc.run.reversals' : 'ofc.run.tab'), content: <HoldsReversalsPart run={run} onChanged={refresh} /> },
        { id: 'log', title: t('run.tab.log'), content: <LogPart run={run} /> },
      ]} />

      {openItems && <OpenItemsDialog open={openItems} send={(reason) => (openItems.what === 'calculate' ? payRunApi.calculate(run.id, reason) : payRunApi.recalculate(run.id, fresh, reason))} onClose={() => setOpenItems(null)}
        onDone={async () => { toast.success(t(`run.action.done.${openItems.what}`)); setOpenItems(null); setOutcome(null); await refresh(); }} />}
      {dialogue === 'review' && <ReviewDialog run={run} onClose={() => setDialogue(null)} onDone={async () => { setDialogue(null); toast.success(t('run.action.done.review')); setTab('review'); await refresh(); }} />}
      {dialogue === 'reopen' && <ReopenDialog run={run} onClose={() => setDialogue(null)} onOutcome={async (o) => { setDialogue(null); setOutcome(o); await refresh(); }} />}
      {dialogue === 'close' && <CloseDialog run={run} onClose={() => setDialogue(null)} onOutcome={async (o) => { setDialogue(null); setOutcome(o); await refresh(); }} />}
    </div>
  );
}

function statusText(t: ReturnType<typeof useText>['t'], status: string): string {
  return ['calculated', 'error', 'excluded', 'held', 'pending', 'included', 'cancelled'].includes(status) ? t(`run.employee.status.${status}` as MessageKey) : status;
}

interface OpenItems { what: 'calculate' | 'recalculate'; days: number; exceptions: number; waiting: number; /** A final settlement: only the days of its people, up to this one (G24). */ through?: string }

/** A calculation the server refused because the attendance of the period is not finished (FR-XM-26), with the numbers it sent. */
function openItemsOf(error: unknown, what: OpenItems['what']): OpenItems | null {
  if (!(error instanceof ApiProblem) || error.key !== 'errors.hrm.attendance.lock.open_items') return null;
  const lock = error.extensions.lock as { unprocessedDays?: number; openExceptions?: number; waitingRequests?: number; personThrough?: string } | undefined;
  return { what, days: lock?.unprocessedDays ?? 0, exceptions: lock?.openExceptions ?? 0, waiting: lock?.waitingRequests ?? 0, through: lock?.personThrough };
}

/** The calculation locks the attendance and leave of the period: with something open there, the person says why it is locked all the same, or finishes the attendance first (R-2420). */
function OpenItemsDialog({ open, send, onClose, onDone }: { open: OpenItems; send: (reason: string) => Promise<unknown>; onClose: () => void; onDone: () => Promise<void> }) {
  const { t } = useText();
  const refusal = useRefusal();
  const { numbers } = useLocaleSettings();
  const day = useDay();
  const { can } = useShell();
  const [reason, setReason] = useState('');
  const [missing, setMissing] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const act = useMutation({ mutationFn: () => send(reason.trim()), onSuccess: onDone, onError: (e) => setProblem(refusal(e)) });
  const submit = () => { setMissing(!reason.trim()); if (reason.trim()) act.mutate(); };
  return (
    <Dialog title={t('run.open.title')} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={onClose}>{t('run.cancel')}</Button>
          <Button variant="primary" isPending={act.isPending} onPress={submit}>{t('run.open.accept')}</Button>
        </>
      )}>
      <div className="erp-stack">
        {problem && <Banner tone="danger">{problem}</Banner>}
        <ul>
          {open.days > 0 && <li>{t('run.open.days', { count: formatInteger(open.days, numbers) })}</li>}
          {open.exceptions > 0 && <li>{t('run.open.exceptions', { count: formatInteger(open.exceptions, numbers) })}</li>}
          {open.waiting > 0 && <li>{t('run.open.waiting', { count: formatInteger(open.waiting, numbers) })}</li>}
        </ul>
        <p>{open.through ? t('run.open.explain.leaver', { day: day(open.through) }) : t('run.open.explain')}</p>
        {can('hrm.attendance_periods.read') && <Link className="erp-link" to="/time/periods">{t('run.open.link')}</Link>}
        <TextAreaField label={t('run.flags.reason')} help={t('run.open.reason.help')} isRequired value={reason} onChange={setReason} maxLength={1000} error={missing ? t('run.open.reason.missing') : null} />
      </div>
    </Dialog>
  );
}

function ReviewDialog({ run, onClose, onDone }: { run: RunSummary; onClose: () => void; onDone: () => Promise<void> }) {
  const { t } = useText();
  const refusal = useRefusal();
  const [comment, setComment] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const send = useMutation({ mutationFn: () => payRunApi.review(run.id, comment), onSuccess: onDone, onError: (e) => setProblem(refusal(e)) });
  return (
    <Dialog title={t('run.review.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={onClose}>{t('run.cancel')}</Button>
          <Button variant="primary" isPending={send.isPending} onPress={() => send.mutate()}>{t('run.review.send')}</Button>
        </>
      )}>
      <div className="erp-stack">
        {problem && <Banner tone="danger">{problem}</Banner>}
        <p>{t('run.review.sent')}</p>
        <TextAreaField label={t('run.review.comment')} help={t('run.review.comment.help')} value={comment} onChange={setComment} maxLength={500} />
      </div>
    </Dialog>
  );
}

/** The reopen request: a reason, then the server's answer. 202 means a second payroll manager must approve; a refusal says which rule stopped it. */
function ReopenDialog({ run, onClose, onOutcome }: { run: RunSummary; onClose: () => void; onOutcome: (o: Outcome) => Promise<void> }) {
  const { t, server } = useText();
  const refusal = useRefusal();
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const send = useMutation({
    mutationFn: () => payRunApi.reopen(run.id, reason.trim()),
    onSuccess: () => onOutcome({ tone: 'info', text: t('run.reopen.pending') }),
    onError: (e) => {
      if (e instanceof ApiProblem && e.status === 409) {
        const why = server(e.key) ?? refusal(e);
        setProblem(`${t('run.reopen.refused', { reason: why })} ${e.key.endsWith('reopen_after_payment') || e.key.endsWith('reopen_loans_recovered') ? t('run.reopen.refused.hint') : ''}`.trim());
      } else setProblem(refusal(e));
    },
  });
  return (
    <Dialog title={t('run.reopen.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={onClose}>{t('run.cancel')}</Button>
          <Button variant="primary" isPending={send.isPending} isDisabled={reason.trim().length === 0} onPress={() => send.mutate()}>{t('run.reopen.send')}</Button>
        </>
      )}>
      <div className="erp-stack">
        {problem && <Banner tone="danger">{problem}</Banner>}
        <p>{t('run.reopen.help')}</p>
        <TextAreaField label={t('run.reopen.reason')} help={t('run.reopen.reason.help')} value={reason} onChange={setReason} maxLength={500} isRequired />
      </div>
    </Dialog>
  );
}

/** Close: the facts it needs (paid, posted, journal) come from the stage log and the server's refusal, never assumed. Until payments and the journal exist a close is refused. */
function CloseDialog({ run, onClose, onOutcome }: { run: RunSummary; onClose: () => void; onOutcome: (o: Outcome) => Promise<void> }) {
  const { t, server } = useText();
  const refusal = useRefusal();
  const [problem, setProblem] = useState<{ text: string; lines: string[] } | null>(null);
  const [facts, setFacts] = useState<{ paid: boolean; posted: boolean; journalRequired: boolean | null }>({
    paid: run.status === 'paid' || run.status === 'posted' || run.stageLog.some((s) => s.stage === 'paid'),
    posted: run.status === 'posted' || run.stageLog.some((s) => s.stage === 'posted'), journalRequired: null,
  });
  const { numbers } = useLocaleSettings();
  const send = useMutation({
    mutationFn: () => payRunApi.close(run.id),
    onSuccess: () => onOutcome({ tone: 'success', text: t('run.close.done') }),
    onError: (e) => {
      if (!(e instanceof ApiProblem)) { setProblem({ text: refusal(e), lines: [] }); return; }
      const x = e.extensions;
      const lines: string[] = [];
      if (typeof x.paid === 'boolean') setFacts({ paid: x.paid, posted: x.posted === true, journalRequired: typeof x.journalRequired === 'boolean' ? x.journalRequired : null });
      if (Array.isArray(x.runs)) lines.push(t('run.close.otherRuns', { count: formatInteger(x.runs.length, numbers) }));
      if (typeof x.pendingInputs === 'number') lines.push(t('run.close.pending', { count: formatInteger(x.pendingInputs, numbers) }));
      setProblem({ text: t('run.close.refused', { reason: server(e.key) ?? refusal(e) }), lines });
    },
  });
  const yesNo = (v: boolean) => (v ? t('run.close.yes') : t('run.close.no'));
  return (
    <Dialog title={t('run.close.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={onClose}>{t('run.close.dialog')}</Button>
          <Button variant="primary" isPending={send.isPending} onPress={() => send.mutate()}>{t('run.close.confirm')}</Button>
        </>
      )}>
      <div className="erp-stack">
        {problem && <Banner tone="danger"><p>{problem.text}</p>{problem.lines.length > 0 && <ul>{problem.lines.map((l) => <li key={l}>{l}</li>)}</ul>}</Banner>}
        <h3 className="erp-h4">{t('run.close.facts')}</h3>
        <dl className="erp-run-facts">
          <dt>{t('run.close.paid')}</dt><dd>{yesNo(facts.paid)}</dd>
          <dt>{t('run.close.posted')}</dt><dd>{yesNo(facts.posted)}</dd>
          {facts.journalRequired !== null && <><dt>{t('run.close.journal')}</dt><dd>{yesNo(facts.journalRequired)}</dd></>}
        </dl>
        {!facts.paid && <p className="erp-muted" role="status">{t('run.close.notYet')}</p>}
      </div>
    </Dialog>
  );
}
