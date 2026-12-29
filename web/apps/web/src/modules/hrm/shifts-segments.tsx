// The parts of a shift's day (FR-HRM-ATT-06): stretches of work and breaks, each from a time to a time. A split shift needs at least two stretches of work.
// The server checks that the parts lie inside the shift, in order and without overlap, and says so under the field.
import type { FieldEditorProps } from '@erp/engine';
import { useText } from '@erp/i18n';
import { Button, SelectField, TextField } from '@erp/ui';

interface Part { start: string; end: string; kind: string }

const parts = (value: unknown): Part[] => (Array.isArray(value) ? value.map((p: Partial<Part>) => ({ start: p.start ?? '', end: p.end ?? '', kind: p.kind ?? 'work' })) : []);

export function ShiftSegmentsEditor({ label, value, onChange, readOnly, error, values }: FieldEditorProps) {
  const { t } = useText();
  const list = parts(value);
  const set = (index: number, part: Partial<Part>) => onChange(list.map((p, i) => (i === index ? { ...p, ...part } : p)));
  return (
    <fieldset className="erp-stack">
      <legend>{label}</legend>
      <p className="erp-muted erp-small">{t(values.shiftType === 'split' ? 'ros.shifts.parts.split' : 'ros.shifts.parts.help')}</p>
      {list.map((p, i) => (
        <div className="erp-row erp-wrap" key={i}>
          <TextField label={t('ros.shifts.parts.from', { n: i + 1 })} value={p.start} onChange={(v) => set(i, { start: v })} isReadOnly={readOnly} isCode maxLength={5} />
          <TextField label={t('ros.shifts.parts.to', { n: i + 1 })} value={p.end} onChange={(v) => set(i, { end: v })} isReadOnly={readOnly} isCode maxLength={5} />
          <SelectField label={t('ros.shifts.parts.kind', { n: i + 1 })} options={['work', 'break'].map((k) => ({ id: k, label: t(k === 'work' ? 'ros.shifts.parts.work' : 'ros.shifts.parts.break') }))}
            value={p.kind} onChange={(v) => set(i, { kind: v })} isDisabled={readOnly} />
          {!readOnly && <Button variant="quiet" onPress={() => onChange(list.filter((_, at) => at !== i))}>{t('ros.shifts.parts.remove', { n: i + 1 })}</Button>}
        </div>
      ))}
      {!readOnly && <div className="erp-row"><Button variant="secondary" onPress={() => onChange([...list, { start: '', end: '', kind: 'work' }])}>{t('ros.shifts.parts.add')}</Button></div>}
      {error && <p role="alert" className="erp-field-error">{error}</p>}
    </fieldset>
  );
}
