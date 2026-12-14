// Off-cycle pay (slice S1.39b Build item 10; FR-HRM-PAY-08, -09, -16): per pay group the retroactive adjustments waiting for a run (defer or cancel), bonus batches (preview and release)
// and salary holds (release). Off-cycle runs themselves (correction, advance, bonus, final settlement) are runs like any other and are worked on the run page. Every decision is the
// server's; this screen shows what it answered and asks for a second person where the server holds the change. S1.62b: the claims routed to a payment batch and the released salaries
// that wait for a run of their own are paid by an expense payment run or a held-salary release run made here.
import { useMemo, useState } from 'react';
import { useSearchParams } from 'react-router';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, Tabs, type Option } from '@erp/ui';
import { useText } from '@erp/i18n';
import { payApi } from '../../api/pay';
import { useShell } from '../../shell/context';
import { BonusTab } from './offcycle-bonus';
import { ClaimsTab } from './offcycle-claims';
import { HoldsTab } from './offcycle-holds';
import { RetroTab } from './offcycle-retro';
import './offcycle-messages';
import './runs.css';

export default function OffCycleScreen() {
  const { t } = useText();
  const { can } = useShell();
  const [params, setParams] = useSearchParams();
  const [picked, setPicked] = useState<string | null>(null);
  useDocumentTitle(t('ofc.title'));
  const groups = useQuery({ queryKey: ['hrm', 'pay', 'groups'], queryFn: () => payApi.groups() });
  const active = useMemo(() => (groups.data?.items ?? []).filter((g) => g.isActive), [groups.data]);
  const group = active.find((g) => g.id === picked) ?? active[0] ?? null;
  const mayRetro = can('hrm.retro_adjustments.read');
  const mayBonus = can('hrm.pay.bonus.manage');
  const mayHolds = can('hrm.salary_holds.read');
  const mayClaims = can('hrm.pay.expense_payment.create'); // S1.62b

  if (groups.isPending) return <div className="erp-page"><Skeleton lines={6} /><span className="erp-visually-hidden" role="status">{t('ofc.loading')}</span></div>;
  if (groups.isError) {
    return <div className="erp-page"><ErrorPanel level={1} message={t('ofc.error')} action={<Button variant="secondary" onPress={() => { void groups.refetch(); }}>{t('ofc.retry')}</Button>} /></div>;
  }
  const tabs = group ? [
    ...(mayRetro ? [{ id: 'adjustments', title: t('ofc.tab.adjustments'), content: <RetroTab groupId={group.id} /> }] : []),
    ...(mayBonus && group.companyId ? [{ id: 'bonus', title: t('ofc.tab.bonus'), content: <BonusTab groupId={group.id} companyId={group.companyId} /> }] : []),
    ...(mayHolds ? [{ id: 'holds', title: t('ofc.tab.holds'), content: <HoldsTab groupId={group.id} currency={group.currencyCode ?? ''} companyId={group.companyId ?? null} /> }] : []),
    ...(mayClaims ? [{ id: 'claims', title: t('ofc.tab.claims'), content: <ClaimsTab groupId={group.id} /> }] : []),
  ] : [];
  const wanted = params.get('tab');
  const tab = tabs.find((x) => x.id === wanted)?.id ?? tabs[0]?.id ?? 'adjustments';
  const groupOptions: Option[] = active.map((g) => ({ id: g.id, label: g.code }));
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('ofc.title')} description={t('ofc.description')} />
      {!group ? <EmptyState level={1}>{t('ofc.noGroup')}</EmptyState> : tabs.length === 0 ? <ErrorPanel level={1} message={t('ofc.denied')} /> : (
        <>
          {groupOptions.length > 1 && <SelectField label={t('ofc.group')} options={groupOptions} value={group.id} onChange={setPicked} />}
          <Tabs label={t('ofc.tab.label')} tabs={tabs} selectedKey={tab} onSelectionChange={(id) => setParams(id === tabs[0]?.id ? {} : { tab: id })} />
        </>
      )}
    </div>
  );
}
