// Cascading a goal (slice S1.49a; FR-HRM-PRF-02, FR-XM-32): the sub-goals of an agreed or running goal, each for a person or a unit, whose weights must add up to exactly the parent's weight. The running
// sum is counted in integers scaled by 1,000,000 (never floating point); Save stays disabled until the sum is exact, and the server's answer is shown when it refuses. A cascade replaces the earlier sub-goals.
import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, SelectField, TextField, useToast, type Option } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { performanceApi, type Goal } from '../../api/performance';
import { useShell } from '../../shell/context';
import {
  DIRECTIONS, blankCascadeRow, cascadeBody, cascadeReady, cascadeRowOf, checkCascadeRow, percentToFraction, rowErrorsOf, unitsToPercent, weightSum, type CascadeRow,
} from './performance-model';
import { EmploymentPicker, UnitPicker } from './performance-pickers';
import { useFigure, usePercent, usePerfRefusal, type Refused } from './performance-parts';
import './performance.css';
import './performance-messages';

export function CascadeDialog({ parent, existing, onClose }: { parent: Goal; existing: Goal[]; onClose: () => void }) {
  const { t } = useText();
  const { me, activeCompany } = useShell();
  const toast = useToast();
  const refusal = usePerfRefusal();
  const percent = usePercent();
  const figure = useFigure();
  const queryClient = useQueryClient();
  const companyId = activeCompany?.id ?? me.defaultCompanyId ?? me.companies[0]?.id ?? '';
  const [list, setList] = useState<CascadeRow[]>(() => (existing.length > 0 ? existing.map(cascadeRowOf) : [blankCascadeRow(parent)]));
  const [tried, setTried] = useState(false);
  const [problem, setProblem] = useState<Refused | null>(null);
  const sum = weightSum(parent.weight, list.map((r) => percentToFraction(r.weight)));
  const ready = cascadeReady(parent, list);
  const patch = (key: string, change: Partial<CascadeRow>) => setList((rows) => rows.map((r) => (r.key === key ? { ...r, ...change } : r)));
  const save = useMutation({
    mutationFn: () => performanceApi.cascade(parent.id, cascadeBody(list)),
    onSuccess: async () => { toast.success(t('perf.cascade.saved')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'performance'] }); onClose(); },
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <Dialog title={t('perf.cascade.title', { goal: parent.title })} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('perf.cancel')}</Button>
        <Button variant="primary" isDisabled={!ready} isPending={save.isPending} onPress={() => { setTried(true); setProblem(null); save.mutate(); }}>{t('perf.cascade.save')}</Button>
      </>}>
      <p>{t('perf.cascade.help', { weight: percent(parent.weight) })}</p>
      <Banner tone="warning" title={t('perf.cascade.replaces')}>{existing.length > 0 ? t('perf.cascade.replaces.body', { count: figure(existing.length) }) : null}</Banner>
      {problem && <Banner tone="danger" title={problem.message}>{null}</Banner>}
      <div className="erp-stack">
        {list.map((r, i) => {
          const local = tried ? checkCascadeRow(r) : {};
          const server = rowErrorsOf(problem?.fields ?? {}, i);
          const say = (field: keyof typeof local, serverName: string): string | null => (local[field] ? t(local[field] as MessageKey) : (server[serverName] ?? null));
          const who: Option | null = r.ownerEmploymentId ? { id: r.ownerEmploymentId, label: r.ownerLabel || r.ownerEmploymentId } : null;
          return (
            <div key={r.key} className="erp-perf-cascade-row" role="group" aria-label={t('perf.cascade.row', { number: figure(i + 1) })}>
              <div className="erp-perf-fields">
                <SelectField label={t('perf.cascade.ownerKind')} value={r.kind} onChange={(v) => patch(r.key, { kind: v as CascadeRow['kind'], ownerEmploymentId: '', ownerLabel: '', orgUnitId: '' })}
                  options={[{ id: 'person', label: t('perf.cascade.person') }, { id: 'unit', label: t('perf.cascade.unit') }]} />
                {r.kind === 'person'
                  ? <EmploymentPicker companyId={companyId} label={t('perf.field.employee')} isRequired value={who} error={say('owner', 'ownerEmploymentId')}
                    onChange={(o) => patch(r.key, { ownerEmploymentId: o?.id ?? '', ownerLabel: o?.label ?? '' })} />
                  : <UnitPicker companyId={companyId} label={t('perf.field.orgUnit')} value={r.orgUnitId} onChange={(v) => patch(r.key, { orgUnitId: v })} error={say('owner', 'orgUnitId')} />}
                <div className="erp-perf-wide"><TextField label={t('perf.field.title')} isRequired maxLength={200} value={r.title} onChange={(v) => patch(r.key, { title: v })} error={say('title', 'title')} /></div>
                <TextField label={t('perf.field.weight')} isRequired isCode inputMode="numeric" value={r.weight} onChange={(v) => patch(r.key, { weight: v })} error={say('weight', 'weight')} />
                <SelectField label={t('perf.field.direction')} isRequired value={r.direction || null} onChange={(v) => patch(r.key, { direction: v as CascadeRow['direction'] })} error={say('direction', 'direction')}
                  options={DIRECTIONS.map((d) => ({ id: d, label: t(`perf.direction.${d}` as MessageKey) }))} />
                {r.direction && r.direction !== 'none' && <TextField label={t('perf.field.targetValue')} isRequired isCode inputMode="numeric" value={r.targetValue} onChange={(v) => patch(r.key, { targetValue: v })} error={say('targetValue', 'target')} />}
                {r.direction && r.direction !== 'none' && <TextField label={t('perf.field.unit')} maxLength={40} value={r.unit} onChange={(v) => patch(r.key, { unit: v })} />}
              </div>
              <div><Button variant="quiet" aria-label={t('perf.cascade.removeRow', { number: figure(i + 1) })} onPress={() => setList((rows) => rows.filter((x) => x.key !== r.key))}>{t('perf.cascade.remove')}</Button></div>
            </div>);
        })}
      </div>
      <div className="erp-row erp-wrap">
        <Button variant="secondary" onPress={() => setList((rows) => [...rows, blankCascadeRow(parent)])}>{t('perf.cascade.add')}</Button>
        <p className="erp-perf-sum" role="status" data-exact={sum.exact ? 'true' : 'false'}>
          {t('perf.cascade.sum', { sum: figure(Number(unitsToPercent(sum.sum))), parent: figure(Number(unitsToPercent(sum.parent))) })} {sum.exact ? t('perf.cascade.exact') : t('perf.cascade.notExact')}
        </p>
      </div>
    </Dialog>
  );
}
