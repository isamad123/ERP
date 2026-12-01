// The gratuity a person has earned (slice S1.37 Build items 7, 9 and 10; FR-HRM-PAY-26, FR-HRM-CMP-07, GHR-06): a tab of the employee profile for people with the gratuity permission.
// The date defaults to the company's today (the server decides it); a person who may read policies can preview a draft version of a gratuity policy of the company (the server works it
// out and saves nothing). Every figure and step is the server's; without the salary class the amount, the wage and the steps are not in the answer and the panel says so. A missing
// rule is shown as "rule not configured", never as zero.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, DateField, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, type Option } from '@erp/ui';
import { formatDate, formatDecimal, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { contributionsApi, type GratuityAnswer } from '../../api/contributions';
import { policiesApi } from '../../api/policies';
import { useShell } from '../../shell/context';
import { isDenied, useAmount, useRefusal } from './contributions-support';
import './pay-messages';
import './contributions.css';

export default function GratuityPanel({ employmentId, companyId }: { employmentId: string; companyId: string }) {
  const { t } = useText();
  const refusal = useRefusal();
  const { can } = useShell();
  const [day, setDay] = useState<CalendarDate | null>(null);
  const [asOf, setAsOf] = useState<string | null>(null);
  const [version, setVersion] = useState('');
  const canPreview = can('hrm.policies.read', companyId);
  const drafts = useQuery({
    queryKey: ['hrm', 'gratuity-drafts', companyId], enabled: canPreview, retry: false,
    queryFn: async (): Promise<Option[]> => {
      const policies = (await policiesApi.list(companyId)).filter((p) => p.policyType === 'gratuity' && p.isActive);
      const views = await Promise.all(policies.map((p) => policiesApi.detail(p.id)));
      return views.flatMap((v) => v.versions.filter((x) => x.status === 'draft').map((x) => ({ id: x.id, label: `${v.code} v${x.version}` })));
    },
  });
  const figure = useQuery({
    queryKey: ['hrm', 'gratuity', employmentId, asOf, version], retry: false,
    queryFn: ({ signal }) => contributionsApi.gratuity(employmentId, asOf, version === '' ? null : version, signal),
  });
  return (
    <section className="erp-stack" aria-label={t('pay.gratuity.heading')}>
      <form className="erp-row erp-wrap" aria-label={t('pay.gratuity.heading')} onSubmit={(e) => { e.preventDefault(); setAsOf(day ? day.toString() : null); }}>
        <DateField label={t('pay.gratuity.asOf')} value={day} onChange={(v) => setDay(v ? parseDate(v.toString()) : null)} />
        {canPreview && (drafts.data?.length ?? 0) > 0 && (
          <SelectField label={t('pay.gratuity.previewVersion')} options={[{ id: '', label: t('pay.gratuity.previewNone') }, ...(drafts.data ?? [])]} value={version} onChange={setVersion} />
        )}
        <Button type="submit">{t('pay.gratuity.show')}</Button>
      </form>
      {figure.isPending && <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('pay.gratuity.loading')}</span></>}
      {figure.isError && (
        <ErrorPanel level={2} title={t('pay.gratuity.error')} message={isDenied(figure.error) ? t('pay.gratuity.denied') : refusal(figure.error)}
          action={isDenied(figure.error) ? null : <Button variant="primary" onPress={() => { void figure.refetch(); }}>{t('pay.contrib.retry')}</Button>} />
      )}
      {figure.data && <Figure data={figure.data} />}
    </section>
  );
}

function Figure({ data }: { data: GratuityAnswer }) {
  const { t, server } = useText();
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const money = useAmount(data.currencyCode ?? '');
  const day = (d: string | null | undefined) => (d ? formatDate(d, lang, 'UTC', numbers) : '');
  const reason = data.reasonKey ? server(data.reasonKey) ?? '' : '';
  const facts: [string, string][] = [
    [t('pay.gratuity.status'), t(`pay.gratuity.status.${data.status}` as MessageKey)],
    [t('pay.gratuity.policy'), data.policyCode ?? t('pay.gratuity.policy.none')],
    ...(data.serviceStart ? [[t('pay.gratuity.service'), t('pay.gratuity.period', { from: day(data.serviceStart), to: day(data.serviceEnd) })] as [string, string]] : []),
    ...(data.serviceYears !== undefined && data.serviceYears !== null
      ? [[t('pay.gratuity.serviceLength.label'), t('pay.gratuity.serviceLength', { years: formatInteger(data.serviceYears, numbers), months: formatInteger(data.serviceMonths ?? 0, numbers), days: formatInteger(data.serviceDays ?? 0, numbers) })] as [string, string]]
      : []),
    ...(data.countedYears !== undefined && data.countedYears !== null ? [[t('pay.gratuity.counted'), formatDecimal(String(data.countedYears), numbers)] as [string, string]] : []),
    ...(data.separationKind ? [[t('pay.gratuity.leaving'), t(`pay.gratuity.kind.${data.separationKind}` as MessageKey)] as [string, string]] : []),
    ...(data.amountsShown && data.wage !== undefined && data.wage !== null ? [[t('pay.gratuity.wage'), money(data.wage)] as [string, string]] : []),
    ...(data.amountsShown && data.amount !== undefined && data.amount !== null ? [[t('pay.gratuity.amount'), money(data.amount)] as [string, string]] : []),
    ...(reason ? [[t('pay.gratuity.reason'), reason] as [string, string]] : []),
  ];
  return (
    <div className="erp-stack">
      {data.preview && <Banner tone="info">{t('pay.gratuity.preview', { version: data.policyCode ?? '' })}</Banner>}
      {data.status === 'rule_missing' && <Banner tone="warning">{t('pay.gratuity.ruleMissing')}</Banner>}
      {!data.amountsShown && <Banner tone="info">{t('pay.gratuity.hidden')}</Banner>}
      <dl className="erp-gratuity-facts" aria-label={t('pay.gratuity.heading')}>
        {facts.map(([label, value], i) => (
          <div key={`${label}:${i}`} className="erp-gratuity-fact"><dt>{label}</dt><dd>{value}</dd></div>
        ))}
      </dl>
      {data.amountsShown && (data.steps?.length ?? 0) > 0 && (
        <details>
          <summary>{t('pay.gratuity.steps')}</summary>
          <ScrollRegion label={t('pay.gratuity.steps')}>
            <ol className="erp-gratuity-steps" dir="ltr">{(data.steps ?? []).map((s, i) => <li key={i}>{s}</li>)}</ol>
          </ScrollRegion>
        </details>
      )}
      {facts.length === 0 && <EmptyState title={t('pay.gratuity.error')} />}
    </div>
  );
}
