// The fleet dashboard of the vendor console (slice S1.63a Build item 4; FR-ADM-PLT-05, FR-KRN-TEN-11): module versions per customer database and what this release
// would migrate, fleet runs in batches with canaries first and their outcome per customer, customers a run left in maintenance with retry, hold and roll back.
// Starting a run over production, maintenance by hand and a rollback wait for a second platform person (requests page). The server decides every rule.
import { useEffect, useState } from 'react';
import { Link as RouterLink } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, SwitchField, Tabs, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { formatDateTime, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { fleetApi, ConsoleProblem, type FleetDatabase, type FleetPlanInput, type FleetRun, type FleetTenant } from './api';
import { useConsoleSession } from './ConsoleApp';
import { useProblem } from './sign-in';
import './customers-messages';
import './fleet-messages';
import '../modules/admin/users.css';

const RUN_CHIP: Record<string, Status> = { planned: 'draft', approval: 'pending', running: 'pending', paused: 'blocked', completed: 'approved', aborted: 'inactive' };
const TENANT_CHIP: Record<string, Status> = { pending: 'draft', running: 'pending', succeeded: 'approved', failed: 'rejected', maintenance: 'blocked', skipped: 'inactive' };
const DB_CHIP: Record<string, Status> = { ready: 'active', migrating: 'pending', maintenance: 'blocked', creating: 'draft', retired: 'inactive' };

type Ask = { kind: 'start'; run: FleetRun } | { kind: 'rollback'; tenant: FleetTenant } | { kind: 'maintenance'; db: FleetDatabase } | null;

function useWhen() {
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (value: string | null) => (value ? formatDateTime(value, lang, 'UTC', numbers) : '');
}

export default function FleetPage() {
  const { t } = useText();
  const { can } = useConsoleSession();
  const { numbers } = useLocaleSettings();
  useEffect(() => { document.title = `${t('pcf.title')} – ${t('pc.product')}`; }, [t]);
  const overview = useQuery({ queryKey: ['platform', 'fleet', 'overview'], queryFn: ({ signal }) => fleetApi.overview(signal), refetchInterval: 15_000 });
  const [plan, setPlan] = useState(false);
  const [ask, setAsk] = useState<Ask>(null);
  const [runId, setRunId] = useState<string | null>(null);
  const failure = overview.error instanceof ConsoleProblem ? overview.error : null;
  const openRun = overview.data?.openRun ?? null;
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('pcf.title')} description={t('pcf.description')}
        actions={can('platform.fleet.run') ? <Button variant="primary" onPress={() => setPlan(true)}>{t('pcf.plan.open')}</Button> : undefined} />
      {overview.isPending ? <Skeleton lines={3} /> : overview.isError ? (
        <ErrorPanel message={failure?.status === 403 ? t('pcf.denied') : t('pcf.loadError')} action={<Button variant="primary" onPress={() => { void overview.refetch(); }}>{t('pcc.retry')}</Button>} />
      ) : (
        <dl className="erp-console-facts">
          <div><dt>{t('pcf.release')}</dt><dd><bdi className="erp-code">{overview.data.releaseVersion}</bdi></dd></div>
          <div><dt>{t('pcf.databases')}</dt><dd>{formatInteger(overview.data.databases, numbers)}</dd></div>
          <div><dt>{t('pcf.withPending')}</dt><dd>{formatInteger(overview.data.withPending, numbers)}</dd></div>
          <div><dt>{t('pcf.inMaintenance')}</dt><dd>{formatInteger(overview.data.inMaintenance, numbers)}</dd></div>
          <div><dt>{t('pcf.openRun')}</dt><dd>{openRun
            ? <Button variant="quiet" onPress={() => setRunId(openRun.id)}>{t('pcf.runNo', { no: openRun.runNo })} · {runStatus(t, openRun)}</Button>
            : t('pcc.none')}</dd></div>
        </dl>
      )}
      <Tabs label={t('pcf.tabs')} tabs={[
        { id: 'runs', title: t('pcf.tab.runs'), content: <Runs selected={runId} onSelect={setRunId} onAsk={setAsk} /> },
        { id: 'maintenance', title: t('pcf.tab.maintenance'), content: <InMaintenance onAsk={setAsk} /> },
        { id: 'databases', title: t('pcf.tab.databases'), content: <Databases onAsk={setAsk} /> },
      ]} />
      {plan && <PlanDialog onClose={() => setPlan(false)} onPlanned={(id) => { setPlan(false); setRunId(id); }} />}
      {ask && <AskDialog ask={ask} onClose={() => setAsk(null)} />}
    </div>
  );
}

function runStatus(t: ReturnType<typeof useText>['t'], run: FleetRun): string {
  return run.interrupted ? t('pcf.run.interrupted') : t(`pcf.run.status.${run.status}` as MessageKey);
}

function Runs({ selected, onSelect, onAsk }: { selected: string | null; onSelect: (id: string) => void; onAsk: (ask: Ask) => void }) {
  const { t } = useText();
  const when = useWhen();
  const [before, setBefore] = useState<string | undefined>(undefined);
  const runs = useQuery({ queryKey: ['platform', 'fleet', 'runs', before ?? ''], queryFn: ({ signal }) => fleetApi.runs(before, signal), refetchInterval: 15_000 });
  if (runs.isPending) return <Skeleton lines={4} />;
  if (runs.isError) return <ErrorPanel message={t('pcf.loadError')} action={<Button variant="primary" onPress={() => { void runs.refetch(); }}>{t('pcc.retry')}</Button>} />;
  return (
    <div className="erp-stack">
      {runs.data.rows.length === 0 ? <EmptyState title={t('pcf.runs.empty')} /> : (
        <ScrollRegion label={t('pcf.runs.region')}>
          <table className="erp-table erp-table-stack">
            <caption className="erp-visually-hidden">{t('pcf.tab.runs')}</caption>
            <thead><tr>
              <th scope="col">{t('pcf.col.run')}</th><th scope="col">{t('pcf.col.status')}</th><th scope="col">{t('pcf.col.target')}</th>
              <th scope="col">{t('pcf.col.outcome')}</th><th scope="col">{t('pcf.col.created')}</th><th scope="col">{t('pcf.col.actions')}</th>
            </tr></thead>
            <tbody>
              {runs.data.rows.map((r) => (
                <tr key={r.id} aria-current={r.id === selected ? 'true' : undefined}>
                  <th scope="row">{t('pcf.runNo', { no: r.runNo })}</th>
                  <td><StatusChip status={r.interrupted ? 'rejected' : RUN_CHIP[r.status] ?? 'info'} label={runStatus(t, r)} />
                    {r.stopReason && <><br /><span className="erp-muted">{t(`pcf.stop.${r.stopReason}` as MessageKey)}</span></>}</td>
                  <td><bdi className="erp-code">{r.targetVersion}</bdi></td>
                  <td>{t('pcf.outcome', { succeeded: r.counts.succeeded, maintenance: r.counts.maintenance, failed: r.counts.failed, pending: r.counts.pending, total: r.counts.total })}</td>
                  <td><bdi>{r.createdByEmail ?? ''}</bdi><br /><span className="erp-muted">{when(r.createdAt)}</span></td>
                  <td><Button variant="secondary" onPress={() => onSelect(r.id)}>{t('pcf.runs.open')}</Button></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      <div className="erp-console-filter-actions">
        {before && <Button variant="quiet" onPress={() => setBefore(undefined)}>{t('pcf.first')}</Button>}
        {runs.data.next && <Button variant="secondary" onPress={() => setBefore(runs.data.next ?? undefined)}>{t('pcf.older')}</Button>}
      </div>
      {selected && <RunPanel id={selected} onAsk={onAsk} />}
    </div>
  );
}

function RunPanel({ id, onAsk }: { id: string; onAsk: (ask: Ask) => void }) {
  const { t } = useText();
  const { can } = useConsoleSession();
  const toast = useToast();
  const problem = useProblem();
  const client = useQueryClient();
  const when = useWhen();
  const [after, setAfter] = useState<string | undefined>(undefined);
  const run = useQuery({ queryKey: ['platform', 'fleet', 'run', id], queryFn: ({ signal }) => fleetApi.run(id, signal), refetchInterval: 5_000 });
  const tenants = useQuery({ queryKey: ['platform', 'fleet', 'run', id, 'tenants', after ?? ''], queryFn: ({ signal }) => fleetApi.tenants(id, after, signal), refetchInterval: 5_000 });
  const act = useMutation({
    mutationFn: (action: 'start' | 'pause' | 'resume' | 'abort') => action === 'start' ? fleetApi.start(id, '') : fleetApi[action](id),
    onSuccess: () => { toast.success(t('pcf.done')); void client.invalidateQueries({ queryKey: ['platform', 'fleet'] }); },
    onError: (e: unknown) => toast.error(problem(e)),
  });
  if (run.isPending) return <Skeleton lines={4} />;
  if (run.isError) return <ErrorPanel message={t('pcf.loadError')} />;
  const r = run.data;
  const may = can('platform.fleet.run');
  return (
    <section className="erp-stack" aria-labelledby="fleet-run-title">
      <h2 id="fleet-run-title">{t('pcf.runNo', { no: r.runNo })} · {runStatus(t, r)}</h2>
      {r.interrupted && <Banner tone="warning">{t('pcf.run.interruptedHelp')}</Banner>}
      {r.status === 'paused' && r.stopReason && r.stopReason !== 'paused' && <Banner tone="danger">{t(`pcf.stopHelp.${r.stopReason}` as MessageKey)}</Banner>}
      {r.status === 'approval' && <Banner tone="info">{t('pcf.run.waitingApproval')} <RouterLink to="/requests">{t('pc.nav.requests')}</RouterLink></Banner>}
      <dl className="erp-console-facts">
        <div><dt>{t('pcf.limit')}</dt><dd>{t('pcf.percent', { value: String(r.failureLimitPercent) })}</dd></div>
        <div><dt>{t('pcf.parallel')}</dt><dd>{r.maxParallel}</dd></div>
        <div><dt>{t('pcf.batches')}</dt><dd>{r.batches}</dd></div>
        <div><dt>{t('pcf.backupFirst')}</dt><dd>{r.backupFirst ? t('pcf.yes') : t('pcf.no')}</dd></div>
        <div><dt>{t('pcf.continue')}</dt><dd>{r.continueOnCanaryFailure ? t('pcf.yes') : t('pcf.no')}</dd></div>
        <div><dt>{t('pcf.production')}</dt><dd>{r.includesProduction ? t('pcf.yes') : t('pcf.no')}</dd></div>
        <div><dt>{t('pcf.started')}</dt><dd>{when(r.startedAt) || t('pcc.none')}</dd></div>
        <div><dt>{t('pcf.finished')}</dt><dd>{when(r.finishedAt) || t('pcc.none')}</dd></div>
      </dl>
      {may && (
        <div className="erp-console-filter-actions">
          {(r.status === 'planned' || (r.status === 'approval' && r.requestStatus !== 'pending' && r.requestStatus !== 'approved')) && (r.includesProduction
            ? <Button variant="primary" onPress={() => onAsk({ kind: 'start', run: r })}>{t('pcf.action.askStart')}</Button>
            : <Button variant="primary" isPending={act.isPending} onPress={() => act.mutate('start')}>{t('pcf.action.start')}</Button>)}
          {r.status === 'running' && !r.interrupted && <Button variant="secondary" isPending={act.isPending} onPress={() => act.mutate('pause')}>{t('pcf.action.pause')}</Button>}
          {(r.status === 'paused' || r.interrupted) && <Button variant="primary" isPending={act.isPending} onPress={() => act.mutate('resume')}>{t('pcf.action.resume')}</Button>}
          {['planned', 'approval', 'running', 'paused'].includes(r.status) && <Button variant="danger" isPending={act.isPending} onPress={() => act.mutate('abort')}>{t('pcf.action.abort')}</Button>}
        </div>
      )}
      {tenants.isPending ? <Skeleton lines={4} /> : tenants.isError ? <ErrorPanel message={t('pcf.loadError')} /> : (
        <>
          <TenantTable rows={tenants.data.rows} onAsk={onAsk} caption={t('pcf.run.tenants')} />
          <div className="erp-console-filter-actions">
            {after && <Button variant="quiet" onPress={() => setAfter(undefined)}>{t('pcf.first')}</Button>}
            {tenants.data.next && <Button variant="secondary" onPress={() => setAfter(tenants.data.next ?? undefined)}>{t('pcf.more')}</Button>}
          </div>
        </>
      )}
    </section>
  );
}

function TenantTable({ rows, onAsk, caption }: { rows: FleetTenant[]; onAsk: (ask: Ask) => void; caption: string }) {
  const { t } = useText();
  const { can } = useConsoleSession();
  const toast = useToast();
  const problem = useProblem();
  const client = useQueryClient();
  const when = useWhen();
  const act = useMutation({
    mutationFn: ({ action, id }: { action: 'retry' | 'hold'; id: string }) => fleetApi[action](id),
    onSuccess: () => { toast.success(t('pcf.done')); void client.invalidateQueries({ queryKey: ['platform', 'fleet'] }); },
    onError: (e: unknown) => toast.error(problem(e)),
  });
  if (rows.length === 0) return <EmptyState title={t('pcf.tenants.empty')} />;
  return (
    <ScrollRegion label={caption}>
      <table className="erp-table erp-table-stack">
        <caption className="erp-visually-hidden">{caption}</caption>
        <thead><tr>
          <th scope="col">{t('pcf.col.customer')}</th><th scope="col">{t('pcf.col.batch')}</th><th scope="col">{t('pcf.col.status')}</th>
          <th scope="col">{t('pcf.col.versions')}</th><th scope="col">{t('pcf.col.error')}</th><th scope="col">{t('pcf.col.finished')}</th><th scope="col">{t('pcf.col.actions')}</th>
        </tr></thead>
        <tbody>
          {rows.map((r) => {
            const failed = r.status === 'maintenance' || r.status === 'failed';
            return (
              <tr key={r.id}>
                <th scope="row"><RouterLink to={`/customers/${r.tenantCode}`}><bdi className="erp-code">{r.tenantCode}</bdi></RouterLink> <span className="erp-muted">{t(`pcf.env.${r.envType}` as MessageKey)}</span></th>
                <td>{t('pcf.runNo', { no: r.runNo })} · {r.batchNo}{r.isCanary ? ` · ${t('pcf.canary')}` : ''}</td>
                <td><StatusChip status={TENANT_CHIP[r.status] ?? 'info'} label={t(`pcf.tenant.status.${r.status}` as MessageKey)} />
                  {r.resolution && <><br /><span className="erp-muted">{t(`pcf.resolution.${r.resolution}` as MessageKey)}</span></>}</td>
                <td><bdi className="erp-code">{r.fromVersion ?? '–'} → {r.toVersion ?? '–'}</bdi></td>
                <td>{r.errorCode ? <><span>{t(`pcf.error.${r.errorCode}` as MessageKey)}</span><br /><bdi className="erp-code erp-muted">{r.errorText ?? ''}</bdi></> : ''}</td>
                <td>{when(r.finishedAt)}</td>
                <td>
                  <div className="erp-console-filter-actions">
                    {failed && r.resolution !== 'rolling_back' && can('platform.fleet.retry') && <Button variant="primary" isPending={act.isPending} onPress={() => act.mutate({ action: 'retry', id: r.id })}>{t('pcf.action.retry')}</Button>}
                    {r.status === 'maintenance' && r.resolution !== 'held' && r.resolution !== 'rolling_back' && can('platform.fleet.retry') && <Button variant="secondary" isPending={act.isPending} onPress={() => act.mutate({ action: 'hold', id: r.id })}>{t('pcf.action.hold')}</Button>}
                    {r.status === 'maintenance' && r.hasBackup && r.resolution !== 'rolling_back' && r.resolution !== 'rolled_back' && can('platform.fleet.run') && <Button variant="danger" onPress={() => onAsk({ kind: 'rollback', tenant: r })}>{t('pcf.action.rollback')}</Button>}
                  </div>
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </ScrollRegion>
  );
}

function InMaintenance({ onAsk }: { onAsk: (ask: Ask) => void }) {
  const { t } = useText();
  const list = useQuery({ queryKey: ['platform', 'fleet', 'maintenance'], queryFn: ({ signal }) => fleetApi.maintenance(signal), refetchInterval: 15_000 });
  if (list.isPending) return <Skeleton lines={3} />;
  if (list.isError) return <ErrorPanel message={t('pcf.loadError')} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('pcc.retry')}</Button>} />;
  return list.data.length === 0 ? <EmptyState title={t('pcf.maintenance.empty')} /> : <TenantTable rows={list.data} onAsk={onAsk} caption={t('pcf.tab.maintenance')} />;
}

function Databases({ onAsk }: { onAsk: (ask: Ask) => void }) {
  const { t } = useText();
  const { can } = useConsoleSession();
  const when = useWhen();
  const [q, setQ] = useState('');
  const [filter, setFilter] = useState('');
  const [after, setAfter] = useState<string | undefined>(undefined);
  const list = useQuery({ queryKey: ['platform', 'fleet', 'databases', q, filter, after ?? ''], queryFn: ({ signal }) => fleetApi.databases({ q, filter, after }, signal) });
  return (
    <div className="erp-stack">
      <div className="erp-console-filters">
        <TextField label={t('pcf.search')} value={q} onChange={(v) => { setQ(v); setAfter(undefined); }} />
        <SelectField label={t('pcf.filter')} value={filter} onChange={(v) => { setFilter(v); setAfter(undefined); }}
          options={['', 'pending', 'maintenance'].map((v) => ({ id: v, label: t(`pcf.filter.${v || 'all'}` as MessageKey) }))} />
      </div>
      {list.isPending ? <Skeleton lines={5} /> : list.isError ? <ErrorPanel message={t('pcf.loadError')} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('pcc.retry')}</Button>} />
        : list.data.rows.length === 0 ? <EmptyState title={t('pcf.databases.empty')} /> : (
          <ScrollRegion label={t('pcf.databases.region')}>
            <table className="erp-table erp-table-stack">
              <caption className="erp-visually-hidden">{t('pcf.tab.databases')}</caption>
              <thead><tr>
                <th scope="col">{t('pcf.col.customer')}</th><th scope="col">{t('pcf.col.database')}</th><th scope="col">{t('pcf.col.modules')}</th>
                <th scope="col">{t('pcf.col.pending')}</th><th scope="col">{t('pcf.col.maintenance')}</th><th scope="col">{t('pcf.col.actions')}</th>
              </tr></thead>
              <tbody>
                {list.data.rows.map((d) => (
                  <tr key={`${d.tenantCode}|${d.envType}`}>
                    <th scope="row"><RouterLink to={`/customers/${d.tenantCode}`}><bdi className="erp-code">{d.tenantCode}</bdi></RouterLink><br /><bdi className="erp-muted">{d.tenantName}</bdi></th>
                    <td><StatusChip status={DB_CHIP[d.databaseStatus] ?? 'info'} label={t(`pcf.db.status.${d.databaseStatus}` as MessageKey)} /> <span className="erp-muted">{t(`pcf.env.${d.envType}` as MessageKey)}{d.canary ? ` · ${t('pcf.canary')}` : ''}</span></td>
                    <td><bdi className="erp-code">{Object.entries(d.modules).map(([m, v]) => `${m} ${v}`).join(', ') || t('pcc.none')}</bdi></td>
                    <td>{d.pending.length === 0 ? t('pcf.upToDate') : <bdi className="erp-code">{d.pending.join(', ')}</bdi>}</td>
                    <td>{d.maintenanceReason ? <><bdi>{d.maintenanceReason}</bdi><br /><span className="erp-muted">{when(d.maintenanceSince)}</span></> : ''}</td>
                    <td>{can('platform.fleet.run') && (d.databaseStatus === 'ready' || d.databaseStatus === 'maintenance') && d.envType === 'production' &&
                      <Button variant="secondary" onPress={() => onAsk({ kind: 'maintenance', db: d })}>{t(d.databaseStatus === 'ready' ? 'pcf.action.maintenanceOn' : 'pcf.action.maintenanceOff')}</Button>}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        )}
      <div className="erp-console-filter-actions">
        {after && <Button variant="quiet" onPress={() => setAfter(undefined)}>{t('pcf.first')}</Button>}
        {list.data?.next && <Button variant="secondary" onPress={() => setAfter(list.data.next ?? undefined)}>{t('pcf.more')}</Button>}
      </div>
    </div>
  );
}

const codes = (text: string) => text.split(',').map((x) => x.trim().toLowerCase()).filter((x) => x.length > 0);

function PlanDialog({ onClose, onPlanned }: { onClose: () => void; onPlanned: (id: string) => void }) {
  const { t } = useText();
  const problem = useProblem();
  const client = useQueryClient();
  const [form, setForm] = useState({ limit: '', parallel: '', batch: '10', canaries: '', tenants: '', flagged: true, backup: true, cont: false });
  const set = (patch: Partial<typeof form>) => setForm((f) => ({ ...f, ...patch }));
  const decimal = /^\d{1,3}(\.\d{1,6})?$/;
  const whole = /^\d{1,3}$/;
  const errors = {
    limit: form.limit === '' || !decimal.test(form.limit) || Number(form.limit) > 100 ? t('pcf.plan.limitHelp') : undefined,
    parallel: !whole.test(form.parallel) || Number(form.parallel) < 1 || Number(form.parallel) > 32 ? t('pcf.plan.parallelHelp') : undefined,
    batch: !whole.test(form.batch) || Number(form.batch) < 1 ? t('pcf.plan.batchHelp') : undefined,
  };
  const valid = !errors.limit && !errors.parallel && !errors.batch;
  const run = useMutation({
    mutationFn: () => {
      const input: FleetPlanInput = { canaryCodes: codes(form.canaries), flaggedCanaries: form.flagged, batchSize: form.batch, failureLimitPercent: form.limit, maxParallel: form.parallel,
        backupFirst: form.backup, continueOnCanaryFailure: form.cont, tenantCodes: codes(form.tenants) };
      return fleetApi.plan(input);
    },
    onSuccess: (answer) => { void client.invalidateQueries({ queryKey: ['platform', 'fleet'] }); if (answer.run) onPlanned(answer.run.id); },
  });
  return (
    <Dialog title={t('pcf.plan.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="secondary" onPress={close}>{t('pcc.cancel')}</Button>
        <Button variant="primary" isDisabled={!valid} isPending={run.isPending} onPress={() => run.mutate()}>{t('pcf.plan.submit')}</Button>
      </>)}>
      <div className="erp-stack">
        {run.isError && <Banner tone="danger">{problem(run.error)}</Banner>}
        <p>{t('pcf.plan.help')}</p>
        <TextField label={t('pcf.limit')} value={form.limit} onChange={(v) => set({ limit: v.trim() })} isRequired error={form.limit === '' ? undefined : errors.limit} help={t('pcf.plan.limitHelp')} />
        <TextField label={t('pcf.parallel')} value={form.parallel} onChange={(v) => set({ parallel: v.trim() })} inputMode="numeric" isRequired error={form.parallel === '' ? undefined : errors.parallel} help={t('pcf.plan.parallelHelp')} />
        <TextField label={t('pcf.plan.batch')} value={form.batch} onChange={(v) => set({ batch: v.trim() })} inputMode="numeric" error={errors.batch} />
        <TextField label={t('pcf.plan.canaries')} value={form.canaries} onChange={(v) => set({ canaries: v })} help={t('pcf.plan.codesHelp')} isCode />
        <SwitchField label={t('pcf.plan.flagged')} isSelected={form.flagged} onChange={(v) => set({ flagged: v })} />
        <TextField label={t('pcf.plan.tenants')} value={form.tenants} onChange={(v) => set({ tenants: v })} help={t('pcf.plan.tenantsHelp')} isCode />
        <SwitchField label={t('pcf.backupFirst')} isSelected={form.backup} onChange={(v) => set({ backup: v })} />
        <SwitchField label={t('pcf.continue')} isSelected={form.cont} onChange={(v) => set({ cont: v })} />
      </div>
    </Dialog>
  );
}

function AskDialog({ ask, onClose }: { ask: NonNullable<Ask>; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const problem = useProblem();
  const client = useQueryClient();
  const when = useWhen();
  const [reason, setReason] = useState('');
  const turnOn = ask.kind === 'maintenance' && ask.db.databaseStatus === 'ready';
  const run = useMutation({
    mutationFn: () => ask.kind === 'start' ? fleetApi.start(ask.run.id, reason)
      : ask.kind === 'rollback' ? fleetApi.rollback(ask.tenant.id, reason)
        : fleetApi.maintenanceRequest(ask.db.tenantCode, turnOn, reason),
    onSuccess: () => { toast.success(t('pcf.asked')); void client.invalidateQueries({ queryKey: ['platform'] }); onClose(); },
  });
  const title = ask.kind === 'start' ? t('pcf.ask.start', { no: ask.run.runNo })
    : ask.kind === 'rollback' ? t('pcf.ask.rollback', { code: ask.tenant.tenantCode })
      : t(turnOn ? 'pcf.ask.maintenanceOn' : 'pcf.ask.maintenanceOff', { code: ask.db.tenantCode });
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="secondary" onPress={close}>{t('pcc.cancel')}</Button>
        <Button variant={ask.kind === 'start' ? 'primary' : 'danger'} isDisabled={reason.trim() === ''} isPending={run.isPending} onPress={() => run.mutate()}>{t('pcf.ask.submit')}</Button>
      </>)}>
      <div className="erp-stack">
        {run.isError && <Banner tone="danger">{problem(run.error)}</Banner>}
        <p>{t(`pcf.ask.help.${ask.kind}` as MessageKey)}</p>
        {ask.kind === 'rollback' && (
          <Banner tone="warning">{ask.tenant.backupTakenAt
            ? t('pcf.ask.rollbackLoss', { backup: when(ask.tenant.backupTakenAt), since: when(ask.tenant.maintenanceSince) || '-' })
            : t('pcf.ask.rollbackLossUnknown')}</Banner>
        )}
        <TextAreaField label={t('pcf.ask.reason')} value={reason} onChange={setReason} maxLength={500} isRequired />
      </div>
    </Dialog>
  );
}
