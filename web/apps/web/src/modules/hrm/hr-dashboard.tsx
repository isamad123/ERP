// The HR dashboard (slice S1.51b Build items 5 to 7; FR-HRM-RPT-01, RPT-04, GHR-03, GHR-06, FR-UX-A11Y-09): six tiles of the people in the caller's scope, as of a day, with the period of the
// joiners, leavers and attrition and the window of the contract and probation ends. The server counts everything (a count equals the list behind it); this screen shows the answer and opens
// the list a count names in the report runner. It refreshes when it loads, when a filter changes and on the button (no polling). The time shown is the server's, never the browser's clock.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { RefreshCw } from 'lucide-react';
import { useDocumentTitle } from '@erp/engine';
import { Button, DateField, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, TextField } from '@erp/ui';
import { useText } from '@erp/i18n';
import { hrReportsApi, type HrFilter } from '../../api/hr-reports';
import { ApiProblem } from '../../api/client';
import { useShell } from '../../shell/context';
import { useRefusal } from './requests-forms';
import { isDenied, useCompanyChoice, useNumberText, useOrgNames } from './live-parts';
import { dayOf, validDays } from './hr-dashboard-model';
import { AttritionTile, DemographicsTile, ExpiriesTile, HeadcountTile, LeaveTile, MovementsTile } from './hr-dashboard-tiles';
import './hr-reports-messages';
import './hr-dashboard.css';

const ALL = 'all';
const DEFAULT_DAYS = '60';

/** The server's refusal of a filter (field errors are keys) in words; any other refusal as the other screens show it. */
function useFilterRefusal() {
  const { server } = useText();
  const refusal = useRefusal();
  return (error: unknown): string => {
    if (error instanceof ApiProblem && error.status === 400) {
      const keys = Object.values(error.fieldErrors).flat();
      if (keys.length > 0) return keys.map((k) => server(k) ?? k).join(' ');
    }
    return refusal(error);
  };
}

export default function HrDashboardScreen() {
  const { t } = useText();
  const { can } = useShell();
  const text = useNumberText();
  const refusal = useFilterRefusal();
  useDocumentTitle(t('hrDash.title'));
  const allowed = can('hrm.reports.hr.read');
  const { company, setCompany, options } = useCompanyChoice();
  const [asOf, setAsOf] = useState<string>('');
  const [from, setFrom] = useState<string>('');
  const [to, setTo] = useState<string>('');
  const [unit, setUnit] = useState(ALL);
  const [days, setDays] = useState(DEFAULT_DAYS);
  const names = useOrgNames(company, allowed);
  const daysValue = validDays(days);
  const filter: HrFilter = {
    companyId: company || undefined, asOf: asOf || undefined, from: from || undefined, to: to || undefined, unitId: unit === ALL ? undefined : unit, days: daysValue ?? undefined,
  };
  const dashboard = useQuery({
    queryKey: ['hrm', 'hr-dashboard', filter],
    queryFn: ({ signal }) => hrReportsApi.dashboard(filter, signal),
    enabled: allowed && daysValue !== null,
  });
  if (!allowed) return <div className="erp-page"><PageHeader title={t('hrDash.title')} /><EmptyState title={t('hrDash.denied')} /></div>;
  const data = dashboard.data;
  const tiles = data?.tiles;
  const nobody = tiles && tiles.headcount.total === 0 && tiles.movements.joiners === 0 && tiles.movements.exits === 0;
  const pick = (set: (v: string) => void) => (v: { toString(): string } | null) => set(v ? v.toString() : '');
  return (
    <div className="erp-page">
      <PageHeader title={t('hrDash.title')} description={t('hrDash.description')} />
      <div className="erp-stack">
        <form className="erp-row erp-hrd-filters" role="search" aria-label={t('hrDash.filters')} onSubmit={(e) => e.preventDefault()}>
          {options.length > 1 && <SelectField label={t('hrDash.company')} options={options} value={company} onChange={(v) => { setCompany(v); setUnit(ALL); }} />}
          <DateField label={t('hrDash.asOf')} value={dayOf(asOf)} onChange={pick(setAsOf)} />
          <DateField label={t('hrDash.from')} value={dayOf(from)} onChange={pick(setFrom)} />
          <DateField label={t('hrDash.to')} value={dayOf(to)} onChange={pick(setTo)} />
          <SelectField label={t('hrDash.unit')} options={[{ id: ALL, label: t('hrDash.all') }, ...names.units]} value={unit} onChange={setUnit} />
          <TextField label={t('hrDash.days')} value={days} onChange={setDays} inputMode="numeric" isCode maxLength={3} help={t('hrDash.days.help')} error={daysValue === null ? t('hrDash.days.help') : undefined} />
          <Button variant="secondary" icon={<RefreshCw size={16} aria-hidden="true" />} isPending={dashboard.isFetching && !dashboard.isPending} onPress={() => { void dashboard.refetch(); }}>{t('hrDash.refresh')}</Button>
        </form>
        {data && <p className="erp-muted" role="status">{t('hrDash.asOfNote', { date: text.date(data.asOf), from: text.date(data.from), to: text.date(data.to) })}</p>}
        {dashboard.isPending && dashboard.fetchStatus !== 'idle' && <Skeleton lines={4} />}
        {dashboard.isError && (isDenied(dashboard.error)
          ? <EmptyState title={t('hrDash.denied')} />
          : <ErrorPanel title={t('hrDash.loadError')} message={refusal(dashboard.error)} action={<Button variant="primary" onPress={() => { void dashboard.refetch(); }}>{t('common.retry')}</Button>} />)}
        {nobody && <EmptyState title={t('hrDash.empty')}>{t('hrDash.empty.body')}</EmptyState>}
        {tiles && !nobody && (
          <div className="erp-hrd-grid">
            <HeadcountTile tile={tiles.headcount} today={data.asOf} />
            <MovementsTile tile={tiles.movements} />
            <DemographicsTile tile={tiles.demographics} />
            <AttritionTile tile={tiles.attrition} />
            <LeaveTile tile={tiles.leaveLiability} />
            <ExpiriesTile tile={tiles.expiries} />
          </div>
        )}
      </div>
    </div>
  );
}
