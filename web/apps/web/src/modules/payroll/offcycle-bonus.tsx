// Bonus batches (slice S1.39b Build items 7 and 10; FR-HRM-PAY-08): a bonus policy of the company, the pay period and the day the rule is read on, a preview the server works out from
// the policy (every line says how it was found), people left out by payroll, and the request that a second person approves. On approval the server either adds the bonus to the open
// regular run of the period or makes a bonus run beside it. The tax treatment of the bonus is the component's own, a named input of the country pack (AS-4): nothing is assumed here.
import { useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, CheckboxField, DateField, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, useToast, type Option } from '@erp/ui';
import { formatDateTime, formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { offCycleApi, type BonusPreview } from '../../api/offcycle';
import { payApi } from '../../api/pay';
import { policiesApi } from '../../api/policies';
import { useShell } from '../../shell/context';
import { useRefusal } from './run-support';
import { useAmount, useDay, useOffCycleCodes } from './offcycle-support';

export function BonusTab({ groupId, companyId }: { groupId: string; companyId: string }) {
  const { t, server } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const { can, writable } = useShell();
  const day = useDay();
  const amount = useAmount();
  const { numbers, locale } = useLocaleSettings();
  const [policy, setPolicy] = useState<string | null>(null);
  const [period, setPeriod] = useState<string | null>(null);
  const [asOf, setAsOf] = useState<CalendarDate | null>(null);
  const [excluded, setExcluded] = useState<string[]>([]);
  const [preview, setPreview] = useState<BonusPreview | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const policies = useQuery({ queryKey: ['hrm', 'policies', companyId], queryFn: () => policiesApi.list(companyId) });
  const calendar = useQuery({ queryKey: ['hrm', 'pay', 'calendar', groupId, null], queryFn: () => payApi.calendar(groupId, null) });
  const canManage = writable && can('hrm.pay.bonus.manage');
  const policyOptions: Option[] = useMemo(() => (policies.data ?? []).filter((p) => p.policyType === 'bonus' && p.isActive)
    .map((p) => ({ id: p.id, label: p.nameI18n[locale] ?? p.nameI18n.en ?? p.code, detail: p.code })), [policies.data, locale]);
  const periods = (calendar.data?.items ?? []).filter((p) => p.status !== 'closed');
  const periodOptions: Option[] = periods.map((p) => ({ id: p.id, label: `${p.periodNo} · ${day(p.startDate)} – ${day(p.endDate)}` }));
  const reset = () => { setPreview(null); setProblem(null); };
  const ready = policy !== null && period !== null && asOf !== null;

  const previewing = useMutation({
    mutationFn: (left: string[]) => offCycleApi.bonusPreview(policy ?? '', period ?? '', asOf?.toString() ?? '', left),
    onSuccess: (answer) => { setProblem(null); setPreview(answer); },
    onError: (e) => { setPreview(null); setProblem(refusal(e)); },
  });
  const submitting = useMutation({
    mutationFn: () => offCycleApi.bonusSubmit(policy ?? '', period ?? '', asOf?.toString() ?? '', excluded),
    onSuccess: async () => {
      toast.success(t('ofc.sentForApproval'));
      setPreview(null);
      setExcluded([]);
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'offcycle', 'bonus'] });
    },
    onError: (e) => setProblem(refusal(e)),
  });
  const toggle = (id: string, include: boolean) => {
    const next = include ? excluded.filter((x) => x !== id) : [...excluded, id];
    setExcluded(next);
    previewing.mutate(next);
  };

  if (policies.isPending || calendar.isPending) return <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('ofc.loading')}</span></>;
  if (policies.isError || calendar.isError) {
    return <ErrorPanel message={t('ofc.error')} action={<Button variant="secondary" onPress={() => { void policies.refetch(); void calendar.refetch(); }}>{t('ofc.retry')}</Button>} />;
  }
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('ofc.bonus.help')}</p>
      {policyOptions.length === 0 ? <EmptyState title={t('ofc.bonus.noPolicy')} /> : (
        <div className="erp-stack">
          <SelectField label={t('ofc.bonus.policy')} options={policyOptions} {...(policy ? { value: policy } : {})} onChange={(v) => { setPolicy(v); reset(); }} isRequired />
          {periodOptions.length === 0 ? <p className="erp-muted" role="status">{t('ofc.bonus.noPeriod')}</p> : (
            <SelectField label={t('ofc.bonus.period')} options={periodOptions} {...(period ? { value: period } : {})} isRequired
              onChange={(v) => { setPeriod(v); reset(); const p = periods.find((x) => x.id === v); if (p && asOf === null) setAsOf(parseDate(p.endDate.slice(0, 10))); }} />
          )}
          <DateField label={t('ofc.bonus.asOf')} help={t('ofc.bonus.asOf.help')} isRequired value={asOf} onChange={(v) => { setAsOf(v ? parseDate(v.toString()) : null); reset(); }} />
          {canManage && <div className="erp-row"><Button variant="primary" isDisabled={!ready} isPending={previewing.isPending} onPress={() => { setExcluded([]); previewing.mutate([]); }}>{t('ofc.bonus.preview')}</Button></div>}
        </div>
      )}
      {problem && <Banner tone="danger">{problem}</Banner>}
      {preview && (
        <section aria-label={t('ofc.bonus.preview.title')} className="erp-stack">
          <h3 className="erp-h4">{t('ofc.bonus.preview.title')}</h3>
          <dl className="erp-run-facts">
            <dt>{t('ofc.bonus.target')}</dt><dd>{preview.target === 'regular' ? t('ofc.bonus.target.regular') : t('ofc.bonus.target.bonus')}</dd>
            <dt>{t('ofc.col.component')}</dt><dd><bdi>{preview.componentCode}</bdi></dd>
            <dt>{t('ofc.bonus.employees')}</dt><dd>{formatInteger(preview.employees, numbers)}</dd>
            <dt>{t('ofc.bonus.total')}</dt><dd>{amount(preview.total, preview.currencyCode)}</dd>
          </dl>
          {preview.lines.length === 0 ? <EmptyState title={t('ofc.bonus.preview.empty')} /> : (
            <ScrollRegion label={t('ofc.bonus.preview.table')}>
              <table className="erp-table erp-run-table">
                <caption className="erp-visually-hidden">{t('ofc.bonus.preview.table')}</caption>
                <thead><tr><th scope="col">{t('ofc.bonus.include')}</th><th scope="col">{t('ofc.bonus.basis')}</th><th scope="col">{t('ofc.col.amount')}</th><th scope="col">{t('ofc.bonus.explanation')}</th></tr></thead>
                <tbody>
                  {preview.lines.map((l) => (
                    <tr key={l.employmentId}>
                      <td><CheckboxField label={l.employeeNo} isSelected={!excluded.includes(l.employmentId)} isDisabled={!canManage || previewing.isPending} onChange={(on) => toggle(l.employmentId, on)} /></td>
                      <td>{amount(l.basisAmount, preview.currencyCode)}</td>
                      <td>{amount(l.amount, preview.currencyCode)}</td>
                      <td>{l.problem ? <span>{server(l.problem) ?? l.problem}</span> : <bdi>{l.explanation}</bdi>}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </ScrollRegion>
          )}
          {excluded.length > 0 && <p className="erp-muted" role="status">{t('ofc.bonus.excluded', { count: formatInteger(excluded.length, numbers) })}</p>}
          {canManage && <div className="erp-row"><Button variant="primary" isPending={submitting.isPending} isDisabled={previewing.isPending || preview.employees === 0} onPress={() => submitting.mutate()}>{t('ofc.bonus.submit')}</Button></div>}
        </section>
      )}
      {period && <Released periodId={period} />}
    </div>
  );
}

function Released({ periodId }: { periodId: string }) {
  const { t } = useText();
  const amount = useAmount();
  const codes = useOffCycleCodes();
  const { numbers, locale, timeZone } = useLocaleSettings();
  const batches = useQuery({ queryKey: ['hrm', 'offcycle', 'bonus', periodId], queryFn: ({ signal }) => offCycleApi.bonusBatches(periodId, signal) });
  if (batches.isPending) return <Skeleton lines={3} />;
  if (batches.isError) {
    return <ErrorPanel message={t('ofc.error')} reference={batches.error instanceof ApiProblem ? batches.error.reference : null}
      action={<Button variant="secondary" onPress={() => { void batches.refetch(); }}>{t('ofc.retry')}</Button>} />;
  }
  const n = (v: number) => formatInteger(v, numbers);
  return (
    <section aria-label={t('ofc.bonus.released')} className="erp-stack">
      <h3 className="erp-h4">{t('ofc.bonus.released')}</h3>
      {batches.data.items.length === 0 ? <EmptyState title={t('ofc.bonus.released.empty')} /> : (
        <ScrollRegion label={t('ofc.bonus.released.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('ofc.bonus.released.table')}</caption>
            <thead>
              <tr>
                <th scope="col">{t('ofc.bonus.policy')}</th><th scope="col">{t('ofc.bonus.target')}</th><th scope="col">{t('ofc.col.run')}</th><th scope="col">{t('ofc.bonus.employees')}</th>
                <th scope="col">{t('ofc.bonus.state')}</th><th scope="col">{t('ofc.bonus.total')}</th><th scope="col">{t('ofc.bonus.releasedAt')}</th>
              </tr>
            </thead>
            <tbody>
              {batches.data.items.map((b) => (
                <tr key={b.batchId}>
                  <td><bdi>{b.policyCode ?? ''}</bdi></td>
                  <td>{codes.kind(b.target)}</td>
                  <td><bdi>{b.runNo ?? ''}</bdi></td>
                  <td>{n(b.employees)}</td>
                  <td>{t('ofc.bonus.state.text', { pending: n(b.pending), consumed: n(b.consumed), cancelled: n(b.cancelled) })}</td>
                  <td>{b.total === undefined ? <span className="erp-muted">{t('ofc.hidden')}</span> : amount(b.total, b.currencyCode)}</td>
                  <td>{formatDateTime(b.releasedAt, locale === 'ur' ? 'ur' : 'en', timeZone, numbers)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
    </section>
  );
}
