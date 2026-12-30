// The goal tree (slice S1.49a; FR-HRM-PRF-02): `/performance/tree` for a cycle, an expandable tree built from the flat list of the server by each goal's parent. Every node shows its owner, unit or company
// level, title, weight and progress; a parent that is agreed or running and that the person may manage has "Cascade".
import { useMemo, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { ChevronDown, ChevronRight } from 'lucide-react';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, ErrorPanel, IconButton, Link, PageHeader, Skeleton } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { performanceApi, type Goal } from '../../api/performance';
import { nameOf } from '../../api/workflow';
import { useShell } from '../../shell/context';
import { CascadeDialog } from './performance-cascade';
import { GoalFormDialog } from './performance-goal-form';
import { CycleSelect } from './performance-goals';
import { buildTree, canCascade, pickCycle, type TreeNode } from './performance-model';
import { GoalChip, PERF, ProgressBar, isForbidden, usePercent, usePerfMessage } from './performance-parts';
import './performance.css';
import './performance-messages';

export default function GoalTreeScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const message = usePerfMessage();
  const [chosen, setChosen] = useState('');
  const [toggled, setToggled] = useState<Record<string, boolean>>({});
  const [cascading, setCascading] = useState<TreeNode | null>(null);
  const [adding, setAdding] = useState(false);
  useDocumentTitle(t('nav.goalTree'));
  const allowed = can('hrm.goals.read');
  const my = useQuery({ queryKey: ['hrm', 'performance', 'my'], queryFn: ({ signal }) => performanceApi.my(signal), enabled: allowed });
  const cycle = pickCycle(my.data?.cycles, chosen);
  const tree = useQuery({ queryKey: ['hrm', 'performance', 'tree', cycle?.cycleId ?? ''], queryFn: ({ signal }) => performanceApi.tree(cycle?.cycleId as string, signal), enabled: allowed && !!cycle });
  const roots = useMemo(() => buildTree(tree.data ?? []), [tree.data]);
  const manage = writable && cycle?.status !== 'closed' && can('hrm.goals.manage');
  const canAdd = manage && !!cycle?.goalLevels.length && (cycle.status === 'goal_setting' || cycle.status === 'in_progress'); // goals of the company and of units are handed down from here (B159)
  const heading = <PageHeader title={t('nav.goalTree')} description={t('perf.tree.description')} actions={canAdd && <Button variant="primary" onPress={() => setAdding(true)}>{t('perf.goal.add')}</Button>} />;
  if (!allowed) return <div className="erp-page">{heading}<EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState></div>;
  if (my.isPending) return <div className="erp-page">{heading}<Skeleton lines={6} /></div>;
  if (my.isError) {
    return (
      <div className="erp-page">{heading}
        {isForbidden(my.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
          : <ErrorPanel title={t('perf.tree.error')} message={message(my.error)} action={<Button onPress={() => { void my.refetch(); }}>{t('perf.retry')}</Button>} />}
      </div>);
  }
  if (!cycle || !my.data) return <div className="erp-page">{heading}<EmptyState title={t('perf.goals.noCycle')}>{t('perf.goals.noCycle.body')}</EmptyState></div>;
  return (
    <div className="erp-page">
      {heading}
      <div className="erp-stack">
        <CycleSelect cycles={my.data.cycles} value={cycle.cycleId} onChange={setChosen} />
        {tree.isPending && <Skeleton lines={6} />}
        {tree.isError && (isForbidden(tree.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
          : <ErrorPanel title={t('perf.tree.error')} message={message(tree.error)} action={<Button onPress={() => { void tree.refetch(); }}>{t('perf.retry')}</Button>} />)}
        {tree.data && roots.length === 0 && <EmptyState title={t('perf.tree.empty')}>{t('perf.tree.empty.body')}</EmptyState>}
        {roots.length > 0 && (
          <ul className="erp-perf-tree" aria-label={t('perf.tree.label')}>
            {roots.map((n) => <Node key={n.goal.id} node={n} depth={0} toggled={toggled} onToggle={(id, open) => setToggled((m) => ({ ...m, [id]: open }))} manage={manage} onCascade={setCascading} />)}
          </ul>)}
      </div>
      {adding && <GoalFormDialog mode={{ kind: 'add', cycleId: cycle.cycleId, companyId: cycle.companyId, forOwner: true, levels: cycle.goalLevels }} onClose={() => setAdding(false)} />}
      {cascading && <CascadeDialog parent={cascading.goal} existing={cascading.children.map((c) => c.goal)} onClose={() => setCascading(null)} />}
    </div>
  );
}

function ownerText(g: Goal, locale: string, unitLabel: string, companyLabel: string): string {
  if (g.level === 'company') return companyLabel;
  if (g.level === 'unit') return nameOf(g.orgUnitName, locale) || unitLabel;
  return `${g.ownerNo ?? ''} ${g.ownerName ?? ''}`.trim();
}

function Node({ node, depth, toggled, onToggle, manage, onCascade }: { node: TreeNode; depth: number; toggled: Record<string, boolean>; onToggle: (id: string, open: boolean) => void; manage: boolean; onCascade: (n: TreeNode) => void }) {
  const { t } = useText();
  const percent = usePercent();
  const { locale } = useLocaleSettings();
  const g = node.goal;
  const hasChildren = node.children.length > 0;
  const open = hasChildren && (toggled[g.id] ?? depth === 0);
  return (
    <li>
      <div className="erp-card erp-perf-node">
        <div className="erp-perf-node-head">
          {hasChildren
            ? <IconButton label={t(open ? 'perf.tree.collapse' : 'perf.tree.expand', { goal: g.title })} aria-expanded={open} icon={open ? <ChevronDown size={16} aria-hidden="true" /> : <ChevronRight className="erp-mirror" size={16} aria-hidden="true" />} onPress={() => onToggle(g.id, !open)} />
            : null}
          <span className="erp-small erp-muted">{t(`perf.level.${g.level}` as MessageKey)}</span>
          <strong><Link href={`${PERF}/goals/${g.id}`}><bdi>{g.title}</bdi></Link></strong>
          <GoalChip status={g.status} waiting={g.waiting} />
        </div>
        <div className="erp-perf-node-head">
          <span><bdi>{ownerText(g, locale, t('perf.level.unit'), t('perf.level.company'))}</bdi></span>
          <span>{t('perf.tree.weight', { weight: percent(g.weight) })}</span>
          <ProgressBar progress={g.progress} label={t('perf.progress.of', { goal: g.title })} />
          {canCascade(g, manage) && <Button variant="secondary" aria-label={t('perf.tree.cascadeFor', { goal: g.title })} onPress={() => onCascade(node)}>{t('perf.tree.cascade')}</Button>}
        </div>
      </div>
      {open && <ul>{node.children.map((c) => <Node key={c.goal.id} node={c} depth={depth + 1} toggled={toggled} onToggle={onToggle} manage={manage} onCascade={onCascade} />)}</ul>}
    </li>
  );
}
