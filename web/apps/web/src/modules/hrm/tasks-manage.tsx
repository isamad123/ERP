// The assigner's task list (slice S1.67c Build item 17; FR-HRM-TFA-01, -04, -45, -67): the tasks the person may see by their data scope, filtered by status, priority, due dates, type,
// assignee number and text, with the way to make a task, to import tasks from a spreadsheet through the import centre (type `hrm.tasks`, TFA-12) and to open one. Nothing here
// lists a position: a task shows its status, due date and people only.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useNavigate } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { Button, CheckboxField, DateField, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs, TextField } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import type { DateValue } from 'react-aria-components';
import { taskSetupApi, tasksApi, TASK_PRIORITIES, TASK_STATUSES, type TaskFilter } from '../../api/tasks';
import { useShell } from '../../shell/context';
import { useCompanyChoice } from './live-parts';
import { isDenied, People, TASKS_KEY, TaskStatusChip, useRefusal, useWhen, WithEngine } from './tasks-parts';
import { Repeats } from './task-repeats';
import './tasks-messages';

const ALL = 'all';
const PAGE = 50;
const day = (v: DateValue | null) => (v ? v.toString() : undefined);

export default function TasksScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('tf.list.title'));
  const { company, setCompany, options } = useCompanyChoice();
  // Tasks that repeat are set up by who may make and assign tasks, and stopped by who manages the templates (G11, FR-HRM-TFA-08).
  const repeats = (can('hrm.tasks.create') && can('hrm.tasks.assign')) || can('hrm.task_templates.manage');
  if (!can('hrm.tasks.read') || !repeats) return <TaskList company={company} setCompany={setCompany} options={options} />;
  return (
    <Tabs label={t('tf.list.title')} tabs={[
      { id: 'tasks', title: t('tf.list.tab'), content: <TaskList company={company} setCompany={setCompany} options={options} /> },
      { id: 'repeats', title: t('tf.repeat.tab'), content: <div className="erp-page"><WithEngine><Repeats company={company} /></WithEngine></div> },
    ]} />
  );
}

function TaskList({ company, setCompany, options }: ReturnType<typeof useCompanyChoice>) {
  const { t } = useText();
  const { can } = useShell();
  const navigate = useNavigate();
  const when = useWhen();
  const { numbers } = useLocaleSettings();
  const refusal = useRefusal();
  const [status, setStatus] = useState(ALL);
  const [priority, setPriority] = useState(ALL);
  const [type, setType] = useState(ALL);
  const [overdue, setOverdue] = useState(false);
  const [from, setFrom] = useState<DateValue | null>(null);
  const [to, setTo] = useState<DateValue | null>(null);
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(0);
  const filter: TaskFilter = {
    companyId: company, status: status === ALL ? undefined : status, priority: priority === ALL ? undefined : priority, typeCode: type === ALL ? undefined : type,
    overdue: overdue || undefined, dueFrom: day(from), dueTo: day(to), search: search.trim() || undefined, limit: PAGE, offset: page * PAGE,
  };
  const list = useQuery({ queryKey: [...TASKS_KEY, 'list', filter], queryFn: ({ signal }) => tasksApi.list(filter, signal), enabled: can('hrm.tasks.read') && !!company, retry: false });
  const types = useQuery({ queryKey: [...TASKS_KEY, 'types', company], queryFn: ({ signal }) => taskSetupApi.types(company, false, signal), enabled: can('hrm.tasks.read') && !!company, staleTime: 60_000, retry: false });
  if (!can('hrm.tasks.read')) return <div className="erp-page"><PageHeader title={t('tf.list.title')} /><EmptyState title={t('tf.list.denied')} /></div>;
  const total = list.data?.total ?? 0;
  const reset = <T,>(set: (v: T) => void) => (v: T) => { set(v); setPage(0); };
  return (
    <div className="erp-page">
      <PageHeader title={t('tf.list.title')} description={t('tf.list.description')}
        actions={(
          <div className="erp-row erp-wrap">
            {can('hrm.tasks.import') && <Button variant="secondary" onPress={() => { void navigate('/admin/imports?type=hrm.tasks'); }}>{t('tf.list.import')}</Button>}
            {can('hrm.tasks.create') && <Button variant="primary" onPress={() => { void navigate('/tasks/new'); }}>{t('tf.list.new')}</Button>}
          </div>)} />
      <form className="erp-row erp-wrap" role="search" aria-label={t('tf.filters')} onSubmit={(e) => e.preventDefault()}>
        {options.length > 1 && <SelectField label={t('tf.filter.company')} options={options} value={company} onChange={(v) => { setCompany(v); setPage(0); }} />}
        <SelectField label={t('tf.filter.status')} options={[{ id: ALL, label: t('tf.all') }, ...TASK_STATUSES.map((s) => ({ id: s, label: t(`tf.status.${s}` as MessageKey) }))]} value={status} onChange={reset(setStatus)} />
        <SelectField label={t('tf.filter.priority')} options={[{ id: ALL, label: t('tf.all') }, ...TASK_PRIORITIES.map((p) => ({ id: p, label: t(`tf.priority.${p}` as MessageKey) }))]} value={priority} onChange={reset(setPriority)} />
        <SelectField label={t('tf.filter.type')} options={[{ id: ALL, label: t('tf.all') }, ...(types.data ?? []).map((x) => ({ id: x.code, label: x.name.en ?? x.code }))]} value={type} onChange={reset(setType)} />
        <DateField label={t('tf.filter.dueFrom')} value={from} onChange={reset(setFrom)} />
        <DateField label={t('tf.filter.dueTo')} value={to} onChange={reset(setTo)} />
        <TextField label={t('tf.filter.search')} help={t('tf.filter.search.help')} value={search} onChange={reset(setSearch)} maxLength={100} />
        <CheckboxField label={t('tf.filter.overdueOnly')} isSelected={overdue} onChange={reset(setOverdue)} />
      </form>
      {list.isPending && <Skeleton lines={6} />}
      {list.isError && <ErrorPanel title={t('tf.loadError')} message={isDenied(list.error) ? t('tf.list.denied') : refusal(list.error)} />}
      {list.data && list.data.items.length === 0 && <EmptyState title={t('tf.list.empty')}>{t('tf.list.empty.body')}</EmptyState>}
      {list.data && list.data.items.length > 0 && (
        <ScrollRegion label={t('tf.list.region')}>
          <table className="erp-table" aria-label={t('tf.list.region')}>
            <thead><tr>
              <th scope="col">{t('tf.col.number')}</th><th scope="col">{t('tf.col.title')}</th><th scope="col">{t('tf.col.status')}</th><th scope="col">{t('tf.col.priority')}</th>
              <th scope="col">{t('tf.col.due')}</th><th scope="col">{t('tf.col.assignees')}</th>
            </tr></thead>
            <tbody>{list.data.items.map((x) => (
              <tr key={x.id}>
                <th scope="row"><Button variant="quiet" onPress={() => { void navigate(`/tasks/${x.id}`); }}><bdi>{x.taskNo}</bdi></Button></th>
                <td><bdi>{x.title}</bdi></td>
                <td><TaskStatusChip status={x.status} overdue={x.overdue} /></td>
                <td>{t(`tf.priority.${x.priority}` as MessageKey)}</td>
                <td>{x.dueDate ? when.date(x.dueDate) : ''}</td>
                <td><People items={x.assignees} /></td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>)}
      {total > 0 && <p className="erp-small" role="status">{t('tf.list.total', { count: formatInteger(total, numbers), n: total })}</p>}
      {total > PAGE && (
        <div className="erp-row">
          <Button variant="quiet" isDisabled={page === 0} onPress={() => setPage(page - 1)}>{t('tf.page.previous')}</Button>
          <Button variant="quiet" isDisabled={(page + 1) * PAGE >= total} onPress={() => setPage(page + 1)}>{t('tf.page.next')}</Button>
        </div>)}
    </div>
  );
}
