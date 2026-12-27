// The increment cycle screen (slice S1.44a; FR-HRM-CMP-02, GHR-06, FR-XM-32): the cycles of a company with their budget, and for one cycle the proposals, the manager's recommendation, HR's
// review and the bulk application. Every decision and every amount is the server's; this screen shows what it answered and never works a raise out.
import { useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, TextField, useToast } from '@erp/ui';
import { formatDate, formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, lost, unclear } from '../../api/client';
import { incrementApi, type Component, type Cycle, type CycleAction, type CycleChange, type Proposal } from '../../api/increments';
import { companyName, useShell } from '../../shell/context';
import { decimalText, isDay } from './salary-model';
import { ChangeDialog, DayField } from './salary-parts';
import './increments-messages';
import './runs.css';

const KEY = ['hrm', 'increments'];

/** The moves of a cycle shown for each status (the server refuses any that is not allowed). */
const MOVES: Record<string, CycleAction[]> = { draft: ['open', 'close'], open: ['review', 'close'], in_review: ['reopen', 'finalize', 'close'], approved: ['reopen', 'close'], applied: ['close'], closed: [] };

function useShown() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    money: (value: number | string | null | undefined, currency: string) => (value === null || value === undefined ? '' : formatMoney(String(value), currency, lang, numbers)),
    day: (value: string) => formatDate(`${value.slice(0, 10)}T12:00:00Z`, lang, timeZone, numbers),
  };
}

/** A refusal in the server's words: its key when this screen has a text for it, else the plain refusal. */
function useRefusal() {
  const { t, server } = useText();
  return (e: unknown): string => {
    if (unclear(e)) return t('sal.unsure');
    const key = e instanceof ApiProblem ? e.key : '';
    const text = key ? `inc.err.${key}` : '';
    const known = text ? t(text as MessageKey) : '';
    return known && known !== text ? known : (key ? server(key) : null) ?? t('inc.err.other');
  };
}

export default function IncrementsScreen() {
  const { t } = useText();
  const { me, can, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const readable = useMemo(() => me.companies.filter((c) => can('hrm.increment_cycles.read', c.id)), [me.companies, can]);
  const [picked, setPicked] = useState<string | null>(null);
  const [cycleId, setCycleId] = useState<string | null>(null);
  const companyId = picked ?? readable.find((c) => c.id === activeCompany?.id)?.id ?? readable.find((c) => c.id === me.defaultCompanyId)?.id ?? readable[0]?.id ?? null;
  if (!companyId) return <div className="erp-page"><PageHeader title={t('inc.title')} /><ErrorPanel level={1} message={t('inc.denied')} /></div>;
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('inc.title')} description={t('inc.description')} />
      {readable.length > 1 && (
        <SelectField label={t('inc.company')} options={readable.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code }))} value={companyId} onChange={(id) => { setPicked(id); setCycleId(null); }} />
      )}
      <CycleList companyId={companyId} selected={cycleId} onSelect={setCycleId} />
      {cycleId && <CyclePage cycleId={cycleId} companyId={companyId} />}
    </div>
  );
}

function CycleList({ companyId, selected, onSelect }: { companyId: string; selected: string | null; onSelect: (id: string) => void }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const shown = useShown();
  const toast = useToast();
  const queryClient = useQueryClient();
  const [making, setMaking] = useState(false);
  const cycles = useQuery({ queryKey: [...KEY, 'cycles', companyId], queryFn: ({ signal }) => incrementApi.cycles(companyId, signal) });
  if (cycles.isPending) return <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('inc.loading')}</span></>;
  if (cycles.data === undefined || lost(cycles)) {
    const denied = cycles.error instanceof ApiProblem && cycles.error.status === 403;
    return <ErrorPanel message={denied ? t('inc.denied') : t('inc.error')} reference={cycles.error instanceof ApiProblem ? cycles.error.reference : null}
      action={denied ? undefined : <Button variant="secondary" onPress={() => { void cycles.refetch(); }}>{t('inc.retry')}</Button>} />;
  }
  const list = cycles.data.cycles;
  return (
    <div className="erp-stack">
      {writable && can('hrm.increment_cycles.create', companyId) && <div><Button variant="primary" onPress={() => setMaking(true)}>{t('inc.new')}</Button></div>}
      {making && <CycleDialog companyId={companyId} components={cycles.data.basisComponents ?? []} cycle={null} onClose={() => setMaking(false)}
        onDone={async (id) => { toast.success(t('inc.new.created')); setMaking(false); await queryClient.invalidateQueries({ queryKey: KEY }); onSelect(id); }} />}
      {cycles.isError && <Banner tone="warning">{t('sal.stale')}</Banner>}
      {list.length === 0 ? <EmptyState title={t('inc.empty')} /> : (
        <ScrollRegion label={t('inc.table.cycles')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('inc.table.cycles')}</caption>
            <thead><tr><th scope="col">{t('inc.col.name')}</th><th scope="col">{t('inc.col.date')}</th><th scope="col">{t('inc.col.status')}</th><th scope="col">{t('inc.col.budget')}</th><th scope="col"><span className="erp-visually-hidden">{t('inc.col.actions')}</span></th></tr></thead>
            <tbody>
              {list.map((c) => (
                <tr key={c.id} aria-current={selected === c.id ? 'true' : undefined}>
                  <th scope="row">{c.name}</th>
                  <td>{shown.day(c.effectiveDate)}</td>
                  <td>{t(`inc.status.${c.status}` as MessageKey)}</td>
                  <td>{c.budget ? shown.money(c.budget.left, c.currencyCode) : ''}</td>
                  <td><Button variant="secondary" aria-label={`${t('inc.open')} ${c.name}`} onPress={() => onSelect(c.id)}>{t('inc.open')}</Button></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
    </div>
  );
}

/**
 * A new cycle, or the correction of one (S1.97, R-2945): a correction sends only what was changed. Once the cycle is open its date and component are what the proposals were made from, so only the name and
 * the budget are offered; a budget the person may not see is not offered, and one that is set cannot be emptied (the server keeps the old value for an empty one).
 */
function CycleDialog({ companyId, components, cycle, onDone, onClose }: { companyId: string; components: Component[]; cycle: Cycle | null; onDone: (id: string) => Promise<void> | void; onClose: () => void }) {
  const { t } = useText();
  const before = { name: cycle?.name ?? '', date: cycle?.effectiveDate.slice(0, 10) ?? '', budget: cycle?.budget?.amount ?? '', basis: cycle?.basisComponentId ?? null };
  const [v, setV] = useState(before);
  const [tried, setTried] = useState(false);
  const set = (part: Partial<typeof v>) => setV({ ...v, ...part });
  const draft = cycle === null || cycle.status === 'draft';
  const budget = v.budget.trim();
  const unreadable = budget !== '' && decimalText(budget) === null;
  const emptied = cycle !== null && before.budget !== '' && budget === '';
  const choices = components.some((c) => c.id === before.basis) || !before.basis ? components : [{ id: before.basis, code: t('inc.edit.sameComponent') }, ...components];
  const change: CycleChange = {
    ...(v.name.trim() !== before.name ? { name: v.name.trim() } : {}), ...(draft && v.date !== before.date ? { effectiveDate: v.date } : {}),
    ...(budget !== '' && decimalText(budget) !== before.budget ? { budgetAmount: decimalText(budget) ?? '' } : {}), ...(draft && v.basis && v.basis !== before.basis ? { basisComponentId: v.basis } : {}),
  };
  return (
    <ChangeDialog<{ id: string } | unknown> title={cycle ? t('inc.edit.of', { name: cycle.name }) : t('inc.new')} action={t(cycle ? 'inc.edit.save' : 'inc.new.save')} reload={KEY} onClose={onClose}
      {...(cycle && !draft ? { help: t('inc.edit.open') } : {})}
      ready={() => { setTried(true); return v.name.trim() !== '' && isDay(v.date) && v.basis !== null && !unreadable && !emptied; }}
      send={() => (cycle ? incrementApi.change(cycle.id, change) : incrementApi.create({ companyId, name: v.name.trim(), effectiveDate: v.date, budgetAmount: decimalText(budget), basisComponentId: v.basis ?? '' }))}
      onDone={(made) => onDone(cycle?.id ?? (made as { id: string }).id)}>
      <TextField label={t('inc.new.name')} value={v.name} onChange={(name) => set({ name })} isRequired error={tried && v.name.trim() === '' ? t('inc.edit.needName') : null} />
      {draft && <DayField label={t('inc.new.date')} value={v.date} onChange={(date) => set({ date })} error={tried && !isDay(v.date) ? t('sal.need.date') : null} />}
      {(cycle === null || cycle.budget) && <TextField label={t(cycle ? 'inc.edit.budget' : 'inc.new.budget')} autoComplete="off" maxLength={24} value={v.budget} onChange={(b) => set({ budget: b })} error={unreadable ? t('sal.need.number') : emptied ? t('inc.edit.budgetEmpty') : null} />}
      {draft && <SelectField label={t('inc.new.basis')} isRequired options={choices.map((c) => ({ id: c.id, label: c.code }))} value={v.basis} onChange={(basis) => set({ basis })} error={tried && v.basis === null ? t('sal.need.choice') : null} />}
      {!cycle && <p className="erp-muted">{t('inc.new.everyone')}</p>}
    </ChangeDialog>
  );
}

function CyclePage({ cycleId, companyId }: { cycleId: string; companyId: string }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const shown = useShown();
  const [problem, setProblem] = useState<string | null>(null);
  const [editing, setEditing] = useState(false);
  // The same list as above the cycle: it says which components may be chosen (R-2944).
  const cycles = useQuery({ queryKey: [...KEY, 'cycles', companyId], queryFn: ({ signal }) => incrementApi.cycles(companyId, signal) });
  const cycle = useQuery({ queryKey: [...KEY, 'cycle', cycleId], queryFn: ({ signal }) => incrementApi.cycle(cycleId, signal) });
  const refresh = () => queryClient.invalidateQueries({ queryKey: KEY });
  const fail = (e: unknown) => { setProblem(refusal(e)); if (unclear(e)) void refresh(); };
  const move = useMutation({ mutationFn: (a: CycleAction) => incrementApi.move(cycleId, a), onSuccess: async () => { setProblem(null); toast.success(t('inc.moved')); await refresh(); }, onError: fail });
  const generate = useMutation({
    mutationFn: (preview: boolean) => incrementApi.generate(cycleId, preview),
    onSuccess: async (a) => { setProblem(null); toast.success(t(a.preview ? 'inc.preview.done' : 'inc.generate.done', { added: a.added, alreadyIn: a.alreadyIn, skipped: a.skipped.length })); await refresh(); },
    onError: fail,
  });
  const apply = useMutation({
    mutationFn: () => incrementApi.apply(cycleId),
    onSuccess: async (a) => { setProblem(null); toast.success(t('inc.apply.done', { applied: a.applied, pending: a.pending, failed: a.failed })); await refresh(); },
    onError: fail,
  });
  if (cycle.isPending) return <Skeleton lines={4} />;
  if (cycle.data === undefined || lost(cycle)) return <ErrorPanel message={t('inc.error')} reference={cycle.error instanceof ApiProblem ? cycle.error.reference : null} action={<Button variant="secondary" onPress={() => { void cycle.refetch(); }}>{t('inc.retry')}</Button>} />;
  const c = cycle.data;
  const mayUpdate = writable && can('hrm.increment_cycles.update', companyId);
  return (
    <section className="erp-stack" aria-label={c.name}>
      <h2>{c.name}</h2>
      <p className="erp-muted">{shown.day(c.effectiveDate)} · {t(`inc.status.${c.status}` as MessageKey)}</p>
      <BudgetFacts cycle={c} />
      {cycle.isError && <Banner tone="warning">{t('sal.stale')}</Banner>}
      {problem && <Banner tone="danger">{problem}</Banner>}
      <div className="erp-row">
        {mayUpdate && (MOVES[c.status] ?? []).map((a) => <Button key={a} variant="secondary" isPending={move.isPending} onPress={() => move.mutate(a)}>{t(`inc.action.${a}` as MessageKey)}</Button>)}
        {mayUpdate && (c.status === 'draft' || c.status === 'open') && (
          <>
            <Button variant="secondary" aria-label={t('inc.edit.of', { name: c.name })} onPress={() => setEditing(true)}>{t('inc.edit')}</Button>
            <Button variant="secondary" isPending={generate.isPending} onPress={() => generate.mutate(true)}>{t('inc.action.preview')}</Button>
            <Button variant="primary" isPending={generate.isPending} onPress={() => generate.mutate(false)}>{t('inc.action.generate')}</Button>
          </>
        )}
        {writable && can('hrm.increment_cycles.apply', companyId) && c.status === 'approved' && <Button variant="primary" isPending={apply.isPending} onPress={() => apply.mutate()}>{t('inc.action.apply')}</Button>}
        {writable && can('hrm.increment_cycles.exception', companyId) && c.status !== 'applied' && c.status !== 'closed' && <ExceptionDialog cycleId={cycleId} onDone={refresh} />}
      </div>
      {editing && <CycleDialog companyId={companyId} components={cycles.data?.basisComponents ?? []} cycle={c} onClose={() => setEditing(false)}
        onDone={async () => { toast.success(t('inc.edit.done')); setEditing(false); await refresh(); }} />}
      <Proposals cycle={c} companyId={companyId} />
    </section>
  );
}

function BudgetFacts({ cycle }: { cycle: Cycle }) {
  const { t } = useText();
  const shown = useShown();
  const b = cycle.budget;
  if (!b) return <p className="erp-muted">{t('inc.budget.hidden')}</p>;
  const m = (v: number | string | null) => shown.money(v, cycle.currencyCode);
  return (
    <div className="erp-stack">
      {b.amount === null ? <p className="erp-muted">{t('inc.budget.none')}</p> : null}
      <dl className="erp-run-facts" aria-label={t('inc.budget.title')}>
        {b.amount !== null && <><dt>{t('inc.budget.amount')}</dt><dd>{m(b.amount)}</dd></>}
        <dt>{t('inc.budget.committed')}</dt><dd>{m(b.committed)}</dd>
        <dt>{t('inc.budget.inApproval')}</dt><dd>{m(b.inApproval)}</dd>
        <dt>{t('inc.budget.recommended')}</dt><dd>{m(b.recommended)}</dd>
        {b.left !== null && <><dt>{t('inc.budget.left')}</dt><dd>{m(b.left)}</dd></>}
      </dl>
      {b.over && <Banner tone="warning">{t('inc.budget.over')}</Banner>}
      {cycle.exceptionApproved && <Banner tone="info">{t('inc.budget.exception')}</Banner>}
    </div>
  );
}

function ExceptionDialog({ cycleId, onDone }: { cycleId: string; onDone: () => Promise<unknown> }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const save = useMutation({ mutationFn: () => incrementApi.exception(cycleId, reason.trim()), onSuccess: async () => { toast.success(t('inc.exception.done')); await onDone(); }, onError: (e) => setProblem(refusal(e)) });
  return (
    <Dialog title={t('inc.action.exception')} trigger={<Button variant="secondary">{t('inc.action.exception')}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('inc.new.cancel')}</Button>
          <Button variant="primary" isPending={save.isPending} isDisabled={!reason.trim()} onPress={() => save.mutate(undefined, { onSuccess: close })}>{t('inc.exception.save')}</Button>
        </>
      )}>
      <TextField label={t('inc.exception.reason')} value={reason} onChange={setReason} isRequired />
      {problem && <Banner tone="danger">{problem}</Banner>}
    </Dialog>
  );
}

function Proposals({ cycle, companyId }: { cycle: Cycle; companyId: string }) {
  const { t } = useText();
  const [status, setStatus] = useState<string | null>(null);
  const proposals = useQuery({ queryKey: [...KEY, 'proposals', cycle.id], queryFn: ({ signal }) => incrementApi.proposals(cycle.id, signal) });
  if (proposals.isPending) return <Skeleton lines={4} />;
  if (proposals.isError) return <ErrorPanel message={t('inc.error')} reference={proposals.error instanceof ApiProblem ? proposals.error.reference : null} action={<Button variant="secondary" onPress={() => { void proposals.refetch(); }}>{t('inc.retry')}</Button>} />;
  const all = proposals.data.proposals;
  const rows = status ? all.filter((p) => p.status === status) : all;
  const present = [...new Set(all.map((p) => p.status))];
  return (
    <div className="erp-stack">
      <h3>{t('inc.proposals.title')}</h3>
      {present.length > 1 && <SelectField label={t('inc.proposals.filter')} options={[{ id: '', label: t('inc.proposals.all') }, ...present.map((s) => ({ id: s, label: t(`inc.pstatus.${s}` as MessageKey) }))]} value={status ?? ''} onChange={(id) => setStatus(id || null)} />}
      {rows.length === 0 ? <EmptyState title={t('inc.proposals.empty')} /> : (
        <ScrollRegion label={t('inc.proposals.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('inc.proposals.table')}</caption>
            <thead>
              <tr>
                <th scope="col">{t('inc.col.employee')}</th><th scope="col">{t('inc.col.rating')}</th><th scope="col">{t('inc.col.current')}</th><th scope="col">{t('inc.col.suggested')}</th>
                <th scope="col">{t('inc.col.percent')}</th><th scope="col">{t('inc.col.proposed')}</th><th scope="col">{t('inc.col.compa')}</th><th scope="col">{t('inc.col.proposalStatus')}</th><th scope="col">{t('inc.col.actions')}</th>
              </tr>
            </thead>
            <tbody>{rows.map((p) => <ProposalRow key={`${p.id}-${p.rowVersion}`} p={p} cycle={cycle} companyId={companyId} />)}</tbody>
          </table>
        </ScrollRegion>
      )}
    </div>
  );
}

function ProposalRow({ p, cycle, companyId }: { p: Proposal; cycle: Cycle; companyId: string }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const shown = useShown();
  const [percent, setPercent] = useState(p.proposedPercent === null || p.proposedPercent === undefined ? '' : String(p.proposedPercent));
  const [problem, setProblem] = useState<string | null>(null);
  const label = p.employeeNo ?? p.employmentId;
  const after = async (text: MessageKey) => { setProblem(null); toast.success(t(text)); await queryClient.invalidateQueries({ queryKey: KEY }); };
  const failed = (e: unknown) => { setProblem(refusal(e)); if (unclear(e)) void queryClient.invalidateQueries({ queryKey: KEY }); };
  const recommend = useMutation({ mutationFn: () => incrementApi.recommend(p.id, Number(decimalText(percent)), null, ''), onSuccess: () => after('inc.proposal.done'), onError: failed });
  const review = useMutation({ mutationFn: (d: 'send' | 'return') => incrementApi.review(p.id, d), onSuccess: (_a, d) => after(d === 'send' ? 'inc.proposal.sent' : 'inc.proposal.done'), onError: failed });
  const amount = (v: number | undefined) => (v === undefined ? t('inc.proposal.hidden') : shown.money(v, cycle.currencyCode));
  const mayRecommend = writable && cycle.status === 'open' && can('hrm.increment_proposals.update', companyId) && (p.status === 'proposed' || p.status === 'recommended') && p.proposedAmount !== undefined;
  const mayReview = writable && (cycle.status === 'open' || cycle.status === 'in_review') && can('hrm.increment_proposals.review', companyId) && p.status === 'recommended';
  return (
    <tr>
      <th scope="row">{label}{p.name ? <span className="erp-muted"> · {p.name}</span> : null}</th>
      <td>{p.rating ?? ''}</td>
      <td>{amount(p.currentAmount)}</td>
      <td>{p.suggestedPercent ?? ''}</td>
      <td>{mayRecommend
        ? <TextField label={t('inc.proposal.percent', { name: label })} inputMode="numeric" value={percent} onChange={setPercent} error={percent.trim() !== '' && decimalText(percent) === null ? t('sal.need.number') : null} />
        : p.proposedPercent ?? ''}</td>
      <td>{amount(p.proposedAmount)}</td>
      <td>{p.compaRatio ?? ''}</td>
      <td>{t(`inc.pstatus.${p.status}` as MessageKey)}</td>
      <td>
        <div className="erp-row">
          {mayRecommend && <Button variant="secondary" isPending={recommend.isPending} isDisabled={decimalText(percent) === null} aria-label={`${t('inc.proposal.recommend')} ${label}`} onPress={() => recommend.mutate()}>{t('inc.proposal.recommend')}</Button>}
          {mayReview && <Button variant="primary" isPending={review.isPending} aria-label={`${t('inc.proposal.send')} ${label}`} onPress={() => review.mutate('send')}>{t('inc.proposal.send')}</Button>}
          {mayReview && <Button variant="secondary" isPending={review.isPending} aria-label={`${t('inc.proposal.return')} ${label}`} onPress={() => review.mutate('return')}>{t('inc.proposal.return')}</Button>}
        </div>
        {problem && <Banner tone="danger">{problem}</Banner>}
      </td>
    </tr>
  );
}
