// The goal form (slice S1.49a; FR-HRM-PRF-02, FR-XM-32): "Add goal" (for me, for a team member chosen from the cycle's participants, or for a unit or the company where the server says so, G34), "Edit" of a draft, and "New version" of an agreed goal. A new version
// is sent as a change that needs the manager's approval again; the weight changes only for a goal without a parent or sub-goals. The server checks everything again and its words show beside the fields.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, SelectField, TextAreaField, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { performanceApi, type Goal, type GoalLevel } from '../../api/performance';
import {
  DIRECTIONS, FRAMEWORKS, checkGoal, emptyGoal, goalBody, goalDraftOf, goalFieldOf, versionBody, weightMayChange, type GoalDraft, type GoalErrors,
} from './performance-model';
import { UnitPicker } from './performance-pickers';
import { usePerfRefusal, type Refused } from './performance-parts';
import './performance.css';
import './performance-messages';

export type GoalFormMode = { kind: 'add'; cycleId: string; forOwner: boolean; companyId?: string; levels?: readonly GoalLevel[] } | { kind: 'edit'; goal: Goal } | { kind: 'version'; goal: Goal };

export function GoalFormDialog({ mode, onClose }: { mode: GoalFormMode; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = usePerfRefusal();
  const queryClient = useQueryClient();
  const goal = mode.kind === 'add' ? null : mode.goal;
  const cycleId = mode.kind === 'add' ? mode.cycleId : mode.goal.cycleId;
  const [level, setLevel] = useState<GoalLevel>('person');
  const [unit, setUnit] = useState('');
  const needsOwner = mode.kind === 'add' && mode.forOwner && level === 'person';
  const unitMissing = level === 'unit' && !unit;
  const [draft, setDraft] = useState<GoalDraft>(() => (goal ? goalDraftOf(goal) : emptyGoal()));
  const [tried, setTried] = useState(false);
  const [problem, setProblem] = useState<Refused | null>(null);
  const weightLocked = goal !== null && mode.kind === 'version' && !weightMayChange(goal);
  const people = useQuery({ queryKey: ['hrm', 'performance', 'participants', cycleId], queryFn: ({ signal }) => performanceApi.participants(cycleId, signal), enabled: needsOwner });
  const patch = (change: Partial<GoalDraft>) => setDraft((d) => ({ ...d, ...change }));
  const local: GoalErrors = tried ? checkGoal(draft, { needsOwner, weightLocked, was: goal }) : {};
  const fromServer: GoalErrors = {};
  for (const [name, text] of Object.entries(problem?.fields ?? {})) { const field = goalFieldOf(name); if (field && !fromServer[field]) fromServer[field] = text; }
  const say = (field: keyof GoalErrors): string | null => (local[field] ? t(local[field] as MessageKey) : (fromServer[field] ?? null));
  const changed = mode.kind === 'version' ? Object.keys(versionBody(draft, mode.goal)).length > 0 : true;
  const save = useMutation({
    mutationFn: () => {
      if (mode.kind === 'add') return performanceApi.createGoal({ ...goalBody(draft, { cycleId, owner: needsOwner }), ...(level === 'unit' ? { orgUnitId: unit } : level === 'company' ? { companyGoal: true } : {}) });
      if (mode.kind === 'edit') return performanceApi.updateGoal(mode.goal.id, goalBody(draft, { rowVersion: mode.goal.rowVersion, was: mode.goal }));
      return performanceApi.newVersion(mode.goal.id, versionBody(draft, mode.goal));
    },
    onSuccess: async () => {
      toast.success(mode.kind === 'version' ? t('perf.goal.versionSent') : mode.kind === 'edit' ? t('perf.goal.saved') : t('perf.goal.created'));
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'performance'] });
      await queryClient.invalidateQueries({ queryKey: ['wf'] });
      onClose();
    },
    onError: (e) => setProblem(refusal(e)),
  });
  const submit = () => {
    setTried(true);
    if (unitMissing || Object.keys(checkGoal(draft, { needsOwner, weightLocked, was: goal })).length > 0) { setProblem({ message: t('perf.fix'), fields: {} }); return; }
    if (!changed) { setProblem({ message: t('perf.err.noChange'), fields: {} }); return; }
    setProblem(null);
    save.mutate();
  };
  const title = mode.kind === 'add' ? t('perf.goal.addTitle') : mode.kind === 'edit' ? t('perf.goal.editTitle') : t('perf.goal.versionTitle');
  const confirmLabel = mode.kind === 'version' ? t('perf.goal.versionSend') : mode.kind === 'edit' ? t('perf.save') : t('perf.goal.add');
  const needsStart = draft.direction === 'lower';
  return (
    <Dialog title={title} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('perf.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} onPress={submit}>{confirmLabel}</Button>
      </>}>
      {mode.kind === 'version' && <Banner tone="info" title={t('perf.goal.versionHelp')}>{null}</Banner>}
      {problem && <Banner tone="danger" title={problem.message}>{null}</Banner>}
      <div className="erp-perf-fields">
        {mode.kind === 'add' && !!mode.levels?.length && (
          <SelectField label={t('perf.goal.for')} isRequired value={level} onChange={(v) => setLevel(v as GoalLevel)} options={(['person', ...mode.levels] as const).map((l) => ({ id: l, label: t(`perf.level.${l}` as MessageKey) }))} />)}
        {mode.kind === 'add' && level === 'unit' && <UnitPicker companyId={mode.companyId ?? ''} label={t('perf.field.orgUnit')} value={unit} onChange={setUnit} error={tried && unitMissing ? t('perf.err.owner') : (problem?.fields.orgUnitId ?? null)} />}
        {needsOwner && (
          <div className="erp-perf-wide">
            <SelectField label={t('perf.field.employee')} isRequired value={draft.ownerEmploymentId || null} onChange={(v) => patch({ ownerEmploymentId: v })} error={say('owner')}
              options={(people.data ?? []).filter((p) => p.status !== 'excluded').map((p) => ({ id: p.employmentId, label: `${p.employeeNo ?? ''} ${p.name ?? ''}`.trim() }))} />
          </div>)}
        <SelectField label={t('perf.field.framework')} isRequired isDisabled={mode.kind === 'version'} value={draft.framework || null} onChange={(v) => patch({ framework: v as GoalDraft['framework'] })} error={say('framework')}
          options={FRAMEWORKS.map((f) => ({ id: f, label: t(`perf.framework.${f}` as MessageKey) }))} />
        <div className="erp-perf-wide"><TextField label={t('perf.field.title')} isRequired maxLength={200} value={draft.title} onChange={(v) => patch({ title: v })} error={say('title')} /></div>
        <div className="erp-perf-wide"><TextAreaField label={t('perf.field.description')} maxLength={2000} value={draft.description} onChange={(v) => patch({ description: v })} error={say('description')} /></div>
        <TextField label={t('perf.field.weight')} help={weightLocked ? t('perf.goal.weightLocked') : t('perf.field.weight.help')} isRequired isCode inputMode="numeric" isDisabled={weightLocked}
          value={draft.weight} onChange={(v) => patch({ weight: v })} error={say('weight')} />
        <SelectField label={t('perf.field.direction')} isRequired value={draft.direction || null} onChange={(v) => patch({ direction: v as GoalDraft['direction'] })} error={say('direction')}
          options={DIRECTIONS.map((d) => ({ id: d, label: t(`perf.direction.${d}` as MessageKey) }))} />
        {draft.direction && draft.direction !== 'none' && (
          <>
            <TextField label={t('perf.field.targetValue')} isRequired isCode inputMode="numeric" value={draft.targetValue} onChange={(v) => patch({ targetValue: v })} error={say('targetValue')} />
            <TextField label={t('perf.field.unit')} maxLength={40} value={draft.unit} onChange={(v) => patch({ unit: v })} error={say('unit')} />
            <TextField label={t('perf.field.start')} help={needsStart ? t('perf.field.start.lower') : t('perf.field.start.help')} isRequired={needsStart} isCode inputMode="numeric" value={draft.start} onChange={(v) => patch({ start: v })} error={say('start')} />
          </>)}
        <DateField label={t('perf.field.dueDate')} value={draft.dueDate ? parseDate(draft.dueDate) : null} onChange={(v) => patch({ dueDate: v ? v.toString() : '' })} error={say('dueDate')} />
        {draft.framework === 'scorecard' && <TextField label={t('perf.field.perspective')} maxLength={100} value={draft.perspective} onChange={(v) => patch({ perspective: v })} error={say('perspective')} />}
      </div>
    </Dialog>
  );
}
