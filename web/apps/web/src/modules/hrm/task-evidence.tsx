// Evidence of a field task (slice S1.67c Build items 18, 19; FR-HRM-TFA-29, -46, -62, -64): the assignee picks photographs, documents and the recipient's signature and they are
// uploaded to the task; the reviewer sees each submission with its files, the answers, the signer's name and the decision. A file is fetched through the signed-in client (no
// token in an address; each download is access-logged by the server, every task file being sensitive); a picture is shown from a data address because the page's policy allows
// no blob address. A position never appears here: a task event shows its result and distance only.
import { useRef, useState } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Download, Eye, Paperclip, X } from 'lucide-react';
import { Banner, Button, Dialog, EmptyState, IconButton, Skeleton } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { EVIDENCE_ACCEPT, FILE_KINDS, tasksApi, type Submission, type SubmissionFile } from '../../api/tasks';
import { personLabel, TASKS_KEY, useRefusal, useWhen } from './tasks-parts';
import { minutesParts } from './tasks-model';
import './tasks-messages';

export type Picked = { file: File; kind: string };

/** The files chosen in the submit dialog, by kind; they are uploaded when the person submits. */
export function EvidencePicker({ kind, picked, onChange, isDisabled, single }: { kind: string; picked: Picked[]; onChange: (next: Picked[]) => void; isDisabled?: boolean; single?: boolean }) {
  const { t } = useText();
  const input = useRef<HTMLInputElement>(null);
  const mine = picked.filter((p) => p.kind === kind);
  const label = t(`tf.evidence.pick.${kind}` as MessageKey);
  return (
    <div className="erp-field" role="group" aria-label={label}>
      <span className="erp-label">{label}</span>
      <input ref={input} type="file" multiple={!single} accept={kind === FILE_KINDS.document ? EVIDENCE_ACCEPT : kind === FILE_KINDS.signature ? 'image/png,image/jpeg' : 'image/png,image/jpeg'} hidden aria-hidden="true" tabIndex={-1}
        data-testid={`evidence-${kind}`}
        onChange={(e) => {
          const added = Array.from(e.target.files ?? []).map((file) => ({ file, kind }));
          onChange(single ? [...picked.filter((p) => p.kind !== kind), ...added.slice(0, 1)] : [...picked, ...added]);
          e.target.value = '';
        }} />
      <div><Button variant="secondary" icon={<Paperclip size={16} aria-hidden="true" />} isDisabled={isDisabled} onPress={() => input.current?.click()}>{t('tf.evidence.choose')}</Button></div>
      {mine.length === 0 ? <span className="erp-muted">{t('tf.evidence.none')}</span> : (
        <ul className="erp-stack">
          {mine.map((p, i) => (
            <li key={`${p.file.name}-${i}`} className="erp-row erp-wrap">
              <bdi>{p.file.name}</bdi>
              <IconButton label={t('tf.evidence.remove', { name: p.file.name })} icon={<X size={16} aria-hidden="true" />} isDisabled={isDisabled ?? false} onPress={() => onChange(picked.filter((x) => x !== p))} />
            </li>))}
        </ul>)}
    </div>
  );
}

const asDataUrl = (blob: Blob) => new Promise<string>((resolve, reject) => {
  const reader = new FileReader();
  reader.onload = () => resolve(String(reader.result));
  reader.onerror = () => reject(new Error('read'));
  reader.readAsDataURL(blob);
});

function FileLine({ file }: { file: SubmissionFile }) {
  const { t } = useText();
  const refusal = useRefusal();
  const [preview, setPreview] = useState<string | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const isImage = (file.contentType ?? '').startsWith('image/');
  const fetchIt = useMutation({
    mutationFn: async (mode: 'view' | 'save') => {
      const blob = await tasksApi.fileContent(file.id);
      if (mode === 'view') { setPreview(await asDataUrl(blob)); return; }
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = file.fileName ?? 'file';
      document.body.appendChild(link);
      link.click();
      link.remove();
      URL.revokeObjectURL(url);
    },
    onError: (e) => setProblem(refusal(e)),
  });
  const removed = file.scan === 'removed';
  return (
    <li className="erp-row erp-wrap">
      <span><bdi>{file.fileName ?? t('tf.evidence.removed')}</bdi>{file.kind && <> · {t(`tf.evidence.kind.${file.kind}` as MessageKey)}</>}</span>
      {file.scan && file.scan !== 'clean' && file.scan !== 'removed' && <span className="erp-muted">{t('tf.evidence.scan', { state: file.scan })}</span>}
      {!removed && (<>
        {isImage && <Button variant="quiet" icon={<Eye size={16} aria-hidden="true" />} isPending={fetchIt.isPending} onPress={() => fetchIt.mutate('view')}>{t('tf.evidence.view')}<span className="erp-visually-hidden"> <bdi>{file.fileName}</bdi></span></Button>}
        <Button variant="quiet" icon={<Download size={16} aria-hidden="true" />} isPending={fetchIt.isPending} onPress={() => fetchIt.mutate('save')}>{t('tf.evidence.download')}<span className="erp-visually-hidden"> <bdi>{file.fileName}</bdi></span></Button>
      </>)}
      {problem && <span role="alert" className="erp-muted">{problem}</span>}
      {preview && (
        <Dialog title={file.fileName ?? t('tf.evidence.view')} isOpen onOpenChange={(open) => { if (!open) setPreview(null); }} actions={(close) => <Button variant="quiet" onPress={close}>{t('tf.close')}</Button>}>
          <img src={preview} alt={t('tf.evidence.alt', { name: file.fileName ?? '' })} style={{ maxInlineSize: '100%', blockSize: 'auto' }} />
        </Dialog>)}
    </li>
  );
}

function SubmissionView({ submission }: { submission: Submission }) {
  const { t } = useText();
  const when = useWhen();
  const { numbers } = useLocaleSettings();
  const minutes = submission.workMinutes === null ? null : minutesParts(submission.workMinutes);
  const signature = submission.files.find((f) => f.id === submission.signatureFileId);
  const files = submission.files.filter((f) => f.id !== submission.signatureFileId);
  return (
    <section className="erp-card erp-stack" aria-label={t('tf.submission.revision', { n: formatInteger(submission.revisionNo, numbers) })}>
      <h4>{t('tf.submission.revision', { n: formatInteger(submission.revisionNo, numbers) })}</h4>
      <dl className="erp-facts">
        <dt>{t('tf.submission.submittedAt')}</dt><dd>{when.moment(submission.submittedAt)}{submission.submitter && <> · <bdi>{personLabel(submission.submitter)}</bdi></>}</dd>
        {submission.summary && <><dt>{t('tf.submission.summary')}</dt><dd><bdi>{submission.summary}</bdi></dd></>}
        {minutes && <><dt>{t('tf.submission.time')}</dt><dd>{t('tf.duration', { hours: formatInteger(minutes.hours, numbers), minutes: formatInteger(minutes.minutes, numbers) })}</dd></>}
        {submission.recipientName && <><dt>{t('tf.submission.recipient')}</dt><dd><bdi>{submission.recipientName}</bdi>{submission.signedAt && <> · {when.moment(submission.signedAt)}</>}</dd></>}
        {submission.decidedAt && <><dt>{t('tf.submission.decision')}</dt><dd>{t(`tf.submission.status.${submission.status}` as MessageKey)} · {when.moment(submission.decidedAt)}{submission.decider && <> · <bdi>{personLabel(submission.decider)}</bdi></>}{submission.decisionComment && <> · <bdi>{submission.decisionComment}</bdi></>}</dd></>}
      </dl>
      <h5>{t('tf.submission.files')}</h5>
      {files.length === 0 && !signature ? <span className="erp-muted">{t('tf.submission.noFiles')}</span> : (
        <ul className="erp-stack" style={{ listStyle: 'none', padding: 0, margin: 0 }}>
          {files.map((f) => <FileLine key={f.id} file={f} />)}
          {signature && <FileLine file={{ ...signature, kind: FILE_KINDS.signature }} />}
        </ul>)}
    </section>
  );
}

/** The submissions of a task with their files: the reviewer's evidence viewer and the assignee's own record. */
export function EvidenceViewer({ taskId, enabled = true }: { taskId: string; enabled?: boolean }) {
  const { t } = useText();
  const refusal = useRefusal();
  const submissions = useQuery({ queryKey: [...TASKS_KEY, 'submissions', taskId], queryFn: ({ signal }) => tasksApi.submissions(taskId, signal), enabled, retry: false });
  if (!enabled) return null;
  if (submissions.isPending) return <Skeleton lines={3} />;
  if (submissions.isError) return <Banner tone="info" title={t('tf.evidence.denied')}>{refusal(submissions.error)}</Banner>;
  if (submissions.data.length === 0) return <EmptyState title={t('tf.evidence.empty')} />;
  return (
    <div className="erp-stack" aria-label={t('tf.evidence.region')}>
      {[...submissions.data].sort((a, b) => b.revisionNo - a.revisionNo).map((s) => <SubmissionView key={s.id} submission={s} />)}
    </div>
  );
}
