// Team goals (slice S1.49a; FR-HRM-PRF-02): `/performance/team` the goals of the people in the person's scope, grouped by person, with their progress and status, and "Add goal for ..." which
// chooses the owner among the cycle's participants the server shows the caller. What is listed is the server's scope; nothing is filtered here.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, ErrorPanel, PageHeader, Skeleton } from '@erp/ui';
import { useText } from '@erp/i18n';
import { performanceApi } from '../../api/performance';
import { useShell } from '../../shell/context';
import { CycleSelect, GoalsTable } from './performance-goals';
import { GoalFormDialog } from './performance-goal-form';
import { groupByOwner, pickCycle } from './performance-model';
import { isForbidden, useFigure, usePerfMessage } from './performance-parts';
import './performance.css';
import './performance-messages';

export default function TeamGoalsScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const message = usePerfMessage();
  const figure = useFigure();
  const [adding, setAdding] = useState(false);
  const [chosen, setChosen] = useState('');
  useDocumentTitle(t('nav.teamGoals'));
  const allowed = can('hrm.goals.read');
  const my = useQuery({ queryKey: ['hrm', 'performance', 'my'], queryFn: ({ signal }) => performanceApi.my(signal), enabled: allowed });
  const cycle = pickCycle(my.data?.cycles, chosen);
  const goals = useQuery({ queryKey: ['hrm', 'performance', 'goals', 'team', cycle?.cycleId ?? ''], queryFn: ({ signal }) => performanceApi.goals({ cycleId: cycle?.cycleId as string, view: 'team' }, signal), enabled: allowed && !!cycle });
  const closed = cycle?.status === 'closed';
  const canAdd = writable && !closed && !!cycle && can('hrm.goals.manage');
  const heading = <PageHeader title={t('nav.teamGoals')} description={t('perf.team.description')}
    {...(canAdd ? { actions: <Button variant="primary" onPress={() => setAdding(true)}>{t('perf.team.add')}</Button> } : {})} />;
  if (!allowed) return <div className="erp-page">{heading}<EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState></div>;
  if (my.isPending) return <div className="erp-page">{heading}<Skeleton lines={6} /></div>;
  if (my.isError) {
    return (
      <div className="erp-page">{heading}
        {isForbidden(my.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
          : <ErrorPanel title={t('perf.team.error')} message={message(my.error)} action={<Button onPress={() => { void my.refetch(); }}>{t('perf.retry')}</Button>} />}
      </div>);
  }
  if (!cycle || !my.data) return <div className="erp-page">{heading}<EmptyState title={t('perf.goals.noCycle')}>{t('perf.goals.noCycle.body')}</EmptyState></div>;
  const groups = groupByOwner(goals.data ?? []);
  return (
    <div className="erp-page">
      {heading}
      <div className="erp-stack">
        <CycleSelect cycles={my.data.cycles} value={cycle.cycleId} onChange={setChosen} />
        {goals.isPending && <Skeleton lines={6} />}
        {goals.isError && (isForbidden(goals.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
          : <ErrorPanel title={t('perf.team.error')} message={message(goals.error)} action={<Button onPress={() => { void goals.refetch(); }}>{t('perf.retry')}</Button>} />)}
        {goals.data && groups.length === 0 && <EmptyState title={t('perf.team.empty')}>{t('perf.team.empty.body')}</EmptyState>}
        {groups.map((g) => (
          <section key={g.key} className="erp-card erp-perf-panel" aria-label={g.label || t('perf.team.unit')}>
            <h2><bdi>{g.label || t('perf.team.unit')}</bdi> <span className="erp-small erp-muted">{t('perf.team.goalCount', { count: figure(g.goals.length) })}</span></h2>
            <GoalsTable goals={g.goals} label={t('perf.team.goalsOf', { person: g.label || t('perf.team.unit') })} cycleClosed={!!closed} />
          </section>))}
      </div>
      {adding && <GoalFormDialog mode={{ kind: 'add', cycleId: cycle.cycleId, forOwner: true }} onClose={() => setAdding(false)} />}
    </div>
  );
}
