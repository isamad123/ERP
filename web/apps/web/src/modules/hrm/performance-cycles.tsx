// Review cycles (slice S1.49a; FR-HRM-PRF-01, FR-XM-32): `/performance/cycles` the list HR keeps the cycles from, `/new` and `/:id` the set-up and detail page with the participants. The server decides
// everything; the screen hides what the permission list says is not for the person and shows the server's refusals beside the fields.
import { Route, Routes, useNavigate } from 'react-router';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, Skeleton } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { performanceApi } from '../../api/performance';
import { useShell } from '../../shell/context';
import { CycleFormScreen } from './performance-cycle-form';
import { CycleChip, PERF, isForbidden, useFigure, usePerfMessage, useWhen } from './performance-parts';
import './performance.css';
import './performance-messages';

export default function CyclesScreen() {
  return (
    <Routes>
      <Route index element={<CycleList />} />
      <Route path="new" element={<CycleFormScreen />} />
      <Route path=":id" element={<CycleFormScreen />} />
    </Routes>
  );
}

function CycleList() {
  const { t } = useText();
  const { can, writable } = useShell();
  const navigate = useNavigate();
  const when = useWhen();
  const figure = useFigure();
  const message = usePerfMessage();
  useDocumentTitle(t('nav.performanceCycles'));
  const allowed = can('hrm.review_cycles.read');
  const list = useQuery({ queryKey: ['hrm', 'performance', 'cycles'], queryFn: ({ signal }) => performanceApi.cycles(undefined, signal), enabled: allowed });
  const create = can('hrm.review_cycles.manage')
    ? <Button variant="primary" isDisabled={!writable} onPress={() => { void navigate(`${PERF}/cycles/new`); }}>{t('perf.cycles.new')}</Button> : undefined;
  const heading = <PageHeader title={t('nav.performanceCycles')} description={t('perf.cycles.description')} {...(create ? { actions: create } : {})} />;
  if (!allowed) return <div className="erp-page">{heading}<EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState></div>;
  return (
    <div className="erp-page">
      {heading}
      <div className="erp-stack">
        {list.isPending && <Skeleton lines={6} />}
        {list.isError && (isForbidden(list.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
          : <ErrorPanel title={t('perf.cycles.error')} message={message(list.error)} action={<Button onPress={() => { void list.refetch(); }}>{t('perf.retry')}</Button>} />)}
        {list.data && list.data.length === 0 && <EmptyState title={t('perf.cycles.empty')}>{t('perf.cycles.empty.body')}</EmptyState>}
        {list.data && list.data.length > 0 && (
          <ScrollRegion label={t('perf.cycles.table')}>
            <table className="erp-table erp-perf-table">
              <caption className="erp-visually-hidden">{t('perf.cycles.table')}</caption>
              <thead><tr>
                <th scope="col">{t('perf.field.name')}</th><th scope="col">{t('perf.field.cycleType')}</th><th scope="col">{t('perf.field.period')}</th>
                <th scope="col">{t('perf.field.status')}</th><th scope="col">{t('perf.field.participants')}</th>
              </tr></thead>
              <tbody>
                {list.data.map((c) => (
                  <tr key={c.id}>
                    <th scope="row"><Link href={`${PERF}/cycles/${c.id}`}><bdi>{c.name}</bdi></Link></th>
                    <td>{t(`perf.cycle.type.${c.cycleType}` as MessageKey)}</td>
                    <td>{t('perf.period', { from: when.day(c.periodStart), to: when.day(c.periodEnd) })}</td>
                    <td><CycleChip status={c.status} /></td>
                    <td>{figure(c.participants)}</td>
                  </tr>))}
              </tbody>
            </table>
          </ScrollRegion>)}
      </div>
    </div>
  );
}
