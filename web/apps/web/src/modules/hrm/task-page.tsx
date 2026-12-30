// A field task's page (slice S1.67c Build items 18, 19; FR-HRM-TFA-15 to -36, -45, -46, -48, -49, -53, -68): the task with its instructions and checkpoints, the buttons its status
// and the person's rights offer (the assignee's work, the manager's moves, the review's way in), the evidence the reviewer sees, the history, the comments, and for the assignee
// the page "who sees what of my task". The server decides every move; nothing here is a rule, only what is worth offering.
import { Fragment, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate, useParams } from 'react-router';
import { CustomValue, shownCustom, useCustomFields, useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs, TextAreaField, useToast } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { tasksApi, type HistoryRow, type TaskDetail } from '../../api/tasks';
import { useShell } from '../../shell/context';
import { EvidenceViewer } from './task-evidence';
import { CannotPerformDialog, CheckpointDialog, ProgressDialog, ReasonDialog, ReassignDialog, SubmitDialog, type ReasonAction } from './task-dialogs';
import { assigneeActions, checkpointProgress, managerActions, minutesParts, nextCheckpointIds, textOf } from './tasks-model';
import { isDenied, People, personLabel, TASKS_KEY, TaskStatusChip, useRefusal, useWhen, WithEngine } from './tasks-parts';
import { VisibilityPanel } from './task-visibility';
import './tasks-messages';

type Dialogue = { kind: 'reason'; action: ReasonAction } | { kind: 'progress' } | { kind: 'checkpoint'; id: string } | { kind: 'submit' } | { kind: 'cannot' } | { kind: 'reassign' } | null;

function History({ taskId, enabled }: { taskId: string; enabled: boolean }) {
  const { t } = useText();
  const when = useWhen();
  const { numbers } = useLocaleSettings();
  const refusal = useRefusal();
  const history = useQuery({ queryKey: [...TASKS_KEY, 'history', taskId], queryFn: ({ signal }) => tasksApi.history(taskId, signal), enabled, retry: false });
  if (history.isPending) return <Skeleton lines={4} />;
  if (history.isError) return <ErrorPanel title={t('tf.loadError')} message={refusal(history.error)} />;
  const line = (h: HistoryRow) => {
    if (h.kind === 'status' && h.toStatus) return h.fromStatus ? t('tf.history.moved', { from: t(`tf.status.${h.fromStatus}` as MessageKey), to: t(`tf.status.${h.toStatus}` as MessageKey) }) : t(`tf.status.${h.toStatus}` as MessageKey);
    return t(`tf.history.${h.kind}` as MessageKey);
  };
  return (
    <ScrollRegion label={t('tf.history.region')}>
      <ol className="erp-stack" style={{ listStyle: 'none', padding: 0, margin: 0 }}>
        {history.data.map((h) => {
          const m = h.workMinutes ? minutesParts(h.workMinutes) : null;
          return (
            <li key={h.id} className="erp-stack">
              <span><strong>{line(h)}</strong> · {when.moment(h.capturedAt)}{h.actor && <> · <bdi>{personLabel(h.actor)}</bdi></>}{h.fromPhone && <> · {t('tf.history.phone')}</>}</span>
              {h.reason && <span>{t('tf.history.reason', { text: h.reason })}</span>}
              {h.comment && <span>{h.visibility === 'reviewers' && <em>{t('tf.history.reviewersOnly')} </em>}<bdi>{h.comment}</bdi></span>}
              {m && <span>{t('tf.duration', { hours: formatInteger(m.hours, numbers), minutes: formatInteger(m.minutes, numbers) })}</span>}
            </li>);
        })}
      </ol>
    </ScrollRegion>
  );
}

function Comments({ task, writable, canReview }: { task: TaskDetail; writable: boolean; canReview: boolean }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [text, setText] = useState('');
  const [visibility, setVisibility] = useState<'all' | 'reviewers'>('all');
  const send = useMutation({
    mutationFn: () => tasksApi.comment(task.id, text.trim(), visibility),
    onSuccess: async () => { setText(''); toast.success(t('tf.comment.done')); await queryClient.invalidateQueries({ queryKey: [...TASKS_KEY, 'history', task.id] }); },
    onError: (e) => toast.error(refusal(e)),
  });
  return (
    <form className="erp-stack" aria-label={t('tf.comment.region')} onSubmit={(e) => { e.preventDefault(); if (text.trim()) send.mutate(); }}>
      <TextAreaField label={t('tf.comment.label')} value={text} onChange={setText} maxLength={2000} />
      {canReview && <SelectField label={t('tf.comment.visibility')} value={visibility} onChange={(v) => setVisibility(v === 'reviewers' ? 'reviewers' : 'all')} options={[{ id: 'all', label: t('tf.comment.visibility.all') }, { id: 'reviewers', label: t('tf.comment.visibility.reviewers') }]} />}
      <div><Button variant="secondary" type="submit" isPending={send.isPending} isDisabled={!writable || text.trim() === ''}>{t('tf.comment.send')}</Button></div>
    </form>
  );
}

export default function TaskPage() {
  return <WithEngine><TaskDetailPage /></WithEngine>;
}

function TaskDetailPage() {
  const { t } = useText();
  const { id = '' } = useParams();
  const { can, writable } = useShell();
  const navigate = useNavigate();
  const when = useWhen();
  const { numbers } = useLocaleSettings();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [dialogue, setDialogue] = useState<Dialogue>(null);
  const task = useQuery({ queryKey: [...TASKS_KEY, 'one', id], queryFn: ({ signal }) => tasksApi.get(id, signal), retry: false });
  const mine = useQuery({
    queryKey: [...TASKS_KEY, 'mine-of', id], enabled: task.isSuccess && can('hrm.tasks.update'), retry: false,
    queryFn: ({ signal }) => tasksApi.mine({ search: task.data?.taskNo, limit: 5 }, signal),
  });
  useDocumentTitle(task.data ? `${task.data.taskNo} ${task.data.title}` : t('tf.page.title'));
  const fields = useCustomFields('hrm.tasks', task.data?.companyId ?? null, !!task.data);
  const version = task.data?.rowVersion ?? 0;
  const act = useMutation({
    mutationFn: (action: 'acknowledge' | 'rework' | 'resume' | 'start') => (action === 'start' ? tasksApi.start(id, { rowVersion: version }) : tasksApi.act(id, action, { rowVersion: version })),
    onSuccess: async (_a, action) => { toast.success(t(`tf.act.${action}.done` as MessageKey)); await queryClient.invalidateQueries({ queryKey: TASKS_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  const refresh = useMutation({
    mutationFn: () => tasksApi.refresh(id, version),
    onSuccess: async (a) => { toast.success(t('tf.refresh.done', { n: formatInteger(a.added.length, numbers) })); await queryClient.invalidateQueries({ queryKey: TASKS_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (task.isPending) return <div className="erp-page"><PageHeader title={t('tf.page.title')} /><Skeleton lines={8} /></div>;
  if (task.isError) {
    return (
      <div className="erp-page"><PageHeader title={t('tf.page.title')} />
        {isDenied(task.error) ? <EmptyState title={t('tf.page.notFound')}>{t('tf.page.notFound.body')}</EmptyState> : <ErrorPanel title={t('tf.loadError')} message={refusal(task.error)} />}
      </div>);
  }
  const d = task.data;
  const isMine = (mine.data?.items ?? []).some((x) => x.id === d.id);
  const open = (x: Dialogue) => setDialogue(x);
  const close = () => setDialogue(null);
  const offered = isMine ? assigneeActions(d.status) : [];
  const moves = managerActions(d.status, d.completionMode === 'each' || d.assignees.length > 1).filter((m) => {
    if (m === 'assign') return can('hrm.tasks.assign');
    if (m === 'hold' || m === 'resume' || m === 'reassign' || m === 'refresh') return can('hrm.tasks.assign');
    if (m === 'cancel') return d.status === 'draft' ? can('hrm.tasks.create') : can('hrm.tasks.cancel');
    if (m === 'close') return can('hrm.tasks.cancel');
    return can('hrm.tasks.reopen');
  });
  const progress = checkpointProgress(d);
  const nextIds = nextCheckpointIds(d);
  const mayEvidence = isMine || can('hrm.tasks.view_evidence') || can('hrm.tasks.review');
  const busy = act.isPending || refresh.isPending;
  const working = d.status === 'in_progress';
  const minutes = d.expectedMinutes ? minutesParts(d.expectedMinutes) : null;
  const detailsView = (
    <div className="erp-stack">
      <dl className="erp-facts">
        <dt>{t('tf.facts.type')}</dt><dd><bdi>{textOf(d.type.name, when.lang) || d.type.code}</bdi></dd>
        <dt>{t('tf.facts.priority')}</dt><dd>{t(`tf.priority.${d.priority}` as MessageKey)}</dd>
        {d.startDate && <><dt>{t('tf.facts.start')}</dt><dd>{when.date(d.startDate)}</dd></>}
        {d.dueAt && <><dt>{t('tf.facts.due')}</dt><dd>{when.moment(d.dueAt)}</dd></>}
        {minutes && <><dt>{t('tf.facts.expected')}</dt><dd>{t('tf.duration', { hours: formatInteger(minutes.hours, numbers), minutes: formatInteger(minutes.minutes, numbers) })}</dd></>}
        {d.orgUnit && <><dt>{t('tf.form.unit')}</dt><dd><bdi>{textOf(d.orgUnit.name, when.lang) || d.orgUnit.code}</bdi></dd></>}
        {d.location && <><dt>{t('tf.form.location')}</dt><dd><bdi>{textOf(d.location.name, when.lang) || d.location.code}</bdi></dd></>}
        {d.activity && <><dt>{t('tf.form.activity')}</dt><dd><bdi>{textOf(d.activity.name, when.lang) || d.activity.code}</bdi></dd></>}
        {shownCustom(fields.data ?? [], d.custom ?? {}).filter((f) => d.custom?.[f.fieldKey] !== undefined).map((f) => <Fragment key={f.fieldKey}><dt><bdi>{textOf(f.label, when.lang) || f.fieldKey}</bdi></dt><dd><CustomValue field={f} value={d.custom?.[f.fieldKey]} /></dd></Fragment>)}
        {(d.dependencies ?? []).length > 0 && <><dt>{t('tf.form.depends')}</dt><dd><ul>{(d.dependencies ?? []).map((x) => (
          <li key={x.id}>{x.readable ? <Link href={`/tasks/${x.id}`}><bdi>{x.taskNo} {x.title}</bdi></Link> : <bdi>{x.taskNo}</bdi>} <TaskStatusChip status={x.status as TaskDetail['status']} /></li>))}</ul></dd></>}
        <dt>{t('tf.facts.assignees')}</dt><dd><People items={d.assignees} /></dd>
        {d.formerAssignees.length > 0 && <><dt>{t('tf.facts.former')}</dt><dd><People items={d.formerAssignees} /></dd></>}
        <dt>{t('tf.facts.mode')}</dt><dd>{t(`tf.mode.${d.completionMode}` as MessageKey)}</dd>
        <dt>{t('tf.facts.reviewer')}</dt><dd>{t(`tf.reviewerRule.${d.reviewerRule ?? 'line_manager'}` as MessageKey)}</dd>
        {d.reworkCount > 0 && <><dt>{t('tf.facts.rework')}</dt><dd>{formatInteger(d.reworkCount, numbers)}</dd></>}
        {d.closureReason && <><dt>{t('tf.facts.closure')}</dt><dd>{t(`tf.closure.${d.closureReason}` as MessageKey)}</dd></>}
        {d.blockedReason && <><dt>{t('tf.facts.blocked')}</dt><dd><bdi>{d.blockedReason}</bdi></dd></>}
      </dl>
      {d.description && <section aria-label={t('tf.section.description')} className="erp-stack"><h3>{t('tf.section.description')}</h3><p style={{ whiteSpace: 'pre-wrap' }}><bdi>{d.description}</bdi></p></section>}
      {d.instructions && <section aria-label={t('tf.section.instructions')} className="erp-stack"><h3>{t('tf.section.instructions')}</h3><p style={{ whiteSpace: 'pre-wrap' }}><bdi>{d.instructions}</bdi></p></section>}
      {d.deliverables && <section aria-label={t('tf.section.deliverables')} className="erp-stack"><h3>{t('tf.section.deliverables')}</h3><p style={{ whiteSpace: 'pre-wrap' }}><bdi>{d.deliverables}</bdi></p></section>}
      <section aria-label={t('tf.section.rules')} className="erp-stack">
        <h3>{t('tf.section.rules')}</h3>
        <ul>
          <li>{t('tf.rules.photos', { n: formatInteger(d.evidenceRules.photos, numbers) })}</li>
          <li>{t('tf.rules.documents', { n: formatInteger(d.evidenceRules.documents, numbers) })}</li>
          {d.evidenceRules.signature && <li>{t('tf.rules.signature')}</li>}
        </ul>
        {d.locationEvents.length === 0
          ? <p className="erp-muted">{t('tf.rules.noLocation')}</p>
          : <Banner tone="info" title={t('tf.rules.location')}>{t('tf.rules.location.body', { events: d.locationEvents.map((e) => t(`tf.locationEvent.${e}` as MessageKey)).join(', ') })}</Banner>}
      </section>
    </div>
  );
  const checkpointsView = d.checkpoints.length === 0 ? <EmptyState title={t('tf.checkpoints.none')} /> : (
    <div className="erp-stack">
      <p>{t('tf.checkpoints.progress', { done: formatInteger(progress.done, numbers), total: formatInteger(progress.total, numbers) })}{d.checkpointsOrdered && <> · {t('tf.checkpoints.ordered')}</>}</p>
      <ol className="erp-stack" style={{ listStyle: 'none', padding: 0, margin: 0 }}>
        {[...d.checkpoints].sort((a, b) => a.sortOrder - b.sortOrder).map((c) => (
          <li key={c.id} className="erp-card erp-stack" aria-label={c.title}>
            <div className="erp-row erp-wrap">
              <strong><bdi>{c.title}</bdi></strong>
              {c.required ? <span className="erp-muted">{t('tf.checkpoints.required')}</span> : <span className="erp-muted">{t('tf.checkpoints.optional')}</span>}
              {c.completedAt ? <span>{t('tf.checkpoints.doneAt', { when: '' })}{when.moment(c.completedAt)}</span> : <span className="erp-muted">{t('tf.checkpoints.open')}</span>}
            </div>
            {c.note && <span><bdi>{c.note}</bdi></span>}
            {isMine && working && c.completedAt === null && (
              <div><Button variant="secondary" isDisabled={!writable || !nextIds.has(c.id) || !can('hrm.tasks.update')} onPress={() => open({ kind: 'checkpoint', id: c.id })}>{t('tf.checkpoints.complete')}<span className="erp-visually-hidden"> <bdi>{c.title}</bdi></span></Button></div>)}
          </li>))}
      </ol>
    </div>
  );
  return (
    <div className="erp-page">
      <PageHeader title={d.title} description={d.taskNo}
        actions={<Button variant="quiet" onPress={() => { void navigate(can('hrm.tasks.read') && !isMine ? '/tasks' : '/tasks/mine'); }}>{t('tf.page.back')}</Button>} />
      <div className="erp-row erp-wrap"><TaskStatusChip status={d.status} overdue={d.overdue} />{d.reassignFlaggedAt && <span className="erp-muted">{t('tf.reassignFlagged')}</span>}</div>
      {!writable && <Banner tone="info" title={t('tf.readonly')}>{null}</Banner>}
      {d.status === 'submitted' && can('hrm.tasks.review') && !isMine && (
        <Banner tone="info" title={t('tf.review.waiting')}>{t('tf.review.waiting.body')} <Link href="/approvals">{t('tf.review.open')}</Link></Banner>)}
      {d.status === 'returned' && isMine && <Banner tone="warning" title={t('tf.returned.title')}>{t('tf.returned.body')}</Banner>}
      {(offered.length > 0 || moves.length > 0) && (
        <div className="erp-row erp-wrap" role="group" aria-label={t('tf.actions')}>
          {offered.includes('acknowledge') && <Button variant="primary" isPending={busy} isDisabled={!writable} onPress={() => act.mutate('acknowledge')}>{t('tf.act.acknowledge.send')}</Button>}
          {offered.includes('start') && <Button variant="primary" isPending={busy} isDisabled={!writable} onPress={() => act.mutate('start')}>{t('tf.act.start.send')}</Button>}
          {offered.includes('progress') && <Button variant="secondary" isDisabled={!writable} onPress={() => open({ kind: 'progress' })}>{t('tf.progress.title')}</Button>}
          {offered.includes('submit') && <Button variant="primary" isDisabled={!writable} onPress={() => open({ kind: 'submit' })}>{t('tf.submit.title')}</Button>}
          {offered.includes('cannotPerform') && <Button variant="quiet" isDisabled={!writable} onPress={() => open({ kind: 'cannot' })}>{t('tf.cannot.title')}</Button>}
          {offered.includes('rework') && <Button variant="primary" isPending={busy} isDisabled={!writable} onPress={() => act.mutate('rework')}>{t('tf.act.rework.send')}</Button>}
          {offered.includes('hold') && moves.includes('hold') === false && <Button variant="quiet" isDisabled={!writable} onPress={() => open({ kind: 'reason', action: 'hold' })}>{t('tf.act.hold.title')}</Button>}
          {d.status === 'draft' && can('hrm.tasks.create') && <Button variant="secondary" isDisabled={!writable} onPress={() => { void navigate(`/tasks/${d.id}/edit`); }}>{t('tf.form.editTitle')}</Button>}
          {moves.includes('assign') && <Button variant="primary" isDisabled={!writable} onPress={() => { void navigate(`/tasks/${d.id}/assign`); }}>{t('tf.assign.title')}</Button>}
          {moves.includes('hold') && <Button variant="secondary" isDisabled={!writable} onPress={() => open({ kind: 'reason', action: 'hold' })}>{t('tf.act.hold.title')}</Button>}
          {moves.includes('resume') && <Button variant="secondary" isPending={busy} isDisabled={!writable} onPress={() => act.mutate('resume')}>{t('tf.act.resume.send')}</Button>}
          {moves.includes('reassign') && <Button variant="secondary" isDisabled={!writable} onPress={() => open({ kind: 'reassign' })}>{t('tf.reassign.title')}</Button>}
          {moves.includes('refresh') && <Button variant="secondary" isPending={busy} isDisabled={!writable} onPress={() => refresh.mutate()}>{t('tf.refresh.send')}</Button>}
          {moves.includes('reopen') && <Button variant="secondary" isDisabled={!writable} onPress={() => open({ kind: 'reason', action: 'reopen' })}>{t('tf.act.reopen.title')}</Button>}
          {moves.includes('close') && <Button variant="secondary" isDisabled={!writable} onPress={() => open({ kind: 'reason', action: 'close' })}>{t('tf.act.close.title')}</Button>}
          {moves.includes('cancel') && <Button variant="danger" isDisabled={!writable} onPress={() => open({ kind: 'reason', action: 'cancel' })}>{t('tf.act.cancel.title')}</Button>}
        </div>)}
      <Tabs label={t('tf.page.sections')} tabs={[
        { id: 'details', title: t('tf.tab.details'), content: detailsView },
        { id: 'checkpoints', title: t('tf.tab.checkpoints'), content: checkpointsView },
        ...(mayEvidence ? [{ id: 'evidence', title: t('tf.tab.evidence'), content: <EvidenceViewer taskId={d.id} /> }] : []),
        { id: 'history', title: t('tf.tab.history'), content: <div className="erp-stack"><History taskId={d.id} enabled /><Comments task={d} writable={writable} canReview={can('hrm.tasks.review')} /></div> },
        ...(isMine ? [{ id: 'visibility', title: t('tf.tab.visibility'), content: <VisibilityPanel taskId={d.id} /> }] : []),
      ]} />
      {dialogue?.kind === 'reason' && <ReasonDialog task={d} action={dialogue.action} onClose={close} />}
      {dialogue?.kind === 'progress' && <ProgressDialog task={d} onClose={close} />}
      {dialogue?.kind === 'checkpoint' && <CheckpointDialog task={d} checkpointId={dialogue.id} onClose={close} />}
      {dialogue?.kind === 'submit' && <SubmitDialog task={d} onClose={close} />}
      {dialogue?.kind === 'cannot' && <CannotPerformDialog task={d} onClose={close} />}
      {dialogue?.kind === 'reassign' && <ReassignDialog task={d} onClose={close} />}
    </div>
  );
}
