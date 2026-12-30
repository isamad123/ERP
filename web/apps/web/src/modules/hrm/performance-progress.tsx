// Recording progress and its history (slice S1.49a; FR-HRM-PRF-02): a goal with a numeric target takes the actual figure, a goal without one takes a percentage; a comment and evidence files
// (owner type `hrm.goals`, owner id the goal) go with it. The history lists every entry with its evidence.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, ScrollRegion, Skeleton, TextAreaField, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { performanceApi, type Goal } from '../../api/performance';
import { checkProgress, emptyProgress, progressBody, type ProgressDraft } from './performance-model';
import { EvidenceLinks, EvidenceUpload, useFigure, usePercent, usePerfMessage, usePerfRefusal, useWhen, type Refused } from './performance-parts';
import './performance.css';
import './performance-messages';

export function ProgressDialog({ goal, onClose }: { goal: Goal; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = usePerfRefusal();
  const queryClient = useQueryClient();
  const direction = goal.target?.direction;
  const [draft, setDraft] = useState<ProgressDraft>(emptyProgress);
  const [tried, setTried] = useState(false);
  const [problem, setProblem] = useState<Refused | null>(null);
  const patch = (change: Partial<ProgressDraft>) => setDraft((d) => ({ ...d, ...change }));
  const local = tried ? checkProgress(draft, direction) : {};
  const field = (name: 'actual' | 'percent'): string | null => (local[name] ? t(local[name] as MessageKey) : (problem?.fields[name === 'percent' ? 'progress' : 'actual'] ?? null));
  const save = useMutation({
    mutationFn: () => performanceApi.recordProgress(goal.id, progressBody(draft, direction)),
    onSuccess: async () => { toast.success(t('perf.progress.recorded')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'performance'] }); onClose(); },
    onError: (e) => setProblem(refusal(e)),
  });
  const submit = () => {
    setTried(true);
    if (Object.keys(checkProgress(draft, direction)).length > 0) { setProblem({ message: t('perf.fix'), fields: {} }); return; }
    setProblem(null);
    save.mutate();
  };
  return (
    <Dialog title={t('perf.progress.title', { goal: goal.title })} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('perf.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} onPress={submit}>{t('perf.progress.save')}</Button>
      </>}>
      {problem && <Banner tone="danger" title={problem.message}>{null}</Banner>}
      <p className="erp-muted">{direction === 'none' ? t('perf.progress.help.percent') : t('perf.progress.help.actual')}</p>
      {direction === 'none'
        ? <TextField label={t('perf.progress.percent')} isRequired isCode inputMode="numeric" value={draft.percent} onChange={(v) => patch({ percent: v })} error={field('percent')} />
        : <TextField label={t('perf.progress.actual')} isRequired isCode inputMode="numeric" value={draft.actual} onChange={(v) => patch({ actual: v })} error={field('actual')} />}
      <TextAreaField label={t('perf.progress.comment')} maxLength={1000} value={draft.comment} onChange={(v) => patch({ comment: v })} error={problem?.fields.comment ?? null} />
      <EvidenceUpload goalId={goal.id} fileIds={draft.fileIds} onChange={(fileIds) => patch({ fileIds })} />
    </Dialog>
  );
}

export function ProgressHistory({ goalId }: { goalId: string }) {
  const { t } = useText();
  const when = useWhen();
  const percent = usePercent();
  const figure = useFigure();
  const message = usePerfMessage();
  const history = useQuery({ queryKey: ['hrm', 'performance', 'progress', goalId], queryFn: ({ signal }) => performanceApi.progress(goalId, signal) });
  return (
    <section className="erp-stack" aria-labelledby="erp-perf-history">
      <h2 id="erp-perf-history">{t('perf.progress.history')}</h2>
      {history.isPending && <Skeleton lines={3} />}
      {history.isError && <ErrorPanel title={t('perf.progress.historyError')} message={message(history.error)} action={<Button onPress={() => { void history.refetch(); }}>{t('perf.retry')}</Button>} />}
      {history.data && history.data.length === 0 && <EmptyState title={t('perf.progress.history.empty')}>{t('perf.progress.history.empty.body')}</EmptyState>}
      {history.data && history.data.length > 0 && (
        <ScrollRegion label={t('perf.progress.history')}>
          <table className="erp-table erp-perf-table">
            <caption className="erp-visually-hidden">{t('perf.progress.history')}</caption>
            <thead><tr>
              <th scope="col">{t('perf.field.when')}</th><th scope="col">{t('perf.field.progress')}</th><th scope="col">{t('perf.progress.actual')}</th><th scope="col">{t('perf.progress.comment')}</th><th scope="col">{t('perf.progress.evidence')}</th>
            </tr></thead>
            <tbody>
              {history.data.map((u) => (
                <tr key={u.id}>
                  <th scope="row">{when.time(u.createdAt)}</th>
                  <td>{percent(u.progress)}</td>
                  <td>{figure(u.actual?.value ?? null)}</td>
                  <td>{u.comment ? <bdi>{u.comment}</bdi> : ''}</td>
                  <td><EvidenceLinks goalId={goalId} fileIds={u.fileIds} /></td>
                </tr>))}
            </tbody>
          </table>
        </ScrollRegion>)}
    </section>
  );
}
