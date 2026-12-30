// The fields of a job that the hire, change, transfer and rehire pages share (gap lines A2, B15, B141; FR-HRM-EMP-02, FR-HRM-POS-01): place of work, position, grade and the split of the cost.
// Each list is offered only to a role that reads it. A position is asked for, never forced; no place of work is guessed (R-3839).
import { X } from 'lucide-react';
import { Banner, Button, IconButton, SelectField, TextField } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { RecordPicker } from '../organization/org-record-picker';
import { useShell } from '../../shell/context';
import { emptyShare, type Share } from './employee-cost-model';
import { useCompanyOptions } from './employee-pickers';
import { PositionPicker } from './position-picker';
import { useGradeOptions, useLocationOptions } from './positions-parts';
import './employees-messages';

const NONE = '__none';

export function PlaceField({ companyId, value, onChange, error }: { companyId: string; value: string; onChange: (id: string) => void; error?: string | null }) {
  const { t } = useText();
  const { can } = useShell();
  const may = companyId !== '' && can('org.locations.read', companyId);
  const places = useLocationOptions(may ? companyId : null);
  if (!may) return null;
  return <RecordPicker emptyId={NONE} label={t('emp.field.workPlace')} help={t('emp.field.workPlace.help')} options={[{ id: NONE, label: t('emp.choice.notSet') }, ...places.options]} value={value || NONE}
    onChange={(id) => onChange(id === NONE ? '' : id)} error={error ?? null} />;
}

export function GradeField({ companyId, value, onChange, error }: { companyId: string; value: string; onChange: (id: string) => void; error?: string | null }) {
  const { t } = useText();
  const { can } = useShell();
  const may = companyId !== '' && can('hrm.grades.read', companyId);
  const grades = useGradeOptions(may ? companyId : null);
  if (!may) return null;
  return <RecordPicker emptyId={NONE} label={t('emp.field.grade')} options={[{ id: NONE, label: t('emp.choice.notSet') }, ...grades.options]} value={value || NONE}
    onChange={(id) => onChange(id === NONE ? '' : id)} error={error ?? null} />;
}

export function PositionField({ companyId, asOf, value, onChange }: { companyId: string; asOf: string; value: string; onChange: (id: string) => void }) {
  const { can } = useShell();
  if (companyId === '' || !can('hrm.positions.read', companyId)) return null;
  return <PositionPicker companyId={companyId} asOf={asOf || '2000-01-01'} value={value || null} onChange={(id) => onChange(id ?? '')} />;
}

/** The split of the cost. Empty means "leave it": a hire then puts everything on the department, and a change keeps the split (which follows the department unless one was named, R-2207). */
export function CostSplitFields({ companyId, shares, onChange, error, help }: { companyId: string; shares: Share[]; onChange: (next: Share[]) => void; error?: string | null; help: MessageKey }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const units = useCompanyOptions('units', companyId);
  if (companyId === '') return null;
  const set = (i: number, patch: Partial<Share>) => onChange(shares.map((s, j) => (j === i ? { ...s, ...patch } : s)));
  return (
    <fieldset className="erp-stack erp-emp-wide">
      <legend>{t('emp.cost.title')}</legend>
      <p className="erp-muted">{t(help)}</p>
      {error && <Banner tone="danger">{error}</Banner>}
      {shares.map((s, i) => (
        <div key={i} className="erp-row erp-wrap" role="group" aria-label={t('emp.cost.share', { n: formatInteger(i + 1, numbers) })}>
          <SelectField label={t('emp.cost.kind')} options={[{ id: 'department', label: t('emp.cost.department') }, { id: 'centre', label: t('emp.cost.centre') }]} value={s.kind} onChange={(kind) => set(i, { kind: kind as Share['kind'] })} />
          {s.kind === 'department'
            ? <RecordPicker label={t('emp.cost.department')} options={units.options} value={s.department} onChange={(department) => set(i, { department })} />
            : <TextField label={t('emp.cost.centre')} value={s.centre} onChange={(centre) => set(i, { centre })} maxLength={100} isCode />}
          <TextField label={t('emp.cost.percent')} value={s.percent} onChange={(percent) => set(i, { percent })} inputMode="numeric" maxLength={9} />
          <IconButton label={t('emp.cost.remove', { n: formatInteger(i + 1, numbers) })} icon={<X size={16} aria-hidden="true" />} onPress={() => onChange(shares.filter((_, j) => j !== i))} />
        </div>
      ))}
      <div><Button variant="secondary" onPress={() => onChange([...shares, emptyShare()])}>{t('emp.cost.add')}</Button></div>
    </fieldset>
  );
}
