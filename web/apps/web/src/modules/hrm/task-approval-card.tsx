// The task review card of the shared approvals inbox (slice S1.67c Build item 18; FR-HRM-TFA-24, -46, -48, FR-XM-32): under the generic fields of a review the reviewer sees the task's
// checkpoints and what the assignee submitted: the summary, time, the photographs and documents, the recipient's signature and name. The decision buttons and the comment dialog are
// the inbox's own (approve, return with a comment, reject with a reason); nobody who did the work decides it, and the server refuses it again.
import { useQuery } from '@tanstack/react-query';
import { Link, Skeleton } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { tasksApi } from '../../api/tasks';
import type { ApprovalCardProps } from '../kernel/approval-cards';
import { EvidenceViewer } from './task-evidence';
import { checkpointProgress } from './tasks-model';
import { People, TASKS_KEY, useWhen } from './tasks-parts';
import './tasks-messages';

export default function TaskReviewCard({ documentId }: ApprovalCardProps) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const when = useWhen();
  const task = useQuery({ queryKey: [...TASKS_KEY, 'one', documentId], queryFn: ({ signal }) => tasksApi.get(documentId, signal), retry: false });
  if (task.isPending) return <Skeleton lines={4} />;
  if (task.isError) return <section aria-label={t('tf.card.title')}><p className="erp-muted" role="status">{t('tf.card.unavailable')}</p></section>;
  const d = task.data;
  const progress = checkpointProgress(d);
  return (
    <section aria-labelledby="erp-task-card" className="erp-stack">
      <h3 id="erp-task-card">{t('tf.card.title')}</h3>
      <dl className="erp-facts">
        <dt>{t('tf.col.task')}</dt><dd><bdi>{d.taskNo}</bdi> · <bdi>{d.title}</bdi></dd>
        <dt>{t('tf.facts.assignees')}</dt><dd><People items={d.assignees} /></dd>
        {d.dueAt && <><dt>{t('tf.facts.due')}</dt><dd>{when.moment(d.dueAt)}</dd></>}
        {d.submittedAt && <><dt>{t('tf.submission.submittedAt')}</dt><dd>{when.moment(d.submittedAt)}</dd></>}
        <dt>{t('tf.tab.checkpoints')}</dt><dd>{t('tf.checkpoints.progress', { done: formatInteger(progress.done, numbers), total: formatInteger(progress.total, numbers) })}</dd>
        {d.reworkCount > 0 && <><dt>{t('tf.facts.rework')}</dt><dd>{formatInteger(d.reworkCount, numbers)}</dd></>}
      </dl>
      {d.instructions && <details><summary>{t('tf.section.instructions')}</summary><p style={{ whiteSpace: 'pre-wrap' }}><bdi>{d.instructions}</bdi></p></details>}
      <h4>{t('tf.tab.evidence')}</h4>
      <EvidenceViewer taskId={d.id} />
      <p className="erp-small"><Link href={`/tasks/${d.id}`}>{t('tf.card.open')}</Link></p>
    </section>
  );
}
