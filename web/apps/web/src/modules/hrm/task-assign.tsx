// Assigning a draft task (slice S1.67c Build item 17; FR-HRM-TFA-02, -09 to -11, -69): to one or several employees by number, to a manager's direct team or to a department; the
// person sees who the assignment reaches (the list is frozen when assigned) and the warnings about approved leave, rest days and workload before sending. A warning never blocks;
// the data scope does, in the server's words. "Bulk" is several rows at once; a spreadsheet is the import centre's job.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate, useParams } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { Plus, X } from 'lucide-react';
import { Banner, Button, EmptyState, ErrorPanel, IconButton, Link, PageHeader, SelectField, Skeleton, useToast, type Option } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { tasksApi, type AssigneeWrite, type AssignmentCheck, type TaskDetail } from '../../api/tasks';
import { useShell } from '../../shell/context';
import { useOrgNames } from './live-parts';
import { People, personLabel, TASKS_KEY, TaskStatusChip, useRefusal, useWhen } from './tasks-parts';
import './tasks-messages';
import { EmployeePicker } from '../hr/employee-pickers';
import { RecordPicker } from '../organization/org-record-picker';

type Kind = AssigneeWrite['kind'];
export interface AssigneeRow { kind: Kind; value: string; person: Option | null }
const KINDS: Kind[] = ['employee', 'team', 'department'];

/** The rows of "who it is for": an employee, a manager's team or a department. A person is chosen with the one employee picker, so anybody in the company can be found (gap part G2). */
export function useAssignees(companyId: string, initial: AssigneeRow[] = [{ kind: 'employee', value: '', person: null }]) {
  const names = useOrgNames(companyId);
  const [rows, setRows] = useState<AssigneeRow[]>(initial);
  const resolve = (r: AssigneeRow): AssigneeWrite | null => {
    if (r.kind === 'department') return r.value && r.value !== '' ? { kind: 'department', id: r.value } : null;
    return r.person ? { kind: r.kind, id: r.person.id } : null;
  };
  const resolved = rows.map(resolve);
  return {
    companyId, rows, setRows, units: names.units,
    ready: resolved.length > 0 && resolved.every((r) => r !== null),
    writes: resolved.filter((r): r is AssigneeWrite => r !== null),
  };
}

export function AssigneeRows({ assignees, onChange }: { assignees: ReturnType<typeof useAssignees>; onChange?: () => void }) {
  const { t } = useText();
  const { rows, units, companyId } = assignees;
  const setRows = (next: AssigneeRow[]) => { assignees.setRows(next); onChange?.(); };
  const update = (i: number, next: Partial<AssigneeRow>) => setRows(rows.map((r, j) => (j === i ? { ...r, ...next } : r)));
  return (
    <>
      {rows.map((r, i) => (
        <div key={i} className="erp-row erp-wrap">
          <SelectField label={t('tf.assign.kind', { n: i + 1 })} value={r.kind} onChange={(v) => update(i, { kind: v as Kind, value: '', person: null })} options={KINDS.map((k) => ({ id: k, label: t(`tf.assign.kind.${k}` as MessageKey) }))} />
          {r.kind === 'department'
            ? <RecordPicker label={t('tf.assign.department', { n: i + 1 })} value={r.value} onChange={(v) => update(i, { value: v })} placeholder={t('tf.assign.department.choose')} options={units} />
            : <EmployeePicker key={`${i}-${r.kind}`} label={t(r.kind === 'team' ? 'tf.assign.manager' : 'tf.assign.employee', { n: i + 1 })} mode="employment" companyId={companyId}
              help={t(r.kind === 'team' ? 'tf.assign.manager.help' : 'tf.reassign.to.help')} value={r.person} onChange={(o) => update(i, { person: o })} />}
          {rows.length > 1 && <IconButton label={t('tf.assign.remove', { n: i + 1 })} icon={<X size={16} aria-hidden="true" />} onPress={() => setRows(rows.filter((_, j) => j !== i))} />}
        </div>))}
      <div><Button variant="secondary" icon={<Plus size={16} aria-hidden="true" />} onPress={() => setRows([...rows, { kind: 'employee', value: '', person: null }])}>{t('tf.assign.add')}</Button></div>
    </>
  );
}

function AssignForm({ task }: { task: TaskDetail }) {
  const { t, server } = useText();
  const { writable, can } = useShell();
  const navigate = useNavigate();
  const toast = useToast();
  const refusal = useRefusal();
  const when = useWhen();
  const { numbers } = useLocaleSettings();
  const queryClient = useQueryClient();
  const assignees = useAssignees(task.companyId);
  const { ready, writes } = assignees;
  const [checked, setChecked] = useState<AssignmentCheck | null>(null);
  const [problem, setProblem] = useState<{ text: string; inTask?: boolean } | null>(null);
  const check = useMutation({
    mutationFn: () => tasksApi.check(task.id, writes),
    onSuccess: (a) => { setChecked(a); setProblem(null); },
    onError: (e) => { setChecked(null); setProblem({ text: refusal(e) }); },
  });
  const assign = useMutation({
    mutationFn: () => tasksApi.assign(task.id, writes, task.rowVersion),
    onSuccess: async () => { toast.success(t('tf.assign.done')); await queryClient.invalidateQueries({ queryKey: TASKS_KEY }); void navigate(`/tasks/${task.id}`); },
    // B189: a refusal about the task itself (no due date, no reviewer) says which in words and leads back to the form.
    onError: (e) => {
      const fields = e instanceof ApiProblem ? e.fieldErrors : {};
      const words = ['dueAt', 'reviewerEmploymentId'].flatMap((f) => fields[f] ?? []).map((k) => server(k) ?? k);
      setProblem({ text: words.join(' ') || refusal(e), inTask: words.length > 0 });
    },
  });
  return (
    <div className="erp-page">
      <PageHeader title={t('tf.assign.title')} description={t('tf.assign.description')} />
      <section className="erp-card erp-stack" aria-label={task.title}>
        <strong><bdi>{task.title}</bdi></strong>
        <span><bdi>{task.taskNo}</bdi> · <TaskStatusChip status={task.status} />{task.dueAt && <> · {t('tf.dueOn', { date: '' })}{when.moment(task.dueAt)}</>}</span>
        <span>{t(`tf.mode.${task.completionMode}` as MessageKey)}</span>
      </section>
      {problem && <Banner tone="danger" title={problem.text}>{problem.inTask && can('hrm.tasks.create') ? <Link href={`/tasks/${task.id}/edit`}>{t('tf.assign.fix')}</Link> : null}</Banner>}
      <form className="erp-stack" aria-label={t('tf.assign.title')} onSubmit={(e) => e.preventDefault()}>
        <AssigneeRows assignees={assignees} onChange={() => setChecked(null)} />
        <div className="erp-row erp-wrap">
          <Button variant="secondary" isPending={check.isPending} isDisabled={!writable || !ready} onPress={() => check.mutate()}>{t('tf.assign.check')}</Button>
          <Button variant="primary" isPending={assign.isPending} isDisabled={!writable || !ready || checked === null} onPress={() => assign.mutate()}>{t('tf.assign.send')}</Button>
          <Button variant="quiet" onPress={() => { void navigate(`/tasks/${task.id}`); }}>{t('tf.cancel')}</Button>
        </div>
        {ready && checked === null && <p className="erp-small erp-muted">{t('tf.assign.checkFirst')}</p>}
      </form>
      {checked && (
        <section className="erp-stack" aria-label={t('tf.assign.reach.region')} aria-live="polite">
          <h3>{t('tf.assign.reach', { n: formatInteger(checked.people.length, numbers) })}</h3>
          <People items={checked.people} />
          {checked.warnings.length === 0 ? <p className="erp-muted">{t('tf.assign.noWarnings')}</p> : (
            <Banner tone="warning" title={t('tf.assign.warnings')}>
              <ul>{checked.warnings.map((w, i) => <li key={i}><bdi>{personLabel(checked.people.find((p) => p.employmentId === w.employmentId))}</bdi>: {t(`tf.assign.warning.${w.kind}` as MessageKey, { n: formatInteger(w.days?.length ?? w.openTasks ?? 0, numbers), start: w.start?.slice(0, 5) ?? '', end: w.end?.slice(0, 5) ?? '' })}</li>)}</ul>
            </Banner>)}
        </section>)}
    </div>
  );
}

export default function TaskAssignScreen() {
  const { t } = useText();
  const { id = '' } = useParams();
  const { can } = useShell();
  const refusal = useRefusal();
  useDocumentTitle(t('tf.assign.title'));
  const task = useQuery({ queryKey: [...TASKS_KEY, 'one', id], queryFn: ({ signal }) => tasksApi.get(id, signal), retry: false });
  if (!can('hrm.tasks.assign')) return <div className="erp-page"><PageHeader title={t('tf.assign.title')} /><EmptyState title={t('tf.assign.denied')} /></div>;
  if (task.isPending) return <div className="erp-page"><Skeleton lines={6} /></div>;
  if (task.isError) return <div className="erp-page"><ErrorPanel title={t('tf.loadError')} message={refusal(task.error)} /></div>;
  if (task.data.status !== 'draft') return <div className="erp-page"><EmptyState title={t('tf.assign.notDraft')}>{t('tf.assign.notDraft.body')}</EmptyState></div>;
  return <AssignForm task={task.data} />;
}
