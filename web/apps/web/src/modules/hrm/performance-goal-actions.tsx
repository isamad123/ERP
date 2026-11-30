// The actions on a goal (slice S1.49a; FR-HRM-PRF-02, FR-XM-32): a draft is edited, sent for approval or cancelled; an agreed or running goal takes progress and a new version (which needs the
// manager's approval again). The permission list only hides what is not for the person; the server decides.
import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { performanceApi, type Goal } from '../../api/performance';
import { useShell } from '../../shell/context';
import { GoalFormDialog, type GoalFormMode } from './performance-goal-form';
import { canEditDraft, canNewVersion, canRecordProgress } from './performance-model';
import { ProgressDialog } from './performance-progress';
import { usePerfMessage } from './performance-parts';
import './performance.css';
import './performance-messages';

export function GoalActions({ goal, cycleClosed = false }: { goal: Goal; cycleClosed?: boolean }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const message = usePerfMessage();
  const queryClient = useQueryClient();
  const [form, setForm] = useState<GoalFormMode | null>(null);
  const [progress, setProgress] = useState(false);
  const [cancelling, setCancelling] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const refresh = async () => { await queryClient.invalidateQueries({ queryKey: ['hrm', 'performance'] }); await queryClient.invalidateQueries({ queryKey: ['wf'] }); };
  const submit = useMutation({
    mutationFn: () => performanceApi.submit(goal.id, goal.rowVersion),
    onSuccess: async () => { toast.success(t('perf.goal.submitted')); await refresh(); },
    onError: (e) => toast.error(message(e)),
  });
  const cancel = useMutation({
    mutationFn: () => performanceApi.cancelGoal(goal.id, goal.rowVersion),
    onSuccess: async () => { setCancelling(false); toast.success(t('perf.goal.cancelled')); await refresh(); },
    onError: (e) => setProblem(message(e)),
  });
  const manage = writable && !cycleClosed && can('hrm.goals.manage');
  const record = writable && !cycleClosed && can('hrm.goal_updates.record');
  const label = (key: 'edit' | 'submit' | 'cancel' | 'progress' | 'version') => t(`perf.goal.${key}For`, { goal: goal.title });
  return (
    <div className="erp-row erp-wrap">
      {manage && canEditDraft(goal) && <Button variant="secondary" aria-label={label('edit')} onPress={() => setForm({ kind: 'edit', goal })}>{t('perf.goal.edit')}</Button>}
      {manage && canEditDraft(goal) && <Button variant="primary" aria-label={label('submit')} isPending={submit.isPending} onPress={() => submit.mutate()}>{t('perf.goal.submit')}</Button>}
      {manage && canEditDraft(goal) && <Button variant="danger" aria-label={label('cancel')} onPress={() => { setProblem(null); setCancelling(true); }}>{t('perf.goal.cancel')}</Button>}
      {record && canRecordProgress(goal) && <Button variant="primary" aria-label={label('progress')} onPress={() => setProgress(true)}>{t('perf.goal.progress')}</Button>}
      {manage && canNewVersion(goal) && <Button variant="secondary" aria-label={label('version')} onPress={() => setForm({ kind: 'version', goal })}>{t('perf.goal.version')}</Button>}
      {form && <GoalFormDialog mode={form} onClose={() => setForm(null)} />}
      {progress && <ProgressDialog goal={goal} onClose={() => setProgress(false)} />}
      {cancelling && (
        <Dialog title={t('perf.goal.cancelTitle')} isOpen onOpenChange={setCancelling}
          actions={(close) => <>
            <Button variant="quiet" onPress={close}>{t('perf.goal.keep')}</Button>
            <Button variant="danger" isPending={cancel.isPending} onPress={() => cancel.mutate()}>{t('perf.goal.cancelConfirm')}</Button>
          </>}>
          <p>{t('perf.goal.cancelWarn', { goal: goal.title })}</p>
          {problem && <Banner tone="danger" title={problem}>{null}</Banner>}
        </Dialog>)}
    </div>
  );
}
