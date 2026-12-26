// Number and date fields (slice S1.12a Build item 3; moved into their own module in S1.12c so that a screen that does not
// use them, such as the shell, does not load their date and number machinery).
import { useEffect } from 'react';
import { DateField as AriaDateField, DateInput, DateSegment, Input, NumberField as AriaNumberField, type DateFieldState, type DateValue } from 'react-aria-components';
import { FieldLabel, Messages, type FieldBase } from './Fields';

/** Whole numbers and counts. Money is never entered here: the money input keeps exact decimals (S1.12c, FR-UX-CMP-04). */
export function NumberField({ label, help, error, ...props }: FieldBase & { value?: number; onChange?: (value: number) => void; minValue?: number; maxValue?: number }) {
  return (
    <AriaNumberField {...props} className="erp-field" isInvalid={!!error} validationBehavior="aria" formatOptions={{ maximumFractionDigits: 0 }}>
      <FieldLabel label={label} isRequired={props.isRequired} />
      <Input className="erp-input" />
      <Messages help={help} error={error} />
    </AriaNumberField>
  );
}

/** A part of the day is still missing, its year has fewer than four digits, or it is no day (30 February) and the field still holds the last one. An empty field is not unfinished. */
function Unfinished({ state, tell }: { state: DateFieldState; tell: (unfinished: boolean) => void }) {
  const parts = state.segments.filter((s) => s.isEditable);
  const missing = parts.filter((s) => s.isPlaceholder).length;
  const unfinished = missing > 0 ? missing < parts.length : (state.value?.year ?? 0) < 1000 || parts.some((s) => s.value !== state.value?.[s.type as 'day' | 'month' | 'year']);
  // eslint-disable-next-line react-hooks/exhaustive-deps -- told only when the answer changes
  useEffect(() => tell(unfinished), [unfinished]);
  return null;
}

/**
 * A date typed by segments (day, month, year) in the person's language; Gregorian only in 1.0 (D-42). While a part is missing the field keeps its last whole value (or none)
 * and `onChange` says nothing: a screen that acts on the day asks `onUnfinished` and waits (review S1.81d L11).
 */
export function DateField({ label, help, error, onUnfinished, ...props }: FieldBase & { value?: DateValue | null; onChange?: (value: DateValue | null) => void; onUnfinished?: (unfinished: boolean) => void }) {
  return (
    <AriaDateField {...props} className="erp-field" isInvalid={!!error} validationBehavior="aria">
      {({ state }) => (<>
        <FieldLabel label={label} isRequired={props.isRequired} />
        <DateInput className="erp-date-input">{(segment) => <DateSegment segment={segment} className="erp-date-segment" />}</DateInput>
        <Messages help={help} error={error} />
        {onUnfinished && <Unfinished state={state} tell={onUnfinished} />}
      </>)}
    </AriaDateField>
  );
}
