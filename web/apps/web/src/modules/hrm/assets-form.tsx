// The fields of an asset (slice S1.89 part b; FR-HRM-AST-01), for registering and changing it. The serial number and the value are asked for only from a person the server takes them from.
import { TextField } from '@erp/ui';
import { useText } from '@erp/i18n';
import type { AssetBody, AssetRow } from '../../api/assets';
import { ConditionField, DayField } from './assets-parts';

export interface AssetDraft { description: string; serial: string; condition: string; value: string; acquiredOn: string; valid: boolean }
export const emptyAsset: AssetDraft = { description: '', serial: '', condition: 'new', value: '', acquiredOn: '', valid: true };
const VALUE = /^\d{1,12}(\.\d{1,4})?$/;

export const draftOf = (a: AssetRow): AssetDraft => ({
  description: a.description ?? '', serial: a.serial ?? '', condition: a.condition, value: a.recoveryValue?.replace(/\.?0+$/, '') ?? '', acquiredOn: a.acquiredOn ?? '', valid: true,
});

/** What is sent: for a change only what is different, so a value nobody touched is not written again. */
export function bodyOf(d: AssetDraft, before: AssetDraft = { ...emptyAsset, condition: '' }): AssetBody {
  const body: AssetBody = {};
  if (d.description !== before.description) body.description = d.description.trim();
  if (d.serial !== before.serial) body.serial = d.serial.trim();
  if (d.condition !== before.condition) body.condition = d.condition;
  if (d.value !== before.value && d.value) body.recoveryValue = d.value;
  if (d.acquiredOn !== before.acquiredOn && d.acquiredOn) body.acquiredOn = d.acquiredOn;
  return body;
}

/** The server changes the value and the day of purchase but cannot empty them (R-2814). */
const emptied = (d: AssetDraft, before: AssetDraft | undefined, field: 'value' | 'acquiredOn') => !!before?.[field] && !d[field];

export function AssetFields({ draft, before, onChange, restricted }: { draft: AssetDraft; before?: AssetDraft; onChange: (d: AssetDraft) => void; restricted: boolean }) {
  const { t } = useText();
  const set = (change: Partial<AssetDraft>) => { const next = { ...draft, ...change }; onChange({ ...next, valid: (next.value === '' || VALUE.test(next.value)) && !emptied(next, before, 'value') && !emptied(next, before, 'acquiredOn') }); };
  return (
    <>
      <TextField label={t('ast.what')} help={t('ast.what.help')} maxLength={500} value={draft.description} onChange={(description) => set({ description })} />
      <ConditionField label={t('ast.condition')} value={draft.condition} onChange={(condition) => set({ condition })} />
      <DayField label={t('ast.acquired')} value={draft.acquiredOn} onChange={(acquiredOn) => set({ acquiredOn })} error={emptied(draft, before, 'acquiredOn') ? t('ast.keep') : null} />
      {restricted && <TextField label={t('ast.serial')} isCode maxLength={120} value={draft.serial} onChange={(serial) => set({ serial })} />}
      {restricted && <TextField label={t('ast.value')} help={t('ast.value.help')} inputMode="text" value={draft.value} onChange={(v) => set({ value: v.trim() })} error={emptied(draft, before, 'value') ? t('ast.keep') : draft.value === '' || VALUE.test(draft.value) ? null : t('ast.value.invalid')} />}
    </>
  );
}
