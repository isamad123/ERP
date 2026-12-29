// Making and changing a draft task (slice S1.67c Build item 17; FR-HRM-TFA-01, -03 to -07, -37, -40): the type (and an optional template), title, instructions, due date and
// time in the company's zone, priority, expected time, the reviewer, the checkpoints, where the work is (the organization location and, when the person may read sites, the assigned
// site that decides "inside the area"), and what the task must wait for. Saving makes a draft; assigning is the next screen. The server checks the scope and every rule again.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate, useParams } from 'react-router';
import { CustomSection, customBody, customDefaults, customProblems, useCustomFields, useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, DateField, EmptyState, ErrorPanel, IconButton, NumberField, PageHeader, SelectField, Skeleton, TextAreaField, TextField, useToast, type Option } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { Plus, X } from 'lucide-react';
import type { DateValue } from 'react-aria-components';
import { parseDate } from '@internationalized/date';
import { ApiProblem } from '../../api/client';
import { sitesApi } from '../../api/sites';
import { COMPLETION_MODES, REVIEWER_RULES, TASK_PRIORITIES, taskSetupApi, tasksApi, type TaskDetail, type TaskWriteBody } from '../../api/tasks';
import { useShell } from '../../shell/context';
import { useCompanyChoice, useOrgNames } from './live-parts';
import { changeSteps, checkpointWrites, kindSteps, textOf, zonedInstant, type CheckpointDraft } from './tasks-model';
import { TASKS_KEY, useRefusal, useWhen, WithEngine } from './tasks-parts';
import { DependencyPicker } from './task-dependencies';
import './tasks-messages';
import { EmployeePicker } from '../hr/employee-pickers';

const NONE = 'none';

function Form({ draft }: { draft: TaskDetail | null }) {
  const { t, server } = useText();
  const { me, can, writable } = useShell();
  const navigate = useNavigate();
  const toast = useToast();
  const refusal = useRefusal();
  const when = useWhen();
  const queryClient = useQueryClient();
  const { company: pickedCompany, setCompany, options } = useCompanyChoice();
  const company = draft?.companyId ?? pickedCompany;
  const names = useOrgNames(company);
  const zone = me.timeZone;
  const dueLocal = draft?.dueAt ? new Intl.DateTimeFormat('sv-SE', { timeZone: zone, year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).format(new Date(draft.dueAt)) : '';
  const [typeCode, setTypeCode] = useState(draft?.type.code ?? '');
  const [templateCode, setTemplateCode] = useState(NONE);
  const [title, setTitle] = useState(draft?.title ?? '');
  const [description, setDescription] = useState(draft?.description ?? '');
  const [instructions, setInstructions] = useState(draft?.instructions ?? '');
  const [deliverables, setDeliverables] = useState(draft?.deliverables ?? '');
  const [priority, setPriority] = useState(draft?.priority ?? 'normal');
  const [dueDate, setDueDate] = useState<DateValue | null>(dueLocal ? parseDate(dueLocal.slice(0, 10)) : null);
  const [dueTime, setDueTime] = useState(dueLocal ? dueLocal.slice(11, 16) : '17:00');
  const [expected, setExpected] = useState<number | undefined>(draft?.expectedMinutes ?? undefined);
  const [mode, setMode] = useState(draft?.completionMode ?? 'shared');
  const [reviewerRule, setReviewerRule] = useState(draft?.reviewerRule ?? 'line_manager');
  const [reviewer, setReviewer] = useState<Option | null>(null);
  const [unit, setUnit] = useState(draft?.orgUnitId ?? NONE);
  const [location, setLocation] = useState(draft?.locationId ?? NONE);
  const [site, setSite] = useState(draft?.assignedLocation?.siteId ?? NONE);
  const [ordered, setOrdered] = useState(draft?.checkpointsOrdered ?? false);
  const [blockStart, setBlockStart] = useState(draft?.blockStart ?? false);
  const [rows, setRows] = useState<CheckpointDraft[]>(draft ? draft.checkpoints.map((c) => ({ title: c.title, required: c.required, evidenceKinds: c.evidenceKinds })) : []);
  const [startDate, setStartDate] = useState<DateValue | null>(draft?.startDate ? parseDate(draft.startDate) : null);
  const [activity, setActivity] = useState(draft?.activityCode ?? NONE);
  const [depends, setDepends] = useState<{ id: string; label: string }[]>((draft?.dependencies ?? []).map((d) => ({ id: d.id, label: `${d.taskNo}${d.title ? ` ${d.title}` : ''}` })));
  const fields = useCustomFields('hrm.tasks', company || null, !!company);
  const [customValues, setCustomValues] = useState<Record<string, unknown> | null>(null);
  const [customErrors, setCustomErrors] = useState<Record<string, string>>({});
  const custom = customValues ?? { ...customDefaults(fields.data ?? []), ...(draft?.custom ?? {}) };
  const activities = useQuery({ queryKey: [...TASKS_KEY, 'activities'], queryFn: ({ signal }) => tasksApi.activities(signal), staleTime: 60_000, retry: false });
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const types = useQuery({ queryKey: [...TASKS_KEY, 'types', company], queryFn: ({ signal }) => taskSetupApi.types(company, false, signal), enabled: !!company, staleTime: 60_000 });
  const templates = useQuery({ queryKey: [...TASKS_KEY, 'templates', company], queryFn: ({ signal }) => taskSetupApi.templates(company, false, signal), enabled: !!company, staleTime: 60_000 });
  const sites = useQuery({ queryKey: ['hrm', 'sites', 'list', company, ''], queryFn: ({ signal }) => sitesApi.list({ companyId: company }, signal), enabled: !!company && can('hrm.attendance_sites.read'), staleTime: 60_000 });
  // B188: choosing a kind fills in its steps, its rule for several people and its reviewer; what the person changed stays.
  const chooseKind = (code: string, template?: NonNullable<typeof templates.data>[number]) => {
    const find = (c: string) => (types.data ?? []).find((x) => x.code === c);
    const before = find(typeCode);
    const next = find(code);
    const beforeTemplate = (templates.data ?? []).find((x) => x.code === templateCode);
    setTypeCode(code);
    setRows((r) => changeSteps(r, [...(before?.checkpoints ?? []), ...(beforeTemplate?.checkpoints ?? [])], kindSteps(next?.checkpoints, template?.checkpoints)));
    if (mode === (before?.completionMode ?? 'shared')) setMode(next?.completionMode ?? 'shared');
    if (reviewerRule === (beforeTemplate?.reviewerRule ?? before?.reviewerRule ?? 'line_manager')) setReviewerRule(next?.reviewerRule ?? 'line_manager');
    if (ordered === (before?.checkpointsOrdered ?? false)) setOrdered(next?.checkpointsOrdered ?? false);
  };
  const applyTemplate = (code: string) => {
    setTemplateCode(code);
    const tpl = (templates.data ?? []).find((x) => x.code === code);
    if (!tpl) return;
    chooseKind(tpl.typeCode ?? typeCode, tpl);
    if (!title && tpl.title) setTitle(tpl.title);
    if (!instructions && tpl.instructions) setInstructions(tpl.instructions);
    if (!deliverables && tpl.deliverables) setDeliverables(tpl.deliverables);
    if (tpl.priority) setPriority(tpl.priority);
    if (tpl.expectedMinutes) setExpected(tpl.expectedMinutes);
    if (tpl.reviewerRule && (REVIEWER_RULES as readonly string[]).includes(tpl.reviewerRule)) setReviewerRule(tpl.reviewerRule);
  };
  const body = (): TaskWriteBody => ({
    ...(draft ? { rowVersion: draft.rowVersion } : { companyId: company }),
    typeCode, ...(templateCode !== NONE && !draft ? { templateCode } : {}), title: title.trim(), description: description.trim() || undefined, instructions: instructions.trim() || undefined, deliverables: deliverables.trim() || undefined,
    priority, ...(dueDate ? { dueAt: zonedInstant(dueDate.toString(), dueTime, zone) ?? undefined } : {}), expectedMinutes: expected || undefined,
    ...(unit !== NONE ? { orgUnitId: unit } : {}), ...(location !== NONE ? { locationId: location } : {}), ...(site !== NONE ? { assignedLocation: { siteId: site } } : {}),
    reviewerRule, ...(reviewer ? { reviewerEmploymentId: reviewer.id } : {}), completionMode: mode, checkpoints: checkpointWrites(rows), checkpointsOrdered: ordered, blockStart,
    ...(startDate ? { startDate: startDate.toString() } : {}), ...(activity !== NONE ? { activityCode: activity } : {}), ...(draft?.projectRef ? { projectRef: draft.projectRef } : {}),
    dependsOn: depends.map((d) => d.id), ...((fields.data ?? []).length > 0 ? { custom: customBody(fields.data ?? [], custom) } : {}),
  });
  const save = useMutation({
    mutationFn: () => (draft ? tasksApi.update(draft.id, body()) : tasksApi.create(body())),
    onSuccess: async (saved) => { toast.success(t('tf.form.saved')); await queryClient.invalidateQueries({ queryKey: TASKS_KEY }); void navigate(`/tasks/${saved.id}/assign`); },
    onError: (e) => {
      setProblem(e instanceof ApiProblem ? e : new ApiProblem(0, 'tf.error.generic', [], {}, null));
      if (e instanceof ApiProblem) setCustomErrors(Object.fromEntries(Object.entries(e.fieldErrors).filter(([k]) => k.startsWith('custom.')).map(([k, v]) => [k.slice(7), v[0] ?? ''])));
    },
  });
  const err = (n: string) => { const e = problem?.fieldErrors[n]?.[0]; return e ? server(e) ?? e : null; };
  const general = problem && Object.keys(problem.fieldErrors).length === 0 ? refusal(problem) : null;
  const lang = when.lang;
  const canSave = writable && typeCode !== '' && title.trim() !== '' && (!dueDate || zonedInstant(dueDate.toString(), dueTime, zone) !== null) && (reviewerRule !== 'named' || reviewer !== undefined);
  return (
    <div className="erp-page">
      <PageHeader title={t(draft ? 'tf.form.editTitle' : 'tf.form.newTitle')} description={t('tf.form.description')} />
      <form className="erp-stack" onSubmit={(e) => { e.preventDefault(); if (!canSave) return; const own = customProblems(fields.data ?? [], custom); setCustomErrors(own); if (Object.keys(own).length === 0) save.mutate(); }} aria-label={t(draft ? 'tf.form.editTitle' : 'tf.form.newTitle')}>
        {general && <Banner tone="danger" title={general}>{null}</Banner>}
        {!draft && options.length > 1 && <SelectField label={t('tf.filter.company')} options={options} value={company} onChange={(v) => { setCompany(v); chooseKind(''); setReviewer(null); }} />}
        {!draft && (templates.data ?? []).length > 0 && (
          <SelectField label={t('tf.form.template')} help={t('tf.form.template.help')} value={templateCode} onChange={applyTemplate}
            options={[{ id: NONE, label: t('tf.form.template.none') }, ...(templates.data ?? []).map((x) => ({ id: x.code, label: textOf(x.name, lang) || x.code }))]} />)}
        <SelectField label={t('tf.form.type')} isRequired value={typeCode} onChange={(v) => chooseKind(v)} placeholder={t('tf.form.type.choose')} error={err('typeCode')}
          options={(types.data ?? []).map((x) => ({ id: x.code, label: textOf(x.name, lang) || x.code }))} />
        <TextField label={t('tf.form.title')} isRequired value={title} onChange={setTitle} maxLength={200} error={err('title')} />
        <TextAreaField label={t('tf.form.description.label')} value={description} onChange={setDescription} maxLength={4000} error={err('description')} />
        <TextAreaField label={t('tf.form.instructions')} value={instructions} onChange={setInstructions} maxLength={8000} error={err('instructions')} />
        <TextAreaField label={t('tf.form.deliverables')} value={deliverables} onChange={setDeliverables} maxLength={4000} error={err('deliverables')} />
        <div className="erp-row erp-wrap">
          <SelectField label={t('tf.filter.priority')} value={priority} onChange={setPriority} options={TASK_PRIORITIES.map((p) => ({ id: p, label: t(`tf.priority.${p}` as MessageKey) }))} />
          <DateField label={t('tf.form.startDate')} value={startDate} onChange={setStartDate} />
          <DateField label={t('tf.form.dueDate')} help={t('tf.form.dueDate.help')} value={dueDate} onChange={setDueDate} error={err('dueAt')} />
          <TextField label={t('tf.form.dueTime')} help={t('tf.form.dueTime.help')} isCode inputMode="numeric" maxLength={5} value={dueTime} onChange={setDueTime} error={dueDate && zonedInstant(dueDate.toString(), dueTime, zone) === null ? t('tf.form.dueTime.invalid') : null} />
          <NumberField label={t('tf.form.expected')} value={expected} onChange={setExpected} minValue={0} maxValue={100000} error={err('expectedMinutes')} />
        </div>
        <div className="erp-row erp-wrap">
          <SelectField label={t('tf.form.mode')} help={t('tf.form.mode.help')} value={mode} onChange={setMode} options={COMPLETION_MODES.map((m) => ({ id: m, label: t(`tf.mode.${m}` as MessageKey) }))} />
          <SelectField label={t('tf.form.reviewerRule')} value={reviewerRule} onChange={setReviewerRule} options={REVIEWER_RULES.map((r) => ({ id: r, label: t(`tf.reviewerRule.${r}` as MessageKey) }))} />
          {reviewerRule === 'named' && <EmployeePicker label={t('tf.form.reviewerNo')} mode="employment" companyId={company} help={t('tf.reassign.to.help')} value={reviewer} onChange={setReviewer} error={err('reviewerEmploymentId')} />}
        </div>
        <div className="erp-row erp-wrap">
          <SelectField label={t('tf.form.unit')} value={unit} onChange={setUnit} options={[{ id: NONE, label: t('tf.form.none') }, ...names.units]} />
          <SelectField label={t('tf.form.location')} value={location} onChange={setLocation} options={[{ id: NONE, label: t('tf.form.none') }, ...names.locations]} />
          {can('hrm.attendance_sites.read') && <SelectField label={t('tf.form.site')} help={t('tf.form.site.help')} value={site} onChange={setSite} error={err('assignedLocation')}
            options={[{ id: NONE, label: t('tf.form.none') }, ...(sites.data?.items ?? []).map((s) => ({ id: s.id, label: textOf(s.locationName, lang) || s.locationCode || s.id }))]} />}
        </div>
        {(activities.data ?? []).length > 0 && <SelectField label={t('tf.form.activity')} value={activity} onChange={setActivity} error={err('activityCode')}
          options={[{ id: NONE, label: t('tf.form.none') }, ...(activities.data ?? []).map((a) => ({ id: a.code, label: textOf(a.label, lang) || a.code }))]} />}
        <CustomSection fields={fields.data ?? []} values={custom} stored={draft?.custom ?? {}} problems={customErrors} editable={writable} onChange={(k, v) => setCustomValues({ ...custom, [k]: v })} />
        <fieldset className="erp-stack">
          <legend>{t('tf.form.checkpoints')}</legend>
          {rows.map((r, i) => (
            <div key={i} className="erp-row erp-wrap">
              <TextField label={t('tf.form.checkpoint.title', { n: i + 1 })} value={r.title} onChange={(v) => setRows(rows.map((x, j) => (j === i ? { ...x, title: v } : x)))} maxLength={200} />
              <CheckboxField label={t('tf.checkpoints.required')} isSelected={r.required} onChange={(v) => setRows(rows.map((x, j) => (j === i ? { ...x, required: v } : x)))} />
              <IconButton label={t('tf.form.checkpoint.remove', { n: i + 1 })} icon={<X size={16} aria-hidden="true" />} onPress={() => setRows(rows.filter((_, j) => j !== i))} />
            </div>))}
          {err('checkpoints') && <span role="alert">{err('checkpoints')} <bdi>{((problem?.extensions.missingSteps ?? []) as string[]).join(', ')}</bdi></span>}
          <div className="erp-row erp-wrap">
            <Button variant="secondary" icon={<Plus size={16} aria-hidden="true" />} onPress={() => setRows([...rows, { title: '', required: true }])}>{t('tf.form.checkpoint.add')}</Button>
            <CheckboxField label={t('tf.form.ordered')} isSelected={ordered} onChange={setOrdered} />
          </div>
        </fieldset>
        <DependencyPicker companyId={company} self={draft?.id ?? null} value={depends} onChange={setDepends} error={err('dependsOn')} />
        <CheckboxField label={t('tf.form.blockStart')} help={t('tf.form.blockStart.help')} isSelected={blockStart} onChange={setBlockStart} />
        <div className="erp-row">
          <Button variant="primary" type="submit" isPending={save.isPending} isDisabled={!canSave}>{t('tf.form.save')}</Button>
          <Button variant="quiet" onPress={() => { void navigate(draft ? `/tasks/${draft.id}` : '/tasks'); }}>{t('tf.cancel')}</Button>
        </div>
      </form>
    </div>
  );
}

export default function TaskFormScreen() {
  const { t } = useText();
  const { id } = useParams();
  const { can } = useShell();
  const refusal = useRefusal();
  useDocumentTitle(t('tf.form.newTitle'));
  const draft = useQuery({ queryKey: [...TASKS_KEY, 'one', id], queryFn: ({ signal }) => tasksApi.get(id ?? '', signal), enabled: !!id, retry: false });
  if (!can('hrm.tasks.create')) return <div className="erp-page"><PageHeader title={t('tf.form.newTitle')} /><EmptyState title={t('tf.form.denied')} /></div>;
  if (id && draft.isPending) return <div className="erp-page"><Skeleton lines={8} /></div>;
  if (id && draft.isError) return <div className="erp-page"><ErrorPanel title={t('tf.loadError')} message={refusal(draft.error)} /></div>;
  if (id && draft.data && draft.data.status !== 'draft') return <div className="erp-page"><EmptyState title={t('tf.form.notDraft')}>{t('tf.form.notDraft.body')}</EmptyState></div>;
  return <WithEngine><Form draft={id ? draft.data ?? null : null} /></WithEngine>;
}
