// My goals (slice S1.49a; FR-HRM-PRF-02, GHR-02): `/performance/goals` the person's goals of a cycle (chosen from the cycles they take part in) with progress and status, "Add goal", and the actions of
// each goal; `/performance/goals/<id>` one goal's detail (parent, versions, history), which the approvals inbox links to. Who may do what is the server's; the screen hides the rest.
import { useState } from 'react';
import { Route, Routes, useNavigate, useParams } from 'react-router';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { performanceApi, type Goal, type GoalTarget, type MyCycle } from '../../api/performance';
import { nameOf } from '../../api/workflow';
import { useShell } from '../../shell/context';
import { pickCycle } from './performance-model';
import { GoalActions } from './performance-goal-actions';
import { GoalFormDialog } from './performance-goal-form';
import { ProgressHistory } from './performance-progress';
import { GoalChip, PERF, ProgressBar, isForbidden, isMissing, useFigure, usePercent, usePerfMessage, useWhen } from './performance-parts';
import './performance.css';
import './performance-messages';

export default function GoalsScreen() {
  return (
    <Routes>
      <Route index element={<MyGoals />} />
      <Route path=":id" element={<GoalDetailScreen />} />
    </Routes>
  );
}

/** A target in words: "at least 90 %", "at most 5 days" or a percentage of completion. */
export function useTargetText() {
  const { t } = useText();
  const figure = useFigure();
  // An empty target (none was typed, or the company does not show it) reads as one measured by its completion, never as an error of the page.
  return (target: Partial<GoalTarget> | null | undefined): string => {
    if (!target?.direction || target.direction === 'none' || target.value === null || target.value === undefined) return t('perf.target.none');
    return t(`perf.target.${target.direction}` as MessageKey, { value: figure(target.value), unit: target.unit ?? '' }).trim();
  };
}

export function CycleSelect({ cycles, value, onChange }: { cycles: MyCycle[]; value: string; onChange: (id: string) => void }) {
  const { t } = useText();
  return <SelectField label={t('perf.field.cycle')} value={value} onChange={onChange} options={cycles.map((c) => ({ id: c.cycleId, label: c.name, detail: t(`perf.cycle.status.${c.status}` as MessageKey) }))} />;
}

export function GoalsTable({ goals, label, cycleClosed }: { goals: Goal[]; label: string; cycleClosed: boolean }) {
  const { t } = useText();
  const percent = usePercent();
  const target = useTargetText();
  const when = useWhen();
  return (
    <ScrollRegion label={label}>
      <table className="erp-table erp-perf-table">
        <caption className="erp-visually-hidden">{label}</caption>
        <thead><tr>
          <th scope="col">{t('perf.field.title')}</th><th scope="col">{t('perf.field.framework')}</th><th scope="col">{t('perf.field.weight')}</th><th scope="col">{t('perf.field.target')}</th>
          <th scope="col">{t('perf.field.progress')}</th><th scope="col">{t('perf.field.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('perf.field.actions')}</span></th>
        </tr></thead>
        <tbody>
          {goals.map((g) => (
            <tr key={g.id}>
              <th scope="row">
                <Link href={`${PERF}/goals/${g.id}`}><bdi>{g.title}</bdi></Link>
                {g.versionNo > 1 && <span className="erp-small erp-muted"> {t('perf.goal.versionNo', { version: g.versionNo })}</span>}
                {g.dueDate && <p className="erp-small erp-muted">{t('perf.goal.due', { date: when.day(g.dueDate) })}</p>}
              </th>
              <td>{t(`perf.framework.${g.framework}` as MessageKey)}</td>
              <td>{percent(g.weight)}</td>
              <td>{target(g.target)}</td>
              <td><ProgressBar progress={g.progress} label={t('perf.progress.of', { goal: g.title })} /></td>
              <td>
                <GoalChip status={g.status} waiting={g.waiting} />
                {g.waiting && <p className="erp-small erp-muted">{t('perf.goal.waiting.help')}</p>}
              </td>
              <td><GoalActions goal={g} cycleClosed={cycleClosed} /></td>
            </tr>))}
        </tbody>
      </table>
    </ScrollRegion>
  );
}

function MyGoals() {
  const { t } = useText();
  const { can, writable } = useShell();
  const message = usePerfMessage();
  const [adding, setAdding] = useState(false);
  const [chosen, setChosen] = useState('');
  useDocumentTitle(t('nav.myGoals'));
  const allowed = can('hrm.goals.read');
  const my = useQuery({ queryKey: ['hrm', 'performance', 'my'], queryFn: ({ signal }) => performanceApi.my(signal), enabled: allowed });
  const cycles = my.data?.cycles;
  const cycle = pickCycle(cycles, chosen);
  const goals = useQuery({ queryKey: ['hrm', 'performance', 'goals', 'mine', cycle?.cycleId ?? ''], queryFn: ({ signal }) => performanceApi.goals({ cycleId: cycle?.cycleId as string, view: 'mine' }, signal), enabled: allowed && !!cycle });
  const closed = cycle?.status === 'closed';
  const canAdd = writable && !closed && !!cycle?.participantId && can('hrm.goals.manage');
  const heading = <PageHeader title={t('nav.myGoals')} description={t('perf.goals.description')}
    {...(canAdd ? { actions: <Button variant="primary" onPress={() => setAdding(true)}>{t('perf.goal.add')}</Button> } : {})} />;
  if (!allowed) return <div className="erp-page">{heading}<EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState></div>;
  if (my.isPending) return <div className="erp-page">{heading}<Skeleton lines={6} /></div>;
  if (my.isError) {
    return (
      <div className="erp-page">{heading}
        {isForbidden(my.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
          : <ErrorPanel title={t('perf.goals.error')} message={message(my.error)} action={<Button onPress={() => { void my.refetch(); }}>{t('perf.retry')}</Button>} />}
      </div>);
  }
  if (!cycles || cycles.length === 0 || !cycle) return <div className="erp-page">{heading}<EmptyState title={t('perf.goals.noCycle')}>{t('perf.goals.noCycle.body')}</EmptyState></div>;
  return (
    <div className="erp-page">
      {heading}
      <div className="erp-stack">
        <CycleSelect cycles={cycles} value={cycle.cycleId} onChange={setChosen} />
        {!cycle.participantId && <p role="status" className="erp-muted">{t('perf.goals.notParticipant')}</p>}
        {goals.isPending && <Skeleton lines={5} />}
        {goals.isError && (isForbidden(goals.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
          : <ErrorPanel title={t('perf.goals.error')} message={message(goals.error)} action={<Button onPress={() => { void goals.refetch(); }}>{t('perf.retry')}</Button>} />)}
        {goals.data && goals.data.length === 0 && <EmptyState title={t('perf.goals.empty')}>{t('perf.goals.empty.body')}</EmptyState>}
        {goals.data && goals.data.length > 0 && <GoalsTable goals={goals.data} label={t('perf.goals.table')} cycleClosed={!!closed} />}
      </div>
      {adding && <GoalFormDialog mode={{ kind: 'add', cycleId: cycle.cycleId, forOwner: false }} onClose={() => setAdding(false)} />}
    </div>
  );
}

function GoalDetailScreen() {
  const { id } = useParams();
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { can } = useShell();
  const navigate = useNavigate();
  const message = usePerfMessage();
  const percent = usePercent();
  const figure = useFigure();
  const target = useTargetText();
  const when = useWhen();
  const allowed = can('hrm.goals.read');
  const title = t('perf.detail.title');
  useDocumentTitle(title);
  const back = <Button variant="quiet" onPress={() => { void navigate(`${PERF}/goals`); }}>{t('perf.detail.back')}</Button>;
  const detail = useQuery({ queryKey: ['hrm', 'performance', 'goal', id ?? ''], queryFn: ({ signal }) => performanceApi.goal(id as string, signal), enabled: allowed && !!id });
  const heading = (name?: string) => <PageHeader title={name ?? title} description={t('perf.detail.description')} actions={back} />;
  if (!allowed) return <div className="erp-page">{heading()}<EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState></div>;
  if (detail.isPending) return <div className="erp-page">{heading()}<Skeleton lines={8} /></div>;
  if (detail.isError) {
    return (
      <div className="erp-page">{heading()}
        {isForbidden(detail.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
          : isMissing(detail.error) ? <EmptyState title={t('perf.detail.gone')}>{t('perf.cycle.gone.body')}</EmptyState>
            : <ErrorPanel title={t('perf.detail.error')} message={message(detail.error)} action={<Button onPress={() => { void detail.refetch(); }}>{t('perf.retry')}</Button>} />}
      </div>);
  }
  const { goal, parent, versions, canManage } = detail.data;
  return (
    <div className="erp-page">
      {heading(goal.title)}
      <div className="erp-stack">
        <section className="erp-card erp-perf-panel" aria-label={t('perf.detail.facts')}>
          <div className="erp-row erp-wrap"><GoalChip status={goal.status} waiting={goal.waiting} />{goal.waiting && <span className="erp-muted">{t('perf.goal.waiting.help')}</span>}</div>
          <dl className="erp-facts">
            <dt>{t('perf.field.framework')}</dt><dd>{t(`perf.framework.${goal.framework}` as MessageKey)}</dd>
            <dt>{t('perf.field.level')}</dt><dd>{t(`perf.level.${goal.level}` as MessageKey)}</dd>
            {(goal.ownerNo || goal.ownerName) && <><dt>{t('perf.field.employee')}</dt><dd><bdi>{`${goal.ownerNo ?? ''} ${goal.ownerName ?? ''}`.trim()}</bdi></dd></>}
            {goal.orgUnitName && <><dt>{t('perf.field.unit')}</dt><dd><bdi>{nameOf(goal.orgUnitName, locale)}</bdi></dd></>}
            <dt>{t('perf.field.weight')}</dt><dd>{percent(goal.weight)}</dd>
            <dt>{t('perf.field.target')}</dt><dd>{target(goal.target)}</dd>
            {goal.target?.start !== null && goal.target?.start !== undefined && <><dt>{t('perf.field.start')}</dt><dd>{figure(goal.target.start)}</dd></>}
            {goal.actual?.value !== null && goal.actual?.value !== undefined && <><dt>{t('perf.progress.actual')}</dt><dd>{figure(goal.actual.value)}</dd></>}
            <dt>{t('perf.field.progress')}</dt><dd><ProgressBar progress={goal.progress} label={t('perf.progress.of', { goal: goal.title })} /></dd>
            {goal.dueDate && <><dt>{t('perf.field.dueDate')}</dt><dd>{when.day(goal.dueDate)}</dd></>}
            {goal.perspective && <><dt>{t('perf.field.perspective')}</dt><dd><bdi>{goal.perspective}</bdi></dd></>}
            {goal.approvedAt && <><dt>{t('perf.detail.approvedAt')}</dt><dd>{when.time(goal.approvedAt)}</dd></>}
            <dt>{t('perf.detail.parent')}</dt>
            <dd>{parent ? <Link href={`${PERF}/goals/${parent.id}`}><bdi>{parent.title}</bdi></Link> : <span className="erp-muted">{t('perf.none')}</span>}{parent ? ` (${percent(parent.weight)})` : ''}</dd>
          </dl>
          {goal.description && <p><bdi>{goal.description}</bdi></p>}
          {goal.pendingVersionId && <p role="status" className="erp-muted">{t('perf.detail.pendingVersion')}</p>}
          {canManage && <GoalActions goal={goal} />}
        </section>
        <section className="erp-stack" aria-labelledby="erp-perf-versions">
          <h2 id="erp-perf-versions">{t('perf.detail.versions')}</h2>
          <ScrollRegion label={t('perf.detail.versions')}>
            <table className="erp-table erp-perf-table">
              <caption className="erp-visually-hidden">{t('perf.detail.versions')}</caption>
              <thead><tr><th scope="col">{t('perf.detail.version')}</th><th scope="col">{t('perf.field.status')}</th><th scope="col">{t('perf.detail.approvedAt')}</th><th scope="col">{t('perf.detail.supersededAt')}</th></tr></thead>
              <tbody>
                {versions.map((v) => (
                  <tr key={v.id}>
                    <th scope="row">{t('perf.goal.versionNo', { version: v.versionNo })}{v.id === goal.id ? <span className="erp-small erp-muted"> {t('perf.detail.current')}</span> : null}</th>
                    <td>{t(`perf.goal.status.${v.status}` as MessageKey)}</td>
                    <td>{when.time(v.approvedAt)}</td>
                    <td>{when.time(v.supersededAt)}</td>
                  </tr>))}
              </tbody>
            </table>
          </ScrollRegion>
        </section>
        <ProgressHistory goalId={goal.id} />
      </div>
    </div>
  );
}
