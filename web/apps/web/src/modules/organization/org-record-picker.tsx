// Choosing a linked record (gap part G2, R-3256): the picker the pages use, and the editor the shared form takes for a field that names another record,
// which the form otherwise shows as read-only text that nobody could fill. It lives with the organisation pages, not in the design system, to keep the first load within its size allowance.
import { useCallback, useRef } from 'react';
import { ComboBoxField, SelectField, TextField, type Option } from '@erp/ui';
import type { FieldEditor, FieldEditorProps } from '@erp/engine';
import { useText } from '@erp/i18n';

type Base = Omit<Parameters<typeof SelectField>[0], 'options' | 'value' | 'onChange' | 'placeholder'>;

/** Above this many choices a list is searched by typing; up to it, it is a plain list. */
const RECORD_SEARCH_ABOVE = 20;

/**
 * The choice of one linked record from a whole list the page has read (gap part G2, FR-ADM-UXA-02): a plain list while it is short, a box that searches names and codes when it is long, so that
 * a company with hundreds of departments can still choose any of them. It takes the same properties as a select.
 */
export function RecordPicker(props: Base & { options: Option[]; value?: string | null; onChange?: (id: string) => void; placeholder?: string; emptyId?: string }) {
  const { placeholder, emptyId, ...field } = props;
  // A list that holds nothing yet cannot be opened (R-3791): when it arrives, a long one turns the plain list into the searching box, and a choice clicked in that moment was lost without a word.
  const nothingYet = !props.value || props.value === emptyId ? !props.options.some((o) => o.id !== emptyId) : false;
  const isDisabled = props.isDisabled || nothingYet;
  if (props.options.length <= RECORD_SEARCH_ABOVE) return <SelectField {...field} isDisabled={isDisabled} {...(placeholder ? { placeholder } : {})} />;
  return <SearchingPicker {...field} emptyId={emptyId} />;
}

/** `emptyId` names the option that means "nothing chosen" ("All", "Not set"): a searching box stays empty for it, so that what is typed is not added to its name; its name is shown in grey. */
function SearchingPicker({ options, value, onChange, emptyId, ...props }: Base & { options: Option[]; value?: string | null; onChange?: (id: string) => void; emptyId?: string | undefined }) {
  const nothing = options.find((o) => o.id === emptyId);
  const chosen = value === emptyId ? null : options.find((o) => o.id === value) ?? null;
  const all = useRef(options);
  all.current = options;
  // The list is read again when its records change, not merely because the page made a new array of them.
  const signature = options.map((o) => `${o.id}:${o.label}`).join('|');
  const search = useCallback(async (text: string): Promise<Option[]> => {
    const needle = text.trim().toLocaleLowerCase();
    // The box holds the chosen name until the person types something else: the list then starts from the top again.
    const list = needle === '' || needle === chosen?.label.toLocaleLowerCase() ? all.current : all.current.filter((o) => `${o.label} ${o.detail ?? ''}`.toLocaleLowerCase().includes(needle));
    return list.slice(0, 50);
    // eslint-disable-next-line react-hooks/exhaustive-deps -- a new list of records (not merely a new array of them) is searched again
  }, [signature, chosen?.label]);
  return <ComboBoxField {...props} {...(nothing ? { placeholder: nothing.label } : {})} search={search} value={chosen} onChange={(o) => { if (o) onChange?.(o.id); }} />;
}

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
