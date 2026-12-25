// Held salaries waiting for a run of their own (slice S1.62b Build items 10 and 13; FR-HRM-PAY-09, FR-XM-05, R-179): holds released after their run locked whose release asked to be
// paid now. A held-salary release run of one of the pay group's open periods pays each one exactly as calculated (the held result's net, one line on a pass-through component that
// counts in no tax, contribution or other base); it then goes through review, approval, lock and its payment batch like any run. Shown only when something waits.
import { useState } from 'react';
import { useNavigate } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, ScrollRegion, SelectField, useToast, type Option } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { offCycleApi } from '../../api/offcycle';
import { payApi } from '../../api/pay';
import { useShell } from '../../shell/context';
import { useRefusal } from './run-support';
import { useAmount, useDay } from './offcycle-support';

export function ReleaseRunPanel({ groupId, companyId, currency }: { groupId: string; companyId: string; currency: string }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const { can, writable } = useShell();
  const day = useDay();
  const amount = useAmount();
  const { numbers } = useLocaleSettings();
  const [period, setPeriod] = useState<string | null>(null);
  const [component, setComponent] = useState<string | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const waiting = useQuery({ queryKey: ['hrm', 'offcycle', 'releases', groupId], queryFn: ({ signal }) => offCycleApi.waitingHolds(groupId, signal) });
  const items = waiting.data?.items ?? [];
  const canMake = writable && can('hrm.pay.run');
  const calendar = useQuery({ queryKey: ['hrm', 'pay', 'calendar', groupId, null], queryFn: () => payApi.calendar(groupId, null), enabled: items.length > 0 && canMake });
  const components = useQuery({ queryKey: ['hrm', 'pay', 'components', companyId], queryFn: () => offCycleApi.components(companyId), enabled: items.length > 0 && canMake });
  const periods = (calendar.data?.items ?? []).filter((p) => p.status !== 'closed');
  // Review S1.62 finding 5: a release run pays only salaries held in its period or earlier, so the latest open period is the default and later holds wait.
  const latest = periods.reduce<(typeof periods)[number] | undefined>((a, p) => (!a || p.startDate > a.startDate ? p : a), undefined);
  const chosen = periods.find((p) => p.id === period) ?? latest;
  const chosenPeriod = chosen?.id ?? null;
  const payable = chosen ? items.filter((h) => h.periodStart <= chosen.startDate) : [];
  const later = items.length - payable.length;
  const periodOptions: Option[] = periods.map((p) => ({ id: p.id, label: `${p.periodNo} · ${day(p.startDate)} – ${day(p.endDate)}` }));
  const componentOptions: Option[] = (components.data?.items ?? []).filter((c) => c.isActive !== false && (c.kind === 'earning' || c.kind === 'reimbursement')).map((c) => ({ id: c.id, label: c.code }));
  const making = useMutation({
    mutationFn: () => offCycleApi.createRun({ payGroupId: groupId, payPeriodId: chosenPeriod ?? '', kind: 'held_release', holdIds: payable.map((h) => h.holdId), releaseComponentId: component ?? '' }),
    onSuccess: async (run) => {
      setProblem(null);
      toast.success(t('ofc.release.made', { run: run.runNo ?? '', count: formatInteger(run.members ?? 0, numbers) }));
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'offcycle'] });
      void navigate(`/payroll/runs/${run.id}`);
    },
    onError: (e) => setProblem(refusal(e)),
  });

  if (!waiting.isSuccess || items.length === 0) return null; // nothing waits (or the list is not the person's): the holds table below says the rest
  return (
    <section className="erp-stack" aria-labelledby="ofc-release-title">
      <h2 id="ofc-release-title">{t('ofc.release.title')}</h2>
      <p className="erp-muted">{t('ofc.release.help')}</p>
      {problem && <Banner tone="danger">{problem}</Banner>}
      <ScrollRegion label={t('ofc.release.table')}>
        <table className="erp-table erp-run-table">
          <caption className="erp-visually-hidden">{t('ofc.release.table')}</caption>
          <thead>
            <tr><th scope="col">{t('ofc.col.employee')}</th><th scope="col">{t('ofc.col.run')}</th><th scope="col">{t('ofc.col.period')}</th><th scope="col">{t('ofc.hold.net')}</th></tr>
          </thead>
          <tbody>
            {items.map((h) => (
              <tr key={h.holdId}>
                <td><bdi>{h.employeeNo ?? ''}</bdi></td>
                <td><bdi>{h.heldRunNo}</bdi></td>
                <td>{day(h.periodStart)}</td>
                <td>{h.net === undefined ? <span className="erp-muted">{t('ofc.hidden')}</span> : amount(h.net, currency)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </ScrollRegion>
      {canMake && (
        <>
          {periodOptions.length > 0 && chosenPeriod && <SelectField label={t('ofc.claims.period')} options={periodOptions} value={chosenPeriod} onChange={setPeriod} />}
          {chosen && later > 0 && <p className="erp-muted">{t('ofc.release.later', { count: formatInteger(later, numbers) })}</p>}
          <SelectField label={t('ofc.release.component')} help={t('ofc.release.component.help')} options={componentOptions} {...(component ? { value: component } : {})} onChange={setComponent} isRequired />
          <div>
            <Button variant="primary" isPending={making.isPending} isDisabled={!component || !chosenPeriod || payable.length === 0} onPress={() => making.mutate()}>
              {t('ofc.release.make', { count: formatInteger(payable.length, numbers) })}
            </Button>
          </div>
        </>
      )}
    </section>
  );
}
