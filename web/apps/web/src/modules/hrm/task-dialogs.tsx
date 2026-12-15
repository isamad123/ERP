// The dialogs of a field task's page (slice S1.67c Build items 17 to 19; FR-HRM-TFA-14, -19, -27 to -31, -36): a reason for a hold, cancel, close or reopen, a progress update, a
// checkpoint with a note, the submission with its evidence, "cannot be performed" with a reason of the customer's list, and reassignment to a colleague by employee number. Each
// sends one action and shows the server's refusal in its own words; the server judges every move again (the status model is data).
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, NumberField, SelectField, TextAreaField, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { policiesApi } from '../../api/policies';
import { FILE_KINDS, tasksApi, type TaskDetail } from '../../api/tasks';
import { useShell } from '../../shell/context';
import { evidenceMissing, checkpointProgress } from './tasks-model';
import { EvidencePicker, type Picked } from './task-evidence';
import { TASKS_KEY, useRefusal } from './tasks-parts';
import './tasks-messages';

interface DialogProps { task: TaskDetail; onClose: () => void }

/** Runs one mutation, closes on success, shows the refusal (field errors under their fields) otherwise. */
function useSender(send: () => Promise<unknown>, successKey: MessageKey, onClose: () => void) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const [text, setText] = useState<string | null>(null);
  const mutation = useMutation({
    mutationFn: () => send(),
    onSuccess: async () => { toast.success(t(successKey)); await queryClient.invalidateQueries({ queryKey: TASKS_KEY }); onClose(); },
    onError: (e) => { setProblem(e instanceof ApiProblem ? e : null); setText(refusal(e)); },
  });
  return { mutation, problem, text, field: (name: string) => problem?.fieldErrors[name]?.[0] };
}

export type ReasonAction = 'hold' | 'cancel' | 'close' | 'reopen' | 'resume';

export function ReasonDialog({ task, action, onClose }: DialogProps & { action: ReasonAction }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const [reason, setReason] = useState('');
  const required = action === 'hold' || action === 'reopen' || (action === 'cancel' && task.status !== 'draft') || (action === 'close' && task.status === 'rejected');
  const s = useSender(() => tasksApi.act(task.id, action, { reason: reason.trim() || undefined, rowVersion: task.rowVersion }), `tf.act.${action}.done` as MessageKey, onClose);
  const err = s.field('reason');
  return (
    <Dialog title={t(`tf.act.${action}.title` as MessageKey)} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('tf.cancel')}</Button>
        <Button variant={action === 'cancel' ? 'danger' : 'primary'} isPending={s.mutation.isPending} isDisabled={!writable || (required && reason.trim() === '')} onPress={() => s.mutation.mutate()}>{t(`tf.act.${action}.send` as MessageKey)}</Button>
      </>)}>
      {s.text && !err && <Banner tone="danger" title={s.text}>{null}</Banner>}
      <p><bdi>{task.taskNo}</bdi> · <bdi>{task.title}</bdi></p>
      {action !== 'resume' && <TextAreaField label={t(required ? 'tf.reason' : 'tf.reason.optional')} isRequired={required} value={reason} onChange={setReason} maxLength={1000} error={err ? server(err) ?? err : null} />}
    </Dialog>
  );
}

export function ProgressDialog({ task, onClose }: DialogProps) {
  const { t, server } = useText();
  const { writable } = useShell();
  const [comment, setComment] = useState('');
  const [minutes, setMinutes] = useState<number | undefined>(undefined);
  const s = useSender(() => tasksApi.progress(task.id, { comment: comment.trim() || undefined, workMinutes: minutes || undefined }), 'tf.progress.done', onClose);
  const err = (n: string) => { const e = s.field(n); return e ? server(e) ?? e : null; };
  return (
    <Dialog title={t('tf.progress.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('tf.cancel')}</Button>
        <Button variant="primary" isPending={s.mutation.isPending} isDisabled={!writable || (comment.trim() === '' && !minutes)} onPress={() => s.mutation.mutate()}>{t('tf.progress.send')}</Button>
      </>)}>
      {s.text && !s.problem?.fieldErrors && <Banner tone="danger" title={s.text}>{null}</Banner>}
      <TextAreaField label={t('tf.progress.comment')} value={comment} onChange={setComment} maxLength={2000} error={err('comment')} />
      <NumberField label={t('tf.progress.minutes')} help={t('tf.progress.minutes.help')} value={minutes} onChange={setMinutes} minValue={0} maxValue={1440} error={err('workMinutes')} />
    </Dialog>
  );
}

export function CheckpointDialog({ task, checkpointId, onClose }: DialogProps & { checkpointId: string }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const [note, setNote] = useState('');
  const checkpoint = task.checkpoints.find((c) => c.id === checkpointId);
  const s = useSender(() => tasksApi.checkpoint(task.id, checkpointId, { note: note.trim() || undefined }), 'tf.checkpoint.done', onClose);
  const err = s.field('note');
  return (
    <Dialog title={t('tf.checkpoint.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('tf.cancel')}</Button>
        <Button variant="primary" isPending={s.mutation.isPending} isDisabled={!writable} onPress={() => s.mutation.mutate()}>{t('tf.checkpoint.send')}</Button>
      </>)}>
      {s.text && !err && <Banner tone="danger" title={s.text}>{null}</Banner>}
      <p><bdi>{checkpoint?.title}</bdi></p>
      <TextAreaField label={t('tf.checkpoint.note')} value={note} onChange={setNote} maxLength={1000} error={err ? server(err) ?? err : null} />
    </Dialog>
  );
}

export function SubmitDialog({ task, onClose }: DialogProps) {
  const { t, server } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [summary, setSummary] = useState('');
  const [minutes, setMinutes] = useState<number | undefined>(undefined);
  const [recipient, setRecipient] = useState('');
  const [picked, setPicked] = useState<Picked[]>([]);
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const [text, setText] = useState<string | null>(null);
  const [failed, setFailed] = useState<string[]>([]);
  const progress = checkpointProgress(task);
  const have = { photos: picked.filter((p) => p.kind === FILE_KINDS.photo).length, documents: picked.filter((p) => p.kind === FILE_KINDS.document).length, signature: picked.some((p) => p.kind === FILE_KINDS.signature) };
  const missing = evidenceMissing(task.evidenceRules, have, summary, minutes ?? null, recipient, progress.requiredLeft);
  const send = useMutation({
    mutationFn: async () => {
      // Each file is uploaded to the task first; a file that fails is named and nothing is submitted, so the person can retry with the same choice.
      const ids: string[] = [];
      let signatureId: string | undefined;
      const bad: string[] = [];
      for (const p of picked) {
        try {
          const made = await tasksApi.upload(task.id, p.file, p.kind);
          if (p.kind === FILE_KINDS.signature) signatureId = made.id; else ids.push(made.id);
        } catch {
          bad.push(p.file.name);
        }
      }
      setFailed(bad);
      if (bad.length > 0) throw new Error('upload');
      return tasksApi.submit(task.id, { summary: summary.trim() || undefined, workMinutes: minutes || undefined, fileIds: ids, signatureFileId: signatureId, recipientName: recipient.trim() || undefined, rowVersion: task.rowVersion });
    },
    onSuccess: async () => { toast.success(t('tf.submit.done')); await queryClient.invalidateQueries({ queryKey: TASKS_KEY }); onClose(); },
    onError: (e) => { setProblem(e instanceof ApiProblem ? e : null); setText(e instanceof ApiProblem ? refusal(e) : t('tf.submit.uploadFailed')); },
  });
  const err = (n: string) => { const e = problem?.fieldErrors[n]?.[0]; return e ? server(e) ?? e : null; };
  return (
    <Dialog title={t('tf.submit.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('tf.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || missing.length > 0} onPress={() => send.mutate()}>{t('tf.submit.send')}</Button>
      </>)}>
      {text && !problem?.fieldErrors.summary && <Banner tone="danger" title={text}>{failed.length > 0 ? <ul>{failed.map((f) => <li key={f}><bdi>{f}</bdi></li>)}</ul> : null}</Banner>}
      {missing.length > 0 && (
        <Banner tone="info" title={t('tf.submit.missing')}>
          <ul>{missing.map((m) => <li key={m}>{t(`tf.submit.need.${m}` as MessageKey, { count: m === 'photos' ? task.evidenceRules.photos : task.evidenceRules.documents, left: progress.requiredLeft })}</li>)}</ul>
        </Banner>)}
      <TextAreaField label={t('tf.submit.summary')} isRequired={task.evidenceRules.summaryRequired} value={summary} onChange={setSummary} maxLength={4000} error={err('summary')} />
      <NumberField label={t('tf.progress.minutes')} isRequired={task.evidenceRules.workMinutesRequired} value={minutes} onChange={setMinutes} minValue={0} maxValue={1440} error={err('workMinutes')} />
      <EvidencePicker kind={FILE_KINDS.photo} picked={picked} onChange={setPicked} isDisabled={send.isPending} />
      <EvidencePicker kind={FILE_KINDS.document} picked={picked} onChange={setPicked} isDisabled={send.isPending} />
      {task.evidenceRules.signature && (<>
        <TextField label={t('tf.submit.recipient')} isRequired value={recipient} onChange={setRecipient} maxLength={200} error={err('recipientName')} />
        <EvidencePicker kind={FILE_KINDS.signature} picked={picked} onChange={setPicked} isDisabled={send.isPending} single />
      </>)}
    </Dialog>
  );
}

export function CannotPerformDialog({ task, onClose }: DialogProps) {
  const { t, server } = useText();
  const { writable } = useShell();
  const { locale } = useLocaleSettings();
  const [blocker, setBlocker] = useState('');
  const [comment, setComment] = useState('');
  const list = useQuery({ queryKey: [...TASKS_KEY, 'blockers'], queryFn: ({ signal }) => tasksApi.blockers(signal), staleTime: 60_000 });
  const s = useSender(() => tasksApi.cannotPerform(task.id, { blocker, comment: comment.trim() || undefined }), 'tf.cannot.done', onClose);
  const err = (n: string) => { const e = s.field(n); return e ? server(e) ?? e : null; };
  return (
    <Dialog title={t('tf.cannot.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('tf.cancel')}</Button>
        <Button variant="danger" isPending={s.mutation.isPending} isDisabled={!writable || blocker === ''} onPress={() => s.mutation.mutate()}>{t('tf.cannot.send')}</Button>
      </>)}>
      {s.text && !s.problem?.fieldErrors.blocker && <Banner tone="danger" title={s.text}>{null}</Banner>}
      <Banner tone="info" title={t('tf.cannot.info')}>{null}</Banner>
      <SelectField label={t('tf.cannot.blocker')} isRequired value={blocker} onChange={setBlocker} placeholder={t('tf.cannot.choose')} error={err('blocker')}
        options={(list.data ?? []).map((b) => ({ id: b.code, label: (locale === 'ur' ? b.label.ur : b.label.en) ?? b.label.en ?? b.code }))} />
      <TextAreaField label={t('tf.cannot.comment')} value={comment} onChange={setComment} maxLength={1000} error={err('comment')} />
    </Dialog>
  );
}

/** Gives one assignee's part of the work to a colleague, found by employee number among the company's current employments (the server checks the scope and the company). */
export function ReassignDialog({ task, onClose }: DialogProps) {
  const { t, server } = useText();
  const { writable } = useShell();
  const [from, setFrom] = useState(task.assignees[0]?.employmentId ?? '');
  const [no, setNo] = useState('');
  const [reason, setReason] = useState('');
  const people = useQuery({ queryKey: ['hrm', 'policy-employments', task.companyId], queryFn: () => policiesApi.employments(task.companyId), staleTime: 60_000 });
  const wanted = no.trim().toLowerCase();
  const target = wanted === '' ? undefined : (people.data ?? []).find((e) => e.employeeNo.toLowerCase() === wanted);
  const s = useSender(() => tasksApi.reassign(task.id, { fromEmploymentId: from, toEmploymentId: target?.id ?? '', reason: reason.trim(), rowVersion: task.rowVersion }), 'tf.reassign.done', onClose);
  const err = (n: string) => { const e = s.field(n); return e ? server(e) ?? e : null; };
  return (
    <Dialog title={t('tf.reassign.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('tf.cancel')}</Button>
        <Button variant="primary" isPending={s.mutation.isPending} isDisabled={!writable || !target || reason.trim() === '' || from === ''} onPress={() => s.mutation.mutate()}>{t('tf.reassign.send')}</Button>
      </>)}>
      {s.text && !s.problem?.fieldErrors.reason && <Banner tone="danger" title={s.text}>{null}</Banner>}
      <SelectField label={t('tf.reassign.from')} value={from} onChange={setFrom} options={task.assignees.map((a) => ({ id: a.employmentId, label: a.employeeNo }))} />
      <TextField label={t('tf.reassign.to')} isCode value={no} onChange={setNo} maxLength={40} help={t('tf.reassign.to.help')} error={wanted !== '' && !people.isPending && !target ? t('tf.reassign.unknown') : null} />
      <TextAreaField label={t('tf.reason')} isRequired value={reason} onChange={setReason} maxLength={1000} error={err('reason')} />
    </Dialog>
  );
}
