// Scheduled report delivery (S1.74d3; FR-ADM-OPS-10, R-1523): every schedule with its owner, recipients, next run and failures; pause, resume and end. It never shows what a report holds: each
// recipient's file is made with the recipient's own rights. Making and changing one is exports-schedules-form.tsx (S1.99).
import { lazy, Suspense, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, PageHeader, ScrollRegion, StatusChip, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { schedulesApi, type ReportSchedule, type ScheduleRun } from '../../api/exports-admin';
import { useShell } from '../../shell/context';
import { Loaded, useFormats, useProblemText } from './ops-parts';
import { ConfirmDialog } from './tpl-parts';
import './exports-admin-messages';
import './configure.css';

const ScheduleForm = lazy(() => import('./exports-schedules-form'));

const KEY = ['itg', 'scheduled-reports'];

export default function SchedulesScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const [form, setForm] = useState<string | null>(null); // the schedule that is changed, or 'new': the form stands beside the list, so a list that cannot be read again never takes it away (R-3120)
  useDocumentTitle(t('sched.title'));
  const allowed = can('itg.report_schedules.manage');
  const list = useQuery({ queryKey: KEY, queryFn: schedulesApi.list, refetchOnMount: 'always', enabled: allowed });
  const failures = useQuery({ queryKey: [...KEY, 'failures'], queryFn: schedulesApi.failures, refetchOnMount: 'always', enabled: allowed });
  return (
    <div className="erp-page">
      <PageHeader title={t('sched.title')} description={t('sched.description')} {...(allowed && writable ? { actions: <Button variant="primary" onPress={() => setForm('new')}>{t('sched.new')}</Button> } : {})} />
      {!allowed ? <Banner tone="danger">{t('ops.denied')}</Banner> : (
        <div className="erp-stack">
          {!can('itg.report_schedules.read') && <p className="erp-muted">{t('sched.ofYourReports')}</p>}
          <Loaded query={list}>{(rows) => (rows.length === 0 ? <EmptyState title={t('sched.empty')}>{t('sched.empty.body')}</EmptyState> : <>{rows.map((s) => <Schedule key={s.id} schedule={s} onChange={() => setForm(s.id)} />)}</>)}</Loaded>
          <section className="erp-stack" aria-labelledby="sched-failures">
            <h2 id="sched-failures" className="erp-h3">{t('sched.failures')}</h2>
            <Loaded query={failures}>{(runs) => (runs.length === 0 ? <p>{t('sched.failures.none')}</p> : <Runs label={t('sched.failures')} runs={runs} name={(id) => list.data?.find((s) => s.id === id)?.name ?? '–'} />)}</Loaded>
          </section>
        </div>
      )}
      {form && <Suspense fallback={null}><ScheduleForm id={form === 'new' ? null : form} onClose={() => setForm(null)} /></Suspense>}
    </div>
  );
}

function Schedule({ schedule: s, onChange }: { schedule: ReportSchedule; onChange: () => void }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const f = useFormats();
  const toast = useToast();
  const client = useQueryClient();
  const problemText = useProblemText();
  const [failure, setFailure] = useState<string | null>(null);
  const [open, setOpen] = useState<'runs' | 'end' | null>(null);
  const [busy, setBusy] = useState(false);
  const reload = () => client.invalidateQueries({ queryKey: KEY });
  const act = async (action: 'pause' | 'resume') => {
    setBusy(true);
    setFailure(null);
    try { await schedulesApi.act(s.id, action); await reload(); toast.success(t(`sched.${action}.done`)); } catch (error) { setFailure(problemText(error)); } finally { setBusy(false); }
  };
  const when = s.frequency === 'weekly' ? t('sched.weekly', { day: t(`sched.day.${s.weekday ?? 1}` as MessageKey), time: s.runTime })
    : s.frequency === 'monthly' ? t('sched.monthly', { day: f.int(s.monthDay ?? 1), time: s.runTime }) : t('sched.daily', { time: s.runTime });
  return (
    <article className="erp-card erp-config-card" aria-label={s.name}>
      <span className="erp-row erp-wrap">
        <h2 className="erp-h3"><bdi>{s.name}</bdi></h2>
        <StatusChip status={s.status === 'active' ? 'active' : 'on_hold'} label={t(`sched.state.${s.status}`)} />
        {s.failedRunsLast30Days > 0 && <StatusChip status="pending" label={t('sched.failed30', { count: s.failedRunsLast30Days })} />}
      </span>
      {s.pausedReason && <Banner tone="warning">{server(s.pausedReason) ?? s.pausedReason}</Banner>}
      {failure && <Banner tone="danger">{failure}</Banner>}
      <dl className="erp-row erp-wrap">
        <div><dt className="erp-small erp-muted">{t('sched.when')}</dt><dd>{when} <span className="erp-small erp-muted">(<bdi dir="ltr">{s.timeZone}</bdi>)</span></dd></div>
        <div><dt className="erp-small erp-muted">{t('sched.next')}</dt><dd>{s.status === 'active' ? f.when(s.nextRunAt) : '–'}</dd></div>
        <div><dt className="erp-small erp-muted">{t('sched.last')}</dt><dd>{f.when(s.lastRunAt)}</dd></div>
        <div><dt className="erp-small erp-muted">{t('sched.owner')}</dt><dd><bdi>{s.ownerName ?? '–'}</bdi></dd></div>
        <div><dt className="erp-small erp-muted">{t('sched.source')}</dt><dd><bdi dir="ltr" className="erp-code">{s.source}</bdi> <span className="erp-small erp-muted"><bdi dir="ltr">{s.format}</bdi></span></dd></div>
      </dl>
      <p><span className="erp-small erp-muted">{t('sched.recipients', { count: s.recipients.length })}</span> {s.recipients.map((r, i) => <span key={r.userId}>{i > 0 && ', '}<bdi>{r.name ?? '–'}</bdi>{r.active === false && <> <StatusChip status="blocked" label={t('sched.left')} /></>}</span>)}</p>
      <div className="erp-config-actions">
        <Button variant="secondary" onPress={() => setOpen('runs')}>{t('sched.runs')}</Button>
        {writable && <Button variant="secondary" aria-label={t('sched.change.of', { name: s.name })} onPress={onChange}>{t('sched.change')}</Button>}
        {writable && <Button variant="secondary" isPending={busy} onPress={() => { void act(s.status === 'active' ? 'pause' : 'resume'); }}>{t(s.status === 'active' ? 'sched.pause' : 'sched.resume')}</Button>}
        {writable && <Button variant="quiet" onPress={() => setOpen('end')}>{t('sched.end')}</Button>}
      </div>
      {open === 'runs' && <RunsDialog schedule={s} onClose={() => setOpen(null)} />}
      {open === 'end' && (
        <ConfirmDialog danger title={t('sched.end.title', { name: s.name })} effect={t('sched.end.effect')} confirmLabel={t('sched.end.confirm')} onClose={() => setOpen(null)}
          onConfirm={async () => { await schedulesApi.end(s.id); await reload(); toast.success(t('sched.end.done')); }} />
      )}
    </article>
  );
}

function RunsDialog({ schedule, onClose }: { schedule: ReportSchedule; onClose: () => void }) {
  const { t } = useText();
  const runs = useQuery({ queryKey: [...KEY, schedule.id], queryFn: () => schedulesApi.runs(schedule.id), refetchOnMount: 'always' });
  return (
    <Dialog title={t('sched.runs.title', { name: schedule.name })} isOpen onOpenChange={(open) => { if (!open) onClose(); }} actions={(close) => <Button variant="secondary" onPress={close}>{t('common.close')}</Button>}>
      <Loaded query={runs}>{(rows) => (rows.length === 0 ? <p>{t('sched.runs.none')}</p> : <Runs label={t('sched.runs')} runs={rows} />)}</Loaded>
    </Dialog>
  );
}

const RUN_CHIP = { queued: 'pending', delivered: 'approved', failed: 'rejected' } as const;

function Runs({ label, runs, name }: { label: string; runs: ScheduleRun[]; name?: (scheduleId: string) => string }) {
  const { t, server } = useText();
  const f = useFormats();
  return (
    <ScrollRegion className="erp-table-scroll" label={label}>
      <table className="erp-table erp-table-stack" aria-label={label}>
        <thead><tr><th scope="col">{t('sched.due')}</th>{name && <th scope="col">{t('sched.report')}</th>}<th scope="col">{t('sched.recipient')}</th><th scope="col">{t('sched.result')}</th></tr></thead>
        <tbody>
          {runs.map((r) => (
            <tr key={r.id}>
              <th scope="row">{f.when(r.dueAt)}</th>{name && <td><bdi>{name(r.scheduleId)}</bdi></td>}<td><bdi>{r.recipientName ?? '–'}</bdi></td>
              <td><StatusChip status={RUN_CHIP[r.status]} label={t(`sched.run.${r.status}`)} />{r.errorKey && <div className="erp-small">{server(r.errorKey) ?? r.errorKey}</div>}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </ScrollRegion>
  );
}
