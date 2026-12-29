// The compliance risk dashboard (slice S1.75c; FR-HRM-CPL-03): five risk counts with the first people or filings behind each. Everything comes from the server, which applies each category's own
// permission and data scope; a category the person may not read is shown as "not available", never as zero. Nothing here works out a count.
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, Skeleton, StatusChip } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { complianceRiskApi, type RiskCategory, type RiskItem } from '../../api/compliance';
import { companyName, useShell } from '../../shell/context';
import { useDateText, useRefusal } from './compliance-common';

const RISK_KEY = ['hrm', 'compliance', 'risk'] as const;

export default function RiskTab() {
  const { t } = useText();
  const refusal = useRefusal();
  const { can, activeCompany } = useShell();
  const allowed = can('hrm.compliance_risk.read');
  const list = useQuery({ queryKey: [...RISK_KEY, activeCompany?.id], queryFn: ({ signal }) => complianceRiskApi.risk(activeCompany?.id, signal), enabled: allowed });
  if (!allowed) return <EmptyState title={t('cpl.risk.denied')} />;
  if (list.isPending) return <Skeleton lines={5} />;
  if (list.isError) return <ErrorPanel title={t('cpl.loadError')} message={refusal(list.error)} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('cpl.retry')}</Button>} />;
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('cpl.risk.help')}</p>
      {list.data.categories.map((c) => <Category key={c.code} category={c} />)}
    </div>
  );
}

function Category({ category }: { category: RiskCategory }) {
  const { t } = useText();
  const { numbers, locale } = useLocaleSettings();
  const { me } = useShell();
  const title = t(`cpl.risk.${category.code}` as MessageKey);
  if (!category.available || category.count === null) {
    return (
      <section aria-label={title} className="erp-stack">
        <h2>{title}</h2>
        <Banner tone="info">{t('cpl.risk.unavailable')}</Banner>
      </section>
    );
  }
  // G6 (R-3287): zero is good news only when the check is set up and a run was validated; otherwise the reason stands there instead of "Nothing found".
  const unknown = category.reason === 'not_set_up' || category.reason === 'not_checked';
  const left = category.uncheckedPayGroups ?? 0;
  const off = (category.notSetUpCompanies ?? []).map((id) => me.companies.find((c) => c.id === id)).map((c) => (c ? companyName(c, locale) : '?')).join(', ');
  return (
    <section aria-label={title} className="erp-stack">
      <h2>{title} {(category.count > 0 || !unknown) && <StatusChip status={category.count === 0 ? 'approved' : 'rejected'} label={formatInteger(category.count, numbers)} />}</h2>
      {category.reason && <Banner tone="info">{t(`cpl.risk.reason.${category.reason}`, { companies: off })}</Banner>}
      {!unknown && left > 0 && <Banner tone="info">{t('cpl.risk.partly', { count: formatInteger(left, numbers), total: formatInteger(category.payGroups ?? 0, numbers) })}</Banner>}
      {category.count === 0 && unknown ? null : category.count === 0 ? <p className="erp-muted" role="status">{t('cpl.risk.none')}</p> : (
        <>
          <ul>{category.items.map((item, i) => <li key={item.employmentId ?? item.taskId ?? i}><ItemText code={category.code} item={item} /></li>)}</ul>
          {category.count > category.items.length && <p className="erp-muted">{t('cpl.risk.more', { shown: formatInteger(category.items.length, numbers), total: formatInteger(category.count, numbers) })}</p>}
        </>)}
    </section>
  );
}

function ItemText({ code, item }: { code: string; item: RiskItem }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const { date } = useDateText();
  if (code === 'overdue_filing') {
    return <>{t('cpl.risk.item.filing', { period: item.period ?? '', due: item.dueDate ? date(item.dueDate) : '', days: formatInteger(item.daysOverdue ?? 0, numbers) })}</>;
  }
  if (code === 'expired_contract') {
    return <>{t('cpl.risk.item.contract', { no: item.employeeNo ?? '', ended: item.endedOn ? date(item.endedOn) : '' })}</>;
  }
  return <>{t('cpl.risk.item.person', { no: item.employeeNo ?? '', flags: (item.flags ?? []).map((f) => t(`cpl.risk.flag.${f}` as MessageKey)).join(', ') })}</>;
}
