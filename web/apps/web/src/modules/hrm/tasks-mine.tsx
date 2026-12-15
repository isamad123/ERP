// "My field tasks" (slice S1.67c Build item 19; FR-HRM-TFA-25, -33, -68): the person's own tasks as a list and as a calendar by due date, filtered by status, priority and due
// dates, and their own activity. A task opens its page. Only tasks the person is an active assignee of are listed (the server's rule, R-992).
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useNavigate } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { Button, CheckboxField, DateField, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs, TextField } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import type { DateValue } from 'react-aria-components';
import { tasksApi, TASK_PRIORITIES, TASK_STATUSES, type TaskFilter, type TaskListItem } from '../../api/tasks';
import { useShell } from '../../shell/context';
import { groupByDueDate, minutesParts } from './tasks-model';
import { isDenied, TASKS_KEY, TaskStatusChip, useRefusal, useWhen } from './tasks-parts';
import './tasks-messages';

const ALL = 'all';
const PAGE = 50;
const day = (v: DateValue | null) => (v ? v.toString() : undefined);

export function TaskCard({ task, onOpen }: { task: TaskListItem; onOpen: (id: string) => void }) {
  const { t } = useText();
  const when = useWhen();
  return (
    <li className="erp-card erp-stack" aria-label={task.title}>
      <div className="erp-row erp-wrap">
        <strong><bdi>{task.title}</bdi></strong>
        <TaskStatusChip status={task.status} overdue={task.overdue} />
        {task.reassignFlagged && <span className="erp-muted">{t('tf.reassignFlagged')}</span>}
      </div>
      <span><bdi>{task.taskNo}</bdi> · {t(`tf.priority.${task.priority}` as MessageKey)}{task.dueDate && <> · {t('tf.dueOn', { date: '' })}{when.date(task.dueDate)}</>}</span>
      {task.blockedReason && <span className="erp-muted">{t('tf.blockedBecause', { reason: task.blockedReason })}</span>}
      <div><Button variant="secondary" onPress={() => onOpen(task.id)}>{t('tf.open')}<span className="erp-visually-hidden"> <bdi>{task.taskNo}</bdi></span></Button></div>
    </li>
  );
}

function Activity() {
  const { t } = useText();
  const when = useWhen();
  const { numbers } = useLocaleSettings();
  const refusal = useRefusal();
  const activity = useQuery({ queryKey: [...TASKS_KEY, 'my-activity'], queryFn: ({ signal }) => tasksApi.myActivity(undefined, undefined, signal), retry: false });
  if (activity.isPending) return <Skeleton lines={4} />;
  if (activity.isError) return <ErrorPanel title={t('tf.loadError')} message={refusal(activity.error)} />;
  const a = activity.data;
  if (a.items.length === 0) return <EmptyState title={t('tf.activity.empty')} />;
  return (
    <ScrollRegion label={t('tf.activity.region')}>
      <table className="erp-table" aria-label={t('tf.activity.region')}>
        <thead><tr><th scope="col">{t('tf.col.when')}</th><th scope="col">{t('tf.col.task')}</th><th scope="col">{t('tf.col.what')}</th><th scope="col">{t('tf.col.time')}</th></tr></thead>
        <tbody>{a.items.map((r, i) => {
          const m = r.workMinutes === null ? null : minutesParts(r.workMinutes);
          return (
            <tr key={`${r.taskId}-${r.capturedAt}-${i}`}>
              <td>{when.moment(r.capturedAt)}</td>
              <td><bdi>{r.taskNo}</bdi></td>
              <td>{r.kind === 'status' && r.toStatus ? t(`tf.status.${r.toStatus}` as MessageKey) : t(`tf.history.${r.kind}` as MessageKey)}</td>
              <td>{m ? t('tf.duration', { hours: formatInteger(m.hours, numbers), minutes: formatInteger(m.minutes, numbers) }) : ''}</td>
            </tr>);
        })}</tbody>
      </table>
    </ScrollRegion>
  );
}

export default function MyTasksScreen() {
  const { t } = useText();
  const { can } = useShell();
  const navigate = useNavigate();
  const when = useWhen();
  const refusal = useRefusal();
  useDocumentTitle(t('tf.mine.title'));
  const [status, setStatus] = useState(ALL);
  const [priority, setPriority] = useState(ALL);
  const [from, setFrom] = useState<DateValue | null>(null);
  const [to, setTo] = useState<DateValue | null>(null);
  const [search, setSearch] = useState('');
  const [openOnly, setOpenOnly] = useState(true);
  const [page, setPage] = useState(0);
  const filter: TaskFilter = {
    status: status === ALL ? undefined : status, priority: priority === ALL ? undefined : priority, dueFrom: day(from), dueTo: day(to), search: search.trim() || undefined, limit: PAGE, offset: page * PAGE,
  };
  const list = useQuery({ queryKey: [...TASKS_KEY, 'mine', filter], queryFn: ({ signal }) => tasksApi.mine(filter, signal), enabled: can('hrm.tasks.update'), retry: false });
  if (!can('hrm.tasks.update')) return <div className="erp-page"><PageHeader title={t('tf.mine.title')} /><EmptyState title={t('tf.mine.denied')} /></div>;
  const items = (list.data?.items ?? []).filter((x) => !openOnly || !['completed', 'rejected', 'closed'].includes(x.status));
  const open = (id: string) => { void navigate(`/tasks/${id}`); };
  const total = list.data?.total ?? 0;
  const body = (render: (rows: TaskListItem[]) => React.ReactNode) => (
    <div className="erp-stack">
      {list.isPending && <Skeleton lines={5} />}
      {list.isError && <ErrorPanel title={t('tf.loadError')} message={isDenied(list.error) ? t('tf.mine.denied') : refusal(list.error)} />}
      {list.data && items.length === 0 && <EmptyState title={t('tf.mine.empty')}>{t('tf.mine.empty.body')}</EmptyState>}
      {items.length > 0 && render(items)}
      {total > PAGE && (
        <div className="erp-row">
          <Button variant="quiet" isDisabled={page === 0} onPress={() => setPage(page - 1)}>{t('tf.page.previous')}</Button>
          <Button variant="quiet" isDisabled={(page + 1) * PAGE >= total} onPress={() => setPage(page + 1)}>{t('tf.page.next')}</Button>
        </div>)}
    </div>
  );
  const listView = body((rows) => (
    <ScrollRegion label={t('tf.mine.region')}>
      <ul className="erp-stack" style={{ listStyle: 'none', padding: 0, margin: 0 }}>{rows.map((x) => <TaskCard key={x.id} task={x} onOpen={open} />)}</ul>
    </ScrollRegion>));
  const calendarView = body((rows) => (
    <ScrollRegion label={t('tf.calendar.region')}>
      <div className="erp-stack">
        {groupByDueDate(rows).map((g) => (
          <section key={g.date ?? 'none'} className="erp-stack" aria-label={g.date ? t('tf.calendar.day', { date: g.date }) : t('tf.calendar.undated')}>
            <h3>{g.date ? when.date(g.date) : t('tf.calendar.undated')}</h3>
            <ul className="erp-stack" style={{ listStyle: 'none', padding: 0, margin: 0 }}>{g.items.map((x) => <TaskCard key={x.id} task={x} onOpen={open} />)}</ul>
          </section>))}
      </div>
    </ScrollRegion>));
  return (
    <div className="erp-page">
      <PageHeader title={t('tf.mine.title')} description={t('tf.mine.description')} />
      <form className="erp-row erp-wrap" role="search" aria-label={t('tf.filters')} onSubmit={(e) => e.preventDefault()}>
        <SelectField label={t('tf.filter.status')} options={[{ id: ALL, label: t('tf.all') }, ...TASK_STATUSES.filter((s) => s !== 'draft').map((s) => ({ id: s, label: t(`tf.status.${s}` as MessageKey) }))]} value={status} onChange={(v) => { setStatus(v); setPage(0); }} />
        <SelectField label={t('tf.filter.priority')} options={[{ id: ALL, label: t('tf.all') }, ...TASK_PRIORITIES.map((p) => ({ id: p, label: t(`tf.priority.${p}` as MessageKey) }))]} value={priority} onChange={(v) => { setPriority(v); setPage(0); }} />
        <DateField label={t('tf.filter.dueFrom')} value={from} onChange={(v) => { setFrom(v); setPage(0); }} />
        <DateField label={t('tf.filter.dueTo')} value={to} onChange={(v) => { setTo(v); setPage(0); }} />
        <TextField label={t('tf.filter.search')} value={search} onChange={(v) => { setSearch(v); setPage(0); }} maxLength={100} />
        <CheckboxField label={t('tf.filter.openOnly')} isSelected={openOnly} onChange={setOpenOnly} />
      </form>
      <Tabs label={t('tf.mine.views')} tabs={[
        { id: 'list', title: t('tf.tab.list'), content: listView },
        { id: 'calendar', title: t('tf.tab.calendar'), content: calendarView },
        { id: 'activity', title: t('tf.tab.activity'), content: <Activity /> },
      ]} />
      <p className="erp-small"><Link href="/me/tasks">{t('tf.mine.checklistLink')}</Link></p>
    </div>
  );
}
