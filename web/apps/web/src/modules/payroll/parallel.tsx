// The parallel-run comparison screen (slice S1.62a; FR-HRM-PAY-35, GHR-06, FR-XM-32): a locked pay run compared with the legacy payroll's figures during the parallel months. Comparisons (new, import,
// tolerance, compare, sign-off), their differences, the report and the code mappings. Every figure, class and hint is the server's; this screen never works a difference out. A sign-off is an ordinary
// approval, decided in the Approvals screen by someone other than the person who asked.
import { useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs, TextField, useToast } from '@erp/ui';
import { useDocumentTitle } from '@erp/engine';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { parallelApi, type ParallelRun } from '../../api/parallel';
import { companyName, useShell } from '../../shell/context';
import { linked } from '../../shell/linked';
import { ImportRun } from './parallel-import';
import { Differences, ReportPanel } from './parallel-diffs';
import { Mappings } from './parallel-maps';
import { useRefusal, useShown } from './parallel-common';
import './runs.css';
import './parallel.css';

const KEY = ['hrm', 'parallel'];

export default function ParallelScreen() {
  const { t } = useText();
  const { me, can, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  useDocumentTitle(t('par.title'));
  const readable = useMemo(() => me.companies.filter((c) => can('hrm.parallel_runs.read', c.id)), [me.companies, can]);
  const [picked, setPicked] = useState<string | null>(null);
  const [runId, setRunId] = useState(() => linked('run'));
  const [tab, setTab] = useState('comparisons');
  const companyId = picked ?? readable.find((c) => c.id === activeCompany?.id)?.id ?? readable.find((c) => c.id === me.defaultCompanyId)?.id ?? readable[0]?.id ?? null;
  const runs = useQuery({ queryKey: [...KEY, 'runs', companyId], enabled: companyId !== null, queryFn: ({ signal }) => parallelApi.runs(companyId ?? '', signal) });
  if (!companyId) return <div className="erp-page"><PageHeader title={t('par.title')} /><ErrorPanel level={1} message={t('par.denied')} /></div>;
  const selected = runs.data?.runs.find((r) => r.id === runId) ?? null;
  const open = (id: string, to: string) => { setRunId(id); setTab(to); };
  const needRun = <EmptyState title={t('par.pick')} />;
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('par.title')} description={t('par.description')} />
      {readable.length > 1 && (
        <SelectField label={t('par.company')} options={readable.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code }))} value={companyId} onChange={(id) => { setPicked(id); setRunId(null); }} />
      )}
      {selected && <p className="erp-muted" role="status">{t('par.selected', { label: selected.legacyLabel, version: selected.versionNo })}</p>}
      <Tabs label={t('par.tabs')} selectedKey={tab} onSelectionChange={setTab} tabs={[
        { id: 'comparisons', title: t('par.tab.comparisons'), content: <Comparisons companyId={companyId} runs={runs} selectedId={runId} onSelect={(id) => setRunId(id)} onOpen={open} /> },
        { id: 'differences', title: t('par.tab.differences'), content: selected ? <Differences run={selected} companyId={companyId} /> : needRun },
        { id: 'report', title: t('par.tab.report'), content: selected ? <ReportPanel run={selected} companyId={companyId} /> : needRun },
        { id: 'mappings', title: t('par.tab.mappings'), content: <Mappings companyId={companyId} /> },
      ]} />
    </div>
  );
}

type RunsQuery = ReturnType<typeof useQuery<{ companyId: string; runs: ParallelRun[] }>>;

function Comparisons({ companyId, runs, selectedId, onSelect, onOpen }: { companyId: string; runs: RunsQuery; selectedId: string | null; onSelect: (id: string) => void; onOpen: (id: string, tab: string) => void }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const shown = useShown();
  if (runs.isPending) return <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('par.loading')}</span></>;
  if (runs.isError) {
    const denied = runs.error instanceof ApiProblem && runs.error.status === 403;
    return <ErrorPanel message={denied ? t('par.denied') : t('par.error')} reference={runs.error instanceof ApiProblem ? runs.error.reference : null}
      action={denied ? undefined : <Button variant="secondary" onPress={() => { void runs.refetch(); }}>{t('par.retry')}</Button>} />;
  }
  const list = runs.data.runs;
  const selected = list.find((r) => r.id === selectedId) ?? null;
  const mayWrite = writable && can('hrm.parallel_runs.manage', companyId);
  return (
    <div className="erp-stack">
      {mayWrite && <div><NewComparison companyId={companyId} onCreated={onSelect} /></div>}
      {list.length === 0 ? <EmptyState title={t('par.empty')} /> : (
        <ScrollRegion label={t('par.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('par.table')}</caption>
            <thead>
              <tr>
                <th scope="col">{t('par.col.label')}</th><th scope="col">{t('par.col.run')}</th><th scope="col">{t('par.col.period')}</th><th scope="col">{t('par.col.version')}</th>
                <th scope="col">{t('par.col.status')}</th><th scope="col" className="erp-par-num">{t('par.col.rows')}</th><th scope="col">{t('par.col.tolerance')}</th><th scope="col"><span className="erp-visually-hidden">{t('par.col.actions')}</span></th>
              </tr>
            </thead>
            <tbody>
              {list.map((r) => (
                <tr key={r.id} aria-current={selectedId === r.id ? 'true' : undefined}>
                  <th scope="row">{r.legacyLabel}</th>
                  <td>{r.runNo ?? ''}</td>
                  <td>{shown.day(r.periodStart)} – {shown.day(r.periodEnd)}</td>
                  <td>{shown.count(r.versionNo)}{r.current ? <span className="erp-par-current"> · {t('par.current')}</span> : null}</td>
                  <td>{t(`par.status.${r.status}` as MessageKey)}</td>
                  <td className="erp-par-num">{shown.count(r.rowCount)}</td>
                  <td>{r.toleranceSet ? `${t('par.percent', { value: shown.percentOfFraction(r.tolerancePercent) })}${r.tolerance?.amount != null ? ` · ${shown.money(r.tolerance.amount, r.currencyCode)}` : ''}` : t('par.tolerance.none')}</td>
                  <td><Button variant="secondary" aria-label={`${t('par.open')} ${r.legacyLabel} ${shown.count(r.versionNo)}`} onPress={() => onSelect(r.id)}>{t('par.open')}</Button></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {selected && <Actions run={selected} companyId={companyId} onOpen={onOpen} />}
    </div>
  );
}

function Actions({ run, companyId, onOpen }: { run: ParallelRun; companyId: string; onOpen: (id: string, tab: string) => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const [problem, setProblem] = useState<string | null>(null);
  const [requested, setRequested] = useState(false);
  const refresh = () => queryClient.invalidateQueries({ queryKey: KEY });
  const compare = useMutation({
    mutationFn: () => parallelApi.compare(run.id),
    onSuccess: async (a) => { setProblem(null); toast.success(t('par.compare.done', { count: a.differences })); await refresh(); onOpen(run.id, 'report'); },
    onError: (e) => setProblem(refusal(e)),
  });
  const signoff = useMutation({
    mutationFn: () => parallelApi.signoffRequest(run.id),
    onSuccess: async () => { setProblem(null); setRequested(true); toast.success(t('par.signoff.done')); await refresh(); },
    onError: (e) => setProblem(refusal(e)),
  });
  const mayWrite = writable && can('hrm.parallel_runs.manage', companyId);
  const maySignoff = writable && can('hrm.parallel_runs.signoff', companyId) && run.status === 'compared' && run.current;
  const editable = run.current && run.status !== 'signed_off' && run.status !== 'superseded';
  const canImport = run.current; // a signed-off comparison takes a new file as its next version
  return (
    <section className="erp-stack" aria-label={`${run.legacyLabel} ${run.versionNo}`}>
      <h2>{run.legacyLabel}</h2>
      {problem && <Banner tone="danger">{problem}</Banner>}
      {requested && <Banner tone="info">{t('par.signoff.where')} <Link href="/approvals">{t('par.signoff.link')}</Link></Banner>}
      <div className="erp-row erp-wrap">
        {mayWrite && editable && <ToleranceDialog run={run} />}
        {mayWrite && canImport && <ImportRun run={run} />}
        {mayWrite && editable && run.rowCount > 0 && <Button variant="primary" isPending={compare.isPending} onPress={() => compare.mutate()}>{t('par.compare')}</Button>}
        {maySignoff && <Button variant="primary" isPending={signoff.isPending} onPress={() => signoff.mutate()}>{t('par.signoff')}</Button>}
        <Button variant="secondary" onPress={() => onOpen(run.id, 'differences')}>{t('par.tab.differences')}</Button>
        <Button variant="secondary" onPress={() => onOpen(run.id, 'report')}>{t('par.tab.report')}</Button>
      </div>
    </section>
  );
}

function NewComparison({ companyId, onCreated }: { companyId: string; onCreated: (id: string) => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [payRun, setPayRun] = useState<string | null>(null);
  const [label, setLabel] = useState('');
  const [amount, setAmount] = useState('');
  const [percent, setPercent] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const payRuns = useQuery({ queryKey: [...KEY, 'pay-runs', companyId], queryFn: ({ signal }) => parallelApi.payRuns(companyId, signal) });
  const create = useMutation({
    mutationFn: () => parallelApi.create({ payRunId: payRun ?? '', legacyLabel: label.trim(), ...(amount.trim() ? { toleranceAmount: amount.trim() } : {}), ...(percent.trim() ? { tolerancePercent: percent.trim() } : {}) }),
    onSuccess: async (made) => { toast.success(t('par.new.created')); setPayRun(null); setLabel(''); setAmount(''); setPercent(''); setProblem(null); await queryClient.invalidateQueries({ queryKey: KEY }); onCreated(made.id); },
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <Dialog title={t('par.new')} trigger={<Button variant="primary">{t('par.new')}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('par.cancel')}</Button>
          <Button variant="primary" isPending={create.isPending} isDisabled={!payRun || !label.trim()} onPress={() => create.mutate(undefined, { onSuccess: close })}>{t('par.new.save')}</Button>
        </>
      )}>
      <div className="erp-stack">
        <SelectField label={t('par.new.payRun')} isRequired options={(payRuns.data ?? []).map((r) => ({ id: r.id, label: r.runNo, detail: r.status }))} value={payRun} onChange={setPayRun}
          help={payRuns.isSuccess && payRuns.data.length === 0 ? t('par.new.noRuns') : undefined} />
        <TextField label={t('par.new.label')} isRequired value={label} onChange={setLabel} />
        <TextField label={t('par.new.amount')} help={t('par.new.tolerance.help')} inputMode="numeric" value={amount} onChange={setAmount} />
        <TextField label={t('par.new.percent')} inputMode="numeric" value={percent} onChange={setPercent} />
        {problem && <Banner tone="danger">{problem}</Banner>}
      </div>
    </Dialog>
  );
}

function ToleranceDialog({ run }: { run: ParallelRun }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [amount, setAmount] = useState(run.tolerance?.amount != null ? String(run.tolerance.amount) : '');
  const [percent, setPercent] = useState(run.tolerancePercent != null && run.toleranceSet ? String(run.tolerancePercent) : '');
  const [problem, setProblem] = useState<string | null>(null);
  const save = useMutation({
    mutationFn: () => parallelApi.setTolerance(run.id, amount.trim() || null, percent.trim() || null),
    onSuccess: async () => { toast.success(t('par.tolerance.done')); setProblem(null); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <Dialog title={t('par.tolerance.title')} trigger={<Button variant="secondary">{t('par.tolerance')}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('par.cancel')}</Button>
          <Button variant="primary" isPending={save.isPending} isDisabled={!amount.trim() && !percent.trim()} onPress={() => save.mutate(undefined, { onSuccess: close })}>{t('par.tolerance.save')}</Button>
        </>
      )}>
      <div className="erp-stack">
        <p className="erp-muted">{t('par.new.tolerance.help')}</p>
        <TextField label={t('par.new.amount')} inputMode="numeric" value={amount} onChange={setAmount} />
        <TextField label={t('par.new.percent')} inputMode="numeric" value={percent} onChange={setPercent} />
        {problem && <Banner tone="danger">{problem}</Banner>}
      </div>
    </Dialog>
  );
}
