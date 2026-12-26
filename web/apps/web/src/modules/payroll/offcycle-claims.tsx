// Expense claims to pay (slice S1.62b Build items 9 and 13; FR-HRM-EXP-06, R-179, R-385): the approved claims routed to a payment batch that no run pays yet, for a pay group and
// one of its open periods, and the expense payment run that pays the ones chosen. The run then goes through the same stages, approval, lock, payment batch and bank reply as any run;
// each claim is marked paid or failed as its payment line is. A claim a run cannot pay (no usable reimbursement component) is listed with the reason and cannot be chosen.
import { useMemo, useState } from 'react';
import { useNavigate } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, useToast, type Option } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { offCycleApi } from '../../api/offcycle';
import { payApi } from '../../api/pay';
import { useShell } from '../../shell/context';
import { useRefusal } from './run-support';
import { useAmount, useDay } from './offcycle-support';

export function ClaimsTab({ groupId }: { groupId: string }) {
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
  const [left, setLeft] = useState<string[]>([]);
  const [problem, setProblem] = useState<string | null>(null);
  const calendar = useQuery({ queryKey: ['hrm', 'pay', 'calendar', groupId, null], queryFn: () => payApi.calendar(groupId, null) });
  const periods = (calendar.data?.items ?? []).filter((p) => p.status !== 'closed');
  const chosenPeriod = periods.find((p) => p.id === period)?.id ?? periods[0]?.id ?? null;
  const list = useQuery({
    queryKey: ['hrm', 'offcycle', 'claims', groupId, chosenPeriod],
    queryFn: ({ signal }) => offCycleApi.waitingClaims(groupId, chosenPeriod ?? '', signal),
    enabled: chosenPeriod !== null,
  });
  const payable = useMemo(() => (list.data?.items ?? []).filter((c) => c.problem === null), [list.data]);
  const chosen = payable.filter((c) => !left.includes(c.claimId));
  const canPay = writable && can('hrm.pay.expense_payment.create') && can('hrm.pay.run');
  const making = useMutation({
    mutationFn: () => offCycleApi.createRun({ payGroupId: groupId, payPeriodId: chosenPeriod ?? '', kind: 'expense_payment', claimIds: chosen.map((c) => c.claimId) }),
    onSuccess: async (run) => {
      setProblem(null);
      setLeft([]);
      toast.success(t('ofc.claims.made', { run: run.runNo ?? '', count: formatInteger(run.members ?? 0, numbers) }));
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'offcycle', 'claims'] });
      void navigate(`/payroll/runs/${run.id}`);
    },
    onError: (e) => setProblem(refusal(e)),
  });
  const periodOptions: Option[] = periods.map((p) => ({ id: p.id, label: `${p.periodNo} · ${day(p.startDate)} – ${day(p.endDate)}` }));

  if (calendar.isPending || (chosenPeriod !== null && list.isPending)) return <><Skeleton lines={5} /><span className="erp-visually-hidden" role="status">{t('ofc.loading')}</span></>;
  const failed = calendar.isError ? calendar.error : list.isError ? list.error : null;
  if (failed) {
    const denied = failed instanceof ApiProblem && failed.status === 403;
    return <ErrorPanel message={denied ? t('ofc.denied') : t('ofc.error')} reference={failed instanceof ApiProblem ? failed.reference : null}
      action={denied ? undefined : <Button variant="secondary" onPress={() => { void calendar.refetch(); void list.refetch(); }}>{t('ofc.retry')}</Button>} />;
  }
  if (chosenPeriod === null) return <EmptyState title={t('ofc.claims.noPeriod')} />;
  const items = list.data?.items ?? [];
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('ofc.claims.help')}</p>
      <SelectField label={t('ofc.claims.period')} options={periodOptions} value={chosenPeriod} onChange={(v) => { setPeriod(v); setLeft([]); setProblem(null); }} />
      {problem && <Banner tone="danger">{problem}</Banner>}
      {(list.data?.hidden ?? 0) > 0 && <p className="erp-muted">{t('ofc.claims.hidden', { count: formatInteger(list.data?.hidden ?? 0, numbers) })}</p>}
      {items.length === 0 ? <EmptyState title={t('ofc.claims.empty')} /> : (
        <ScrollRegion label={t('ofc.claims.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('ofc.claims.table')}</caption>
            <thead>
              <tr>
                <th scope="col">{t('ofc.claims.pay')}</th><th scope="col">{t('ofc.claims.claim')}</th><th scope="col">{t('ofc.col.employee')}</th>
                <th scope="col">{t('ofc.claims.title')}</th><th scope="col">{t('ofc.claims.amount')}</th>
              </tr>
            </thead>
            <tbody>
              {items.map((c) => (
                <tr key={c.claimId}>
                  <td>
                    {c.problem === null
                      ? <CheckboxField label={t('ofc.claims.include', { claim: c.claimNo })} isSelected={!left.includes(c.claimId)} isDisabled={!canPay}
                          onChange={(on) => setLeft(on ? left.filter((x) => x !== c.claimId) : [...left, c.claimId])} />
                      : <span className="erp-muted">{t('ofc.claims.problem')}</span>}
                  </td>
                  <td><bdi>{c.claimNo}</bdi></td>
                  <td><bdi>{c.employeeNo ?? ''}</bdi></td>
                  <td><bdi>{c.title ?? ''}</bdi></td>
                  <td>{(c.payable ?? c.approvedTotal) === undefined ? <span className="erp-muted">{t('ofc.hidden')}</span> : amount((c.payable ?? c.approvedTotal) as number, c.currencyCode)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {canPay && payable.length > 0 && (
        <div>
          <Button variant="primary" isPending={making.isPending} isDisabled={chosen.length === 0} onPress={() => making.mutate()}>
            {t('ofc.claims.make', { count: formatInteger(chosen.length, numbers) })}
          </Button>
        </div>
      )}
    </div>
  );
}
