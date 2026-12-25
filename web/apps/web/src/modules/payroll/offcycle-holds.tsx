// Salary holds (slice S1.39b Build items 8 and 10; FR-HRM-PAY-09, R-179): whose pay is held, from which run and why, and the release a second person approves. A hold released before
// its run locks goes back into that run; one released after is paid with the next regular run of the pay group (never by a separate payment route in 1.0, CR-124). A hold still active
// when the tax year has moved on is marked, because its tax was worked out in the year of its own period. S1.62b: where the company offers it, a release after the lock may ask to be
// paid now by a held-salary release run (the original result, unchanged), and the holds waiting for such a run are paid by one made here (ReleaseRunPanel).
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip, useToast, type Option } from '@erp/ui';
import { formatDateTime, formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { offCycleApi, type HoldView } from '../../api/offcycle';
import { useShell } from '../../shell/context';
import { ReleaseRunPanel } from './offcycle-release';
import { ReasonDialog, useAmount, useDay } from './offcycle-support';

export function HoldsTab({ groupId, currency, companyId }: { groupId: string; currency: string; companyId: string | null }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { can, writable } = useShell();
  const day = useDay();
  const amount = useAmount();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const [status, setStatus] = useState('active');
  const [releasing, setReleasing] = useState<HoldView | null>(null);
  const [payNow, setPayNow] = useState(false);
  const list = useQuery({ queryKey: ['hrm', 'offcycle', 'holds', groupId, status], queryFn: ({ signal }) => offCycleApi.holds(status === 'all' ? null : status, groupId, signal) });
  const canRelease = writable && can('hrm.pay.hold.manage');
  const statuses: Option[] = ['active', 'released', 'released_paid', 'all'].map((s) => ({ id: s, label: t(`ofc.hold.status.${s}` as 'ofc.hold.status.active') }));

  if (list.isPending) return <><Skeleton lines={5} /><span className="erp-visually-hidden" role="status">{t('ofc.loading')}</span></>;
  if (list.isError) {
    const denied = list.error instanceof ApiProblem && list.error.status === 403;
    return <ErrorPanel message={denied ? t('ofc.denied') : t('ofc.error')} reference={list.error instanceof ApiProblem ? list.error.reference : null}
      action={denied ? undefined : <Button variant="secondary" onPress={() => { void list.refetch(); }}>{t('ofc.retry')}</Button>} />;
  }
  const items = list.data.items;
  const crossing = items.filter((h) => h.crossesTaxYear).length;
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('ofc.hold.help')}</p>
      {companyId && can('hrm.pay.hold.manage') && <ReleaseRunPanel groupId={groupId} companyId={companyId} currency={currency} />}
      <SelectField label={t('ofc.hold.status')} options={statuses} value={status} onChange={setStatus} />
      {crossing > 0 && <Banner tone="warning">{t('ofc.hold.crossesYear', { count: formatInteger(crossing, numbers) })}</Banner>}
      {items.length === 0 ? <EmptyState title={t('ofc.hold.empty')} /> : (
        <ScrollRegion label={t('ofc.hold.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('ofc.hold.table')}</caption>
            <thead>
              <tr>
                <th scope="col">{t('ofc.col.employee')}</th><th scope="col">{t('ofc.col.run')}</th><th scope="col">{t('ofc.col.period')}</th><th scope="col">{t('ofc.reason')}</th>
                <th scope="col">{t('ofc.hold.heldAt')}</th><th scope="col">{t('ofc.col.status')}</th><th scope="col">{t('ofc.hold.net')}</th><th scope="col">{t('ofc.hold.paidIn')}</th>
                <th scope="col"><span className="erp-visually-hidden">{t('ofc.col.actions')}</span></th>
              </tr>
            </thead>
            <tbody>
              {items.map((h) => (
                <tr key={h.id}>
                  <td><bdi>{h.employeeNo}</bdi></td>
                  <td><bdi>{h.runNo}</bdi></td>
                  <td>{t('ofc.period', { start: day(h.periodStart), end: day(h.periodEnd) })}</td>
                  <td><bdi>{h.reason}</bdi></td>
                  <td>{formatDateTime(h.heldAt, locale === 'ur' ? 'ur' : 'en', timeZone, numbers)}</td>
                  <td>
                    <StatusChip status={h.status === 'active' ? 'on_hold' : 'inactive'}
                      label={h.status === 'active' ? t('ofc.hold.status.active') : h.status === 'released_paid' ? t('ofc.hold.status.released_paid') : t('ofc.hold.status.released')} />
                    {h.crossesTaxYear && <><br /><span className="erp-muted">{t('ofc.hold.crossesYear.row')}</span></>}
                  </td>
                  <td>{h.net === undefined ? <span className="erp-muted">{t('ofc.hidden')}</span> : amount(h.net, currency)}</td>
                  <td>{h.paidInRunId ? t('ofc.hold.paidIn.text', { status: h.paymentStatus ?? '' })
                    : h.releaseRunId ? t('ofc.hold.paidIn.releaseRun')
                    : h.status === 'released' && h.releaseMode === 'separate_run' ? t('ofc.hold.paidIn.waitingRun')
                    : h.status === 'released' ? t('ofc.hold.paidIn.waiting') : ''}</td>
                  <td>
                    {canRelease && h.status === 'active' && (
                      <Button variant="secondary" aria-label={t('ofc.hold.release.aria', { employee: h.employeeNo })} onPress={() => setReleasing(h)}>{t('ofc.hold.release')}</Button>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {releasing && (
        <ReasonDialog title={t('ofc.hold.release.title')} help={t(before(releasing) ? 'ofc.hold.release.help.before' : 'ofc.hold.release.help.after', { employee: releasing.employeeNo })}
          action={t('ofc.send')} onClose={() => { setReleasing(null); setPayNow(false); }} send={(reason) => offCycleApi.release(releasing.id, reason, payNow && !before(releasing) && releasing.separateRunOffered === true)}
          onDone={async () => { setReleasing(null); setPayNow(false); toast.success(t('ofc.sentForApproval')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'offcycle', 'holds'] }); }}>
          {!before(releasing) && releasing.separateRunOffered === true && <CheckboxField label={t('ofc.hold.release.payNow')} help={t('ofc.hold.release.payNow.help')} isSelected={payNow} onChange={setPayNow} />}
        </ReasonDialog>
      )}
    </div>
  );
}

/** Whether the held run is not locked yet (a release then gives the employee back to that run). */
const before = (h: HoldView) => ['created', 'inputs_imported', 'calculated', 'validated', 'in_review', 'approved'].includes(h.runStatus);
