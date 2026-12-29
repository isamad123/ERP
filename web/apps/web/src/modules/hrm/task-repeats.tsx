// Tasks that repeat (G11; FR-HRM-TFA-08): the rules a person set up (and, for who manages the templates, everybody's), making or changing one from a task template, for chosen
// people, on every day, chosen weekdays or a day of the month, and stopping one. The server makes each task as the person who set the rule up and checks everything again.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { CustomSection, customBody, customDefaults, customProblems, useCustomFields } from '@erp/engine';
import { Banner, Button, CheckboxField, DateField, Dialog, EmptyState, ErrorPanel, NumberField, PageHeader, ScrollRegion, SelectField, Skeleton, TextField, useToast } from '@erp/ui';
import { formatInteger, formatWeekday, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import type { DateValue } from 'react-aria-components';
import { parseDate } from '@internationalized/date';
import { ApiProblem } from '../../api/client';
import { sitesApi } from '../../api/sites';
import { taskSetupApi, tasksApi, type Recurrence } from '../../api/tasks';
import { useShell } from '../../shell/context';
import { AssigneeRows, useAssignees, type AssigneeRow } from './task-assign';
import { textOf } from './tasks-model';
import { TASKS_KEY, useRefusal, useWhen } from './tasks-parts';
import './tasks-messages';
import { useEmployeeLabels } from '../hr/employee-numbers';

const NONE = 'none';
const FREQUENCIES = ['daily', 'weekly', 'monthly'];
const REVIEWERS = ['line_manager', 'assigner'];

function RepeatForm({ company, current, rows, onClose }: { company: string; current: Recurrence | null; rows: AssigneeRow[] | undefined; onClose: () => void }) {
  const { t, server } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const when = useWhen();
  const { numbers } = useLocaleSettings();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const assignees = useAssignees(company, rows);
  const [template, setTemplate] = useState(current?.templateCode ?? '');
  const [frequency, setFrequency] = useState(current?.frequency ?? 'weekly');
  const [weekdays, setWeekdays] = useState<number[]>(current?.weekdays ?? []);
  const [monthDay, setMonthDay] = useState<number | undefined>(current?.monthDay ?? 1);
  const [startsOn, setStartsOn] = useState<DateValue | null>(current ? parseDate(current.startsOn) : null);
  const [endsOn, setEndsOn] = useState<DateValue | null>(current?.endsOn ? parseDate(current.endsOn) : null);
  const [dueAfter, setDueAfter] = useState<number | undefined>(current?.dueAfterDays ?? 0);
  const [dueTime, setDueTime] = useState(current?.dueTime ?? '17:00');
  const [reviewer, setReviewer] = useState(current?.reviewerRule ?? 'line_manager');
  const [site, setSite] = useState(current?.assignedSiteId ?? NONE);
  const fields = useCustomFields('hrm.tasks', company, true);
  const [values, setValues] = useState<Record<string, unknown> | null>(null);
  const [own, setOwn] = useState<Record<string, string>>({});
  const custom = values ?? { ...customDefaults(fields.data ?? []), ...(current?.custom ?? {}) };
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const templates = useQuery({ queryKey: [...TASKS_KEY, 'templates', company], queryFn: ({ signal }) => taskSetupApi.templates(company, false, signal), staleTime: 60_000 });
  const sites = useQuery({ queryKey: ['hrm', 'sites', 'list', company, ''], queryFn: ({ signal }) => sitesApi.list({ companyId: company }, signal), enabled: can('hrm.attendance_sites.read'), staleTime: 60_000 });
  const save = useMutation({
    mutationFn: () => tasksApi.saveRepeat(current?.id ?? null, {
      ...(current ? { rowVersion: current.rowVersion } : { companyId: company }), templateCode: template, assignees: assignees.writes, frequency, weekdays, ...(frequency === 'monthly' ? { monthDay } : {}),
      startsOn: startsOn?.toString() ?? '', ...(endsOn ? { endsOn: endsOn.toString() } : {}), dueAfterDays: dueAfter ?? 0, dueTime, reviewerRule: reviewer, ...(site !== NONE ? { assignedSiteId: site } : {}),
      custom: customBody(fields.data ?? [], custom),
    }),
    onSuccess: async () => { toast.success(t('tf.repeat.saved')); await queryClient.invalidateQueries({ queryKey: TASKS_KEY }); onClose(); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : new ApiProblem(0, 'tf.error.generic', [], {}, null)),
  });
  const submit = () => { const missing = customProblems(fields.data ?? [], custom); setOwn(missing); if (Object.keys(missing).length === 0) save.mutate(); };
  const words = problem ? Object.values(problem.fieldErrors).map((v) => server(v[0] ?? '') ?? v[0]).join(' ') || refusal(problem) : null;
  const ready = writable && template !== '' && assignees.ready && startsOn !== null && (frequency !== 'weekly' || weekdays.length > 0);
  return (
    <Dialog title={t(current ? 'tf.repeat.change' : 'tf.repeat.new')} isOpen onOpenChange={(open) => { if (!open) onClose(); }} drawer
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('tf.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!ready} onPress={submit}>{t('tf.setup.save')}</Button>
      </>)}>
      {words && <Banner tone="danger" title={words}>{null}</Banner>}
      <SelectField label={t('tf.form.template')} isRequired value={template} onChange={setTemplate} options={(templates.data ?? []).map((x) => ({ id: x.code, label: textOf(x.name, when.lang) || x.code }))} />
      <AssigneeRows assignees={assignees} />
      <SelectField label={t('tf.repeat.frequency')} value={frequency} onChange={setFrequency} options={FREQUENCIES.map((f) => ({ id: f, label: t(`tf.repeat.${f}` as MessageKey) }))} />
      {frequency === 'weekly' && (
        <fieldset className="erp-row erp-wrap">
          <legend>{t('tf.repeat.days')}</legend>
          {[1, 2, 3, 4, 5, 6, 0].map((d) => <CheckboxField key={d} label={formatWeekday(d, when.lang, numbers)} isSelected={weekdays.includes(d)} onChange={(on) => setWeekdays(on ? [...weekdays, d] : weekdays.filter((x) => x !== d))} />)}
        </fieldset>)}
      {frequency === 'monthly' && <NumberField label={t('tf.repeat.monthDay')} help={t('tf.repeat.monthDay.help')} value={monthDay} onChange={setMonthDay} minValue={1} maxValue={31} />}
      <div className="erp-row erp-wrap">
        <DateField label={t('tf.repeat.startsOn')} isRequired value={startsOn} onChange={setStartsOn} />
        <DateField label={t('tf.repeat.endsOn')} value={endsOn} onChange={setEndsOn} />
        <NumberField label={t('tf.repeat.dueAfter')} value={dueAfter} onChange={setDueAfter} minValue={0} maxValue={366} />
        <TextField label={t('tf.form.dueTime')} help={t('tf.form.dueTime.help')} isCode inputMode="numeric" maxLength={5} value={dueTime} onChange={setDueTime} />
      </div>
      <SelectField label={t('tf.form.reviewerRule')} value={reviewer} onChange={setReviewer} options={REVIEWERS.map((r) => ({ id: r, label: t(`tf.reviewerRule.${r}` as MessageKey) }))} />
      {can('hrm.attendance_sites.read') && <SelectField label={t('tf.form.site')} help={t('tf.form.site.help')} value={site} onChange={setSite}
        options={[{ id: NONE, label: t('tf.form.none') }, ...(sites.data?.items ?? []).map((s) => ({ id: s.id, label: textOf(s.locationName, when.lang) || s.locationCode || s.id }))]} />}
      <CustomSection fields={fields.data ?? []} values={custom} stored={current?.custom ?? {}} problems={own} editable={writable} onChange={(k, v) => setValues({ ...custom, [k]: v })} />
      <p className="erp-small">{t('tf.repeat.asYou')}</p>
    </Dialog>
  );
}

export function Repeats({ company }: { company: string }) {
  const { t, server } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const when = useWhen();
  const { numbers } = useLocaleSettings();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [edit, setEdit] = useState<{ rule: Recurrence | null; rows?: AssigneeRow[] } | null>(null);
  const list = useQuery({ queryKey: [...TASKS_KEY, 'repeats', company], queryFn: ({ signal }) => tasksApi.repeats(company, signal), enabled: !!company, retry: false });
  // The people a rule is for, named by id so that a rule about anybody can be changed (gap part G2).
  const labels = useEmployeeLabels((list.data ?? []).flatMap((r) => r.assignees.filter((a) => a.kind !== 'department').map((a) => a.id)), can('hrm.employments.read'));
  const stop = useMutation({
    mutationFn: (r: Recurrence) => tasksApi.stopRepeat(r.id, r.rowVersion),
    onSuccess: async () => { toast.success(t('tf.repeat.stopped')); await queryClient.invalidateQueries({ queryKey: TASKS_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  const often = (r: Recurrence) => (r.frequency === 'weekly' ? r.weekdays.map((d) => formatWeekday(d, when.lang, numbers)).join(', ')
    : r.frequency === 'monthly' ? t('tf.repeat.onDay', { n: formatInteger(r.monthDay ?? 1, numbers) }) : t('tf.repeat.daily'));
  const rowsOf = (r: Recurrence): AssigneeRow[] => r.assignees.map((a) => (a.kind === 'department' ? { kind: a.kind, value: a.id, person: null } : { kind: a.kind, value: '', person: { id: a.id, label: labels.get(a.id) ?? t('engine.value.hidden') } }));
  const mayMake = can('hrm.tasks.create') && can('hrm.tasks.assign');
  return (
    <>
      <PageHeader title={t('tf.repeat.title')} description={t('tf.repeat.description')}
        actions={mayMake ? <Button variant="primary" isDisabled={!writable} onPress={() => setEdit({ rule: null })}>{t('tf.repeat.new')}</Button> : undefined} />
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('tf.loadError')} message={refusal(list.error)} />}
      {list.data?.length === 0 && <EmptyState title={t('tf.repeat.empty')} />}
      {!!list.data?.length && (
        <ScrollRegion label={t('tf.repeat.title')}>
          <table className="erp-table" aria-label={t('tf.repeat.title')}>
            <thead><tr><th scope="col">{t('tf.form.template')}</th><th scope="col">{t('tf.repeat.frequency')}</th><th scope="col">{t('tf.repeat.next')}</th><th scope="col">{t('tf.col.status')}</th><th scope="col">{t('tf.actions')}</th></tr></thead>
            <tbody>{list.data.map((r) => (
              <tr key={r.id}>
                <th scope="row"><bdi>{r.templateCode}</bdi></th>
                <td>{often(r)}</td>
                <td>{r.nextOn ? when.date(r.nextOn) : ''}</td>
                <td>{t(r.status === 'active' ? 'tf.repeat.on' : 'tf.repeat.off')}{r.lastError && <div role="alert">{server(r.lastError) ?? r.lastError}</div>}</td>
                <td>{r.status === 'active' && (
                  <div className="erp-row">
                    {r.mine && mayMake && <Button variant="quiet" isDisabled={!writable} onPress={() => setEdit({ rule: r, rows: rowsOf(r) })}>{t('tf.repeat.change')}</Button>}
                    <Button variant="quiet" isDisabled={!writable} isPending={stop.isPending} onPress={() => stop.mutate(r)}>{t('tf.repeat.stop')}</Button>
                  </div>)}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>)}
      {edit && <RepeatForm company={company} current={edit.rule} rows={edit.rows} onClose={() => setEdit(null)} />}
    </>
  );
}
