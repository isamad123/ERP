// The form as a person fills it in (slice S1.48b Build item 5; FR-HRM-PRF-03, FR-HRM-ONB-12, GHR-02): the blocks of one role's view of a version, in order, with the answers as typed values.
// The same component shows a designer's preview (read only) and a response. The view holds only the sections the reader's role may see, so nothing here hides anything: what the server did
// not send is not on the screen. Field errors are the server's keys by block id.
import { CheckboxField, SelectField, TextAreaField, TextField } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import type { Answers, AnswerValue, FormBlock, FormView } from '../../api/forms';
import { competency, labelIn } from './forms-model';
import './forms-messages';

export interface FillProps {
  view: FormView;
  answers: Answers;
  onChange?: (id: string, value: AnswerValue) => void;
  readOnly?: boolean;
  /** The questions open to the reader although the rest is read only (HR's own part of a probation review, G30). */
  open?: readonly string[];
  errors?: Readonly<Record<string, readonly string[]>>;
}

export function FormFill({ view, answers, onChange, readOnly = false, open = [], errors = {} }: FillProps) {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const set = (id: string) => (value: AnswerValue) => onChange?.(id, value);
  const err = (id: string) => errors[id]?.map((k) => server(k) ?? k).join(' ') ?? null;
  const scaleOptions = (b: FormBlock) => {
    const s = view.scales.find((x) => x.code === b.scale);
    if (!s) return [];
    return Array.from({ length: s.max - s.min + 1 }, (_, i) => ({ id: String(s.min + i), label: `${s.min + i}` }));
  };
  const shut = (b: FormBlock) => readOnly && !open.includes(b.id);
  const common = (b: FormBlock) => ({ label: labelIn(b.label, lang), isRequired: b.mandatory === true, isDisabled: shut(b), help: labelIn(b.help, lang) || undefined, error: err(b.id) });
  return (
    <div className="erp-form-fill">
      {view.blocks.map((b) => {
        const value = answers[b.id];
        switch (b.kind) {
          case 'section':
            return <h2 key={b.id} className="erp-form-section">{labelIn(b.label, lang)}</h2>;
          case 'text':
            return <TextField key={b.id} {...common(b)} value={typeof value === 'string' ? value : ''} onChange={(v) => set(b.id)(v)} maxLength={500} />;
          case 'long_text':
            return <TextAreaField key={b.id} {...common(b)} value={typeof value === 'string' ? value : ''} onChange={(v) => set(b.id)(v)} maxLength={8000} />;
          case 'number':
            return (
              <TextField key={b.id} {...common(b)} isCode inputMode="numeric" value={value === undefined || value === null ? '' : String(value)}
                onChange={(v) => set(b.id)(v.trim() === '' ? null : Number.isNaN(Number(v)) ? v : Number(v))} />
            );
          case 'yes_no':
            return (
              <SelectField key={b.id} {...common(b)} options={[{ id: 'yes', label: t('form.yes') }, { id: 'no', label: t('form.no') }]}
                value={value === true ? 'yes' : value === false ? 'no' : null} onChange={(id) => set(b.id)(id === 'yes')} />
            );
          case 'choice':
            return (
              <SelectField key={b.id} {...common(b)} options={(b.options ?? []).map((o) => ({ id: o.code, label: labelIn(o.label, lang) || o.code }))}
                value={typeof value === 'string' ? value : null} onChange={(id) => set(b.id)(id)} />
            );
          case 'multi_choice': {
            const picked = Array.isArray(value) ? value : [];
            return (
              <fieldset key={b.id} className="erp-form-group" aria-label={labelIn(b.label, lang)}>
                <legend>{labelIn(b.label, lang)}{b.mandatory ? ' *' : ''}</legend>
                {(b.options ?? []).map((o) => (
                  <CheckboxField key={o.code} label={labelIn(o.label, lang) || o.code} isDisabled={shut(b)} isSelected={picked.includes(o.code)}
                    onChange={(on) => set(b.id)(on ? [...picked, o.code] : picked.filter((c) => c !== o.code))} />
                ))}
                {err(b.id) && <p className="erp-field-error" role="alert">{err(b.id)}</p>}
              </fieldset>
            );
          }
          case 'rating':
            return (
              <SelectField key={b.id} {...common(b)} options={scaleOptions(b)} value={typeof value === 'number' ? String(value) : null} onChange={(id) => set(b.id)(Number(id))} />
            );
          case 'competency': {
            const c = competency(value);
            return (
              <div key={b.id} className="erp-form-competency">
                <SelectField {...common(b)} options={scaleOptions(b)} value={c.rating === null ? null : String(c.rating)} onChange={(id) => set(b.id)({ rating: Number(id), comment: c.comment })} />
                <TextAreaField label={t('form.comment', { name: labelIn(b.label, lang) })} isDisabled={shut(b)} value={c.comment} maxLength={8000}
                  onChange={(text) => set(b.id)({ rating: c.rating, comment: text })} />
              </div>
            );
          }
          default:
            return null;
        }
      })}
    </div>
  );
}

