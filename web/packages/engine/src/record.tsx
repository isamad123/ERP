// The editor of a field that names another record (gap part G2, R-3256): the form used to show every such field, except the company, as read-only text that nobody could fill.
import { RecordPicker, TextField, type Option } from '@erp/ui';
import { useText } from '@erp/i18n';
import type { FieldEditor, FieldEditorProps } from './FormPage';

export interface RecordChoices {
  options: Option[];
  isPending?: boolean;
  /** The list could not be read: the field says so instead of offering an empty list as if it were whole. */
  failed?: boolean;
}

/** `useChoices` reads the records of the form's values (the company chosen, for one). It is a hook: the same one on every render. */
export function recordEditor(useChoices: (values: FieldEditorProps['values']) => RecordChoices): FieldEditor {
  function Editor({ label, value, onChange, readOnly, error, help, required, values }: FieldEditorProps) {
    const { t } = useText();
    const { options, isPending, failed } = useChoices(values);
    const id = typeof value === 'string' ? value : '';
    if (readOnly) return <TextField label={label} isReadOnly value={id === '' ? t('engine.value.none') : options.find((o) => o.id === id)?.label ?? (isPending ? '…' : t('engine.value.hidden'))} />;
    const none: Option[] = required ? [] : [{ id: NONE, label: t('engine.value.none') }];
    return (
      <RecordPicker emptyId={NONE} label={label} isRequired={required} options={[...none, ...options]} value={id === '' ? (required ? null : NONE) : id} isDisabled={isPending} error={failed ? t('engine.list.loadError') : error}
        {...(help ? { help } : {})} onChange={(next) => onChange(next === NONE ? null : next)} />
    );
  }
  return (props) => <Editor {...props} />;
}

const NONE = '__none';
