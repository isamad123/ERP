// Pending retroactive adjustments of a pay group (slice S1.39b Build item 10; CR-112 S1.39a detail m, FR-HRM-PAY-16): what the next run will pay as arrears, when it was worked out and why,
// and the two decisions payroll may ask for: defer an adjustment past a run, or cancel it. Both wait for a second person; the server checks everything again when it is approved.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Button, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip, useToast, type Option } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { offCycleApi, type RetroView } from '../../api/offcycle';
import { useShell } from '../../shell/context';
import { ReasonDialog, useAmount, useDay, useOffCycleCodes } from './offcycle-support';

const OPEN = ['created', 'inputs_imported', 'calculated', 'validated'];
const PAYS_RETRO = ['regular', 'correction', 'final_settlement'];

export function RetroTab({ groupId }: { groupId: string }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { can, writable } = useShell();
  const day = useDay();
  const amount = useAmount();
  const codes = useOffCycleCodes();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const [status, setStatus] = useState('pending');
  const [acting, setActing] = useState<{ row: RetroView; action: 'defer' | 'cancel' | 'explain' } | null>(null);
  const list = useQuery({ queryKey: ['hrm', 'offcycle', 'retro', groupId, status], queryFn: ({ signal }) => offCycleApi.retro(groupId, status, signal) });
  const canAct = writable && can('hrm.pay.retro.adjust');
  const canExplain = can('hrm.pay.results.read');
  const statuses: Option[] = ['pending', 'applied', 'cancelled'].map((s) => ({ id: s, label: t(`ofc.retro.status.${s}` as 'ofc.retro.status.pending') }));

  if (list.isPending) return <><Skeleton lines={5} /><span className="erp-visually-hidden" role="status">{t('ofc.loading')}</span></>;
  if (list.isError) {
    const denied = list.error instanceof ApiProblem && list.error.status === 403;
    return <ErrorPanel message={denied ? t('ofc.denied') : t('ofc.error')} reference={list.error instanceof ApiProblem ? list.error.reference : null}
      action={denied ? undefined : <Button variant="secondary" onPress={() => { void list.refetch(); }}>{t('ofc.retry')}</Button>} />;
  }
  const items = list.data.items;
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('ofc.retro.help')}</p>
      <SelectField label={t('ofc.retro.status')} options={statuses} value={status} onChange={setStatus} />
      {items.length === 0 ? <EmptyState title={t('ofc.retro.empty')} /> : (
        <ScrollRegion label={t('ofc.retro.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('ofc.retro.table')}</caption>
            <thead>
              <tr>
                <th scope="col">{t('ofc.col.employee')}</th><th scope="col">{t('ofc.col.component')}</th><th scope="col">{t('ofc.col.period')}</th>
                <th scope="col">{t('ofc.col.amount')}</th><th scope="col">{t('ofc.col.cause')}</th><th scope="col">{t('ofc.col.workedOut')}</th>
                <th scope="col">{t('ofc.col.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('ofc.col.actions')}</span></th>
              </tr>
            </thead>
            <tbody>
              {items.map((r) => (
                <tr key={r.id}>
                  <td><bdi>{r.employeeNo}</bdi></td>
                  <td><bdi>{r.componentCode}</bdi></td>
                  <td>{t('ofc.period', { start: day(r.periodStart), end: day(r.periodEnd) })}<br /><span className="erp-muted">{t('ofc.retro.from', { run: r.originalRunNo })}</span></td>
                  <td>{r.amount === undefined ? <span className="erp-muted">{t('ofc.hidden')}</span> : amount(r.amount, r.currencyCode)}</td>
                  <td>{codes.cause(r.causeType)}</td>
                  <td>{formatDateTime(r.workedOutAt, locale === 'ur' ? 'ur' : 'en', timeZone, numbers)}</td>
                  <td><StatusChip status={r.status === 'pending' ? 'pending' : r.status === 'applied' ? 'active' : 'inactive'} label={t(`ofc.retro.status.${r.status}` as 'ofc.retro.status.pending')} />{r.appliedInRunNo && <><br /><bdi>{r.appliedInRunNo}</bdi></>}</td>
                  <td>
                    <div className="erp-row erp-wrap">
                      {canExplain && <Button variant="secondary" aria-label={t('ofc.retro.explain.aria', { employee: r.employeeNo, component: r.componentCode })} onPress={() => setActing({ row: r, action: 'explain' })}>{t('ofc.retro.explain')}</Button>}
                      {canAct && r.status === 'pending' && (<>
                        <Button variant="secondary" aria-label={t('ofc.retro.defer.aria', { employee: r.employeeNo, component: r.componentCode })} onPress={() => setActing({ row: r, action: 'defer' })}>{t('ofc.retro.defer')}</Button>
                        <Button variant="secondary" aria-label={t('ofc.retro.cancel.aria', { employee: r.employeeNo, component: r.componentCode })} onPress={() => setActing({ row: r, action: 'cancel' })}>{t('ofc.retro.cancel')}</Button>
                      </>)}
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {acting?.action === 'cancel' && (
        <ReasonDialog title={t('ofc.retro.cancel.title')} help={t('ofc.retro.cancel.help')} action={t('ofc.send')} onClose={() => setActing(null)}
          send={(reason) => offCycleApi.cancelAdjustment(acting.row.id, reason)}
          onDone={async () => { setActing(null); toast.success(t('ofc.sentForApproval')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'offcycle', 'retro'] }); }} />
      )}
      {acting?.action === 'explain' && <ExplainDialog row={acting.row} onClose={() => setActing(null)} />}
      {acting?.action === 'defer' && <DeferDialog row={acting.row} groupId={groupId} onClose={() => setActing(null)}
        onDone={async () => { setActing(null); toast.success(t('ofc.sentForApproval')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'offcycle', 'retro'] }); }} />}
    </div>
  );
}

/** Defer past one open run of the group: the run is chosen from the runs that would pay it (the server checks again). */
function DeferDialog({ row, groupId, onClose, onDone }: { row: RetroView; groupId: string; onClose: () => void; onDone: () => Promise<void> }) {
  const { t } = useText();
  const codes = useOffCycleCodes();
  const [run, setRun] = useState<string | null>(null);
  const runs = useQuery({ queryKey: ['hrm', 'offcycle', 'runs', groupId], queryFn: ({ signal }) => offCycleApi.runs(groupId, signal) });
  const options: Option[] = (runs.data?.items ?? []).filter((r) => OPEN.includes(r.status) && PAYS_RETRO.includes(r.kind)).map((r) => ({ id: r.id, label: `${r.runNo} · ${codes.kind(r.kind)}` }));
  return (
    <ReasonDialog title={t('ofc.retro.defer.title')} help={t('ofc.retro.defer.help', { employee: row.employeeNo, component: row.componentCode })} action={t('ofc.send')} ready={run !== null}
      onClose={onClose} onDone={onDone} send={(reason) => offCycleApi.defer(row.id, run ?? '', reason)}>
      {runs.isSuccess && options.length === 0 && <p className="erp-muted" role="status">{t('ofc.retro.defer.noRun')}</p>}
      {options.length > 0 && <SelectField label={t('ofc.retro.defer.run')} options={options} {...(run ? { value: run } : {})} onChange={setRun} isRequired />}
    </ReasonDialog>
  );
}

/**
 * How an adjustment was found: the S1.39a preview works the adjustment's period out again with today's facts (nothing is written) and shows, for its component, what was paid, what
 * it should be, what earlier adjustments already carry and the working steps. When facts changed since the adjustment was written, the figures can differ; the dialog says so.
 */
function ExplainDialog({ row, onClose }: { row: RetroView; onClose: () => void }) {
  const { t, server } = useText();
  const amount = useAmount();
  const day = useDay();
  const answer = useQuery({ queryKey: ['hrm', 'offcycle', 'explain', row.id], queryFn: ({ signal }) => offCycleApi.workedOut(row.employmentId, row.periodStart.slice(0, 10), signal) });
  const period = answer.data?.periods.find((p) => p.start.slice(0, 10) === row.periodStart.slice(0, 10));
  const differences = period?.differences.filter((d) => d.componentId === row.componentId) ?? [];
  const steps = period?.steps.filter((s) => s.component === row.componentCode) ?? [];
  const money = (v: number) => amount(v, row.currencyCode);
  return (
    <Dialog title={t('ofc.retro.explain.title', { employee: row.employeeNo, component: row.componentCode })} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => <Button variant="secondary" onPress={onClose}>{t('ofc.cancel')}</Button>}>
      <div className="erp-stack">
        <p className="erp-muted">{t('ofc.retro.explain.help', { start: day(row.periodStart), end: day(row.periodEnd) })}</p>
        {answer.isPending && <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('ofc.loading')}</span></>}
        {answer.isError && <ErrorPanel message={answer.error instanceof ApiProblem && answer.error.status === 403 ? t('ofc.denied') : t('ofc.error')} reference={answer.error instanceof ApiProblem ? answer.error.reference : null} />}
        {answer.isSuccess && !period && <p role="status">{t('ofc.retro.explain.none')}</p>}
        {period && period.problems.length > 0 && <ul>{period.problems.map((p) => <li key={`${p.key}|${p.subject ?? ''}`}>{server(p.key) ?? p.key}</li>)}</ul>}
        {period && (
          <dl className="erp-run-facts">
            {differences.map((d) => (
              <div key={d.componentId}>
                <dt>{t('ofc.retro.explain.paid')}</dt><dd>{money(d.paid)}</dd>
                <dt>{t('ofc.retro.explain.shouldBe')}</dt><dd>{money(d.shouldBe)}</dd>
                <dt>{t('ofc.retro.explain.adjusted')}</dt><dd>{money(d.adjusted)}</dd>
                <dt>{t('ofc.retro.explain.difference')}</dt><dd>{money(d.difference)}</dd>
              </div>
            ))}
          </dl>
        )}
        {period && differences.length === 0 && <p role="status">{t('ofc.retro.explain.noDifference')}</p>}
        {steps.length > 0 && (
          <section aria-label={t('ofc.retro.explain.steps')} className="erp-stack">
            <h3 className="erp-h4">{t('ofc.retro.explain.steps')}</h3>
            <ol>{steps.map((s, i) => <li key={`${s.step}-${String(i)}`}><bdi>{s.text}</bdi></li>)}</ol>
          </section>
        )}
        {differences.length > 0 && row.amount !== undefined && differences.every((d) => d.difference !== row.amount) && <p className="erp-muted" role="status">{t('ofc.retro.explain.changed')}</p>}
      </div>
    </Dialog>
  );
}
