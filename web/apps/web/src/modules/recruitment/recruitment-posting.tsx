// A new job posting from a template, its text, the company's own fields and its screening questions (G15, CR-245, B49, B121, B125; FR-HRM-REC-02): everything is chosen by name; no code and no HTML is typed.
import { useMemo, useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { CustomSection, customBody, customDefaults, customProblems, EngineProvider, useCustomFields, type CustomFormField } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, SelectField, Skeleton, TextAreaField, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { sendText } from '../../api/client';
import { recruitmentApi, type Posting, type QuestionIn, type Requisition } from '../../api/recruitment';
import { nameOf } from '../hr/employee-pickers';
import { decimalText } from '../payroll/salary-model';
import { useChoices, useRefusal } from './recruitment-request';
import { textToHtml } from './recruitment-text';
import { RichTextView } from './rich-text';
import './recruitment-messages';

/** How the company's own fields are read (the engine's own way in). */
export const engine = { send: sendText };

/** A text with signs for headings, lists and emphasis, and a look at the result. */
export function AdvertText({ label, value, onChange, isDisabled }: { label: string; value: string; onChange: (v: string) => void; isDisabled?: boolean }) {
  const { t } = useText();
  const [look, setLook] = useState(false);
  return (
    <div className="erp-stack erp-recruit-text">
      <TextAreaField label={label} help={t('rec.text.help')} value={value} isDisabled={isDisabled ?? false} onChange={onChange} maxLength={18000} />
      <div><Button variant="quiet" aria-expanded={look} aria-label={t(look ? 'rec.text.hideNamed' : 'rec.text.lookNamed', { name: label })} onPress={() => setLook(!look)}>{t(look ? 'rec.text.hide' : 'rec.text.look')}</Button></div>
      {look && <section aria-label={t('rec.text.preview', { name: label })}><RichTextView className="erp-careers-description erp-careers-notice" html={textToHtml(value)} /></section>}
    </div>
  );
}

/** The company's own fields of a posting; none are shown when none are set up. */
export function OwnFields({ fields, stored, values, problems, editable, onChange }: { fields: readonly CustomFormField[]; stored: Record<string, unknown>; values: Record<string, unknown>; problems: Record<string, string>; editable: boolean; onChange: (v: Record<string, unknown>) => void }) {
  return fields.length === 0 ? null : <CustomSection fields={fields} stored={stored} values={values} problems={problems} editable={editable} onChange={(k, x) => onChange({ ...values, [k]: x })} />;
}

interface NewPostingProps { requisition: Requisition; onClose: () => void; onCreated: (p: Posting) => void }

export function NewPosting(props: NewPostingProps) {
  return <EngineProvider api={engine}><NewPostingForm {...props} /></EngineProvider>;
}

function NewPostingForm({ requisition, onClose, onCreated }: NewPostingProps) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const refusal = useRefusal();
  const toast = useToast();
  const client = useQueryClient();
  const choices = useChoices();
  const fields = useCustomFields('hrm.job_postings', requisition.companyId, true);
  const [title, setTitle] = useState(requisition.jobTitle);
  const [language, setLanguage] = useState('en');
  const [template, setTemplate] = useState<string | null>(null);
  const [own, setOwn] = useState<Record<string, unknown> | null>(null);
  const [problems, setProblems] = useState<Record<string, string>>({});
  const offered = (choices.data?.templates.posting ?? []).filter((x) => x.languages.includes(language));
  const picked = offered.find((x) => x.code === template) ?? offered.find((x) => x.code === 'standard') ?? offered[0];
  const values = own ?? customDefaults(fields.data ?? []);
  const create = useMutation({
    mutationFn: () => recruitmentApi.createPosting({ requisitionId: requisition.id, templateCode: picked?.code ?? '', language, title, ...((fields.data ?? []).length > 0 ? { custom: customBody(fields.data ?? [], values) } : {}) }),
    onSuccess: async (p) => { toast.success(t('rec.post.made')); await client.invalidateQueries({ queryKey: ['hrm', 'recruitment'] }); onCreated(p); },
  });
  const go = () => { const found = customProblems(fields.data ?? [], values); setProblems(found); if (Object.keys(found).length === 0) create.mutate(); };
  return (
    <Dialog title={t('rec.post.new')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} drawer
      actions={() => <Button variant="primary" isPending={create.isPending} isDisabled={!picked || !title.trim() || fields.isPending} onPress={go}>{t('rec.post.make')}</Button>}>
      {choices.isPending ? <Skeleton lines={3} /> : (
        <div className="erp-stack">
          <TextField label={t('rec.post.title')} isRequired value={title} onChange={setTitle} maxLength={200} />
          <SelectField label={t('rec.post.language')} options={[{ id: 'en', label: t('language.en') }, { id: 'ur', label: t('language.ur') }]} value={language} onChange={setLanguage} />
          {offered.length > 0 ? <SelectField label={t('rec.post.template')} help={t('rec.post.templateHelp')} options={offered.map((x) => ({ id: x.code, label: nameOf(x.name, locale, x.code) }))} value={picked?.code ?? null} onChange={setTemplate} />
            : <Banner tone="warning">{choices.isError ? refusal(choices.error) : t('rec.post.noTemplate')}</Banner>}
          <OwnFields fields={fields.data ?? []} stored={{}} values={values} problems={problems} editable onChange={setOwn} />
          {create.isError && <Banner tone="danger">{refusal(create.error)}</Banner>}
        </div>
      )}
    </Dialog>
  );
}

// ------------------------------------------------------------------ screening questions

interface OptionDraft { code: string; label: Record<string, string> }
export interface QuestionDraft { kind: string; required: boolean; en: string; ur: string; options: OptionDraft[]; flag: string }

const NOTHING = '__none';

export const toDraft = (p: Posting): QuestionDraft[] => p.questions.map((q) => ({
  kind: q.kind, required: q.required, en: q.text.en ?? '', ur: q.text.ur ?? '', options: (q.options ?? []).map((o) => ({ code: o.code, label: o.label })),
  flag: q.knockout ? (q.kind === 'yes_no' ? (q.knockout.value === false ? 'no' : 'yes') : String(q.knockout.value ?? '')) : '',
}));

/** Whether a question can be saved: it has a text, two named choices where it asks for one, and a number that is one. */
export const isWhole = (d: QuestionDraft): boolean => d.en.trim() !== '' && (d.kind !== 'choice' || (d.options.length >= 2 && d.options.every((o) => (o.label.en ?? '').trim() !== ''))) && (d.kind !== 'number' || d.flag.trim() === '' || decimalText(d.flag) !== null);

export const toQuestion = (d: QuestionDraft): QuestionIn => {
  const flag = d.flag.trim();
  const knockout = flag === '' ? null
    : d.kind === 'yes_no' ? { op: 'eq', value: flag === 'yes' }
    : d.kind === 'number' ? { op: 'lt', value: Number(decimalText(flag)) }
    : d.kind === 'choice' ? { op: 'eq', value: flag } : null;
  return { kind: d.kind, required: d.required, text: d.ur ? { en: d.en, ur: d.ur } : { en: d.en }, ...(d.kind === 'choice' ? { options: d.options } : {}), knockout };
};

/** A code nobody sees for a new choice: the first free one, so a choice that stays keeps the code its answers carry. */
const freeCode = (options: readonly OptionDraft[]) => { let n = options.length + 1; while (options.some((o) => o.code === `choice_${n}`)) n++; return `choice_${n}`; };

export function Questions({ questions: qs, isDisabled, onChange }: { questions: QuestionDraft[]; isDisabled: boolean; onChange: (qs: QuestionDraft[]) => void }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const kinds = useMemo(() => (['text', 'choice', 'number', 'yes_no', 'file'] as const).map((k) => ({ id: k, label: t(`rec.q.kind.${k}`) })), [t]);
  const patch = (i: number, p: Partial<QuestionDraft>) => onChange(qs.map((x, j) => (j === i ? { ...x, ...p } : x)));
  return (
    <>
      {qs.map((q, i) => {
        const option = (n: number, p: Record<string, string>) => patch(i, { options: q.options.map((o, m) => (m === n ? { ...o, label: { ...o.label, ...p } } : o)) });
        return (
          <fieldset key={i} className="erp-careers-notice erp-stack">
            <legend>{t('rec.q.number', { n: i + 1 })}</legend>
            <SelectField label={t('rec.q.kind')} isDisabled={isDisabled} value={q.kind} onChange={(v) => patch(i, { kind: v, flag: '', options: v === 'choice' && q.options.length === 0 ? [{ code: 'choice_1', label: { en: '' } }, { code: 'choice_2', label: { en: '' } }] : q.options })} options={kinds} />
            <TextField label={t('rec.q.textEn')} isDisabled={isDisabled} value={q.en} onChange={(v) => patch(i, { en: v })} maxLength={500} />
            <TextField label={t('rec.q.textUr')} isDisabled={isDisabled} value={q.ur} onChange={(v) => patch(i, { ur: v })} maxLength={500} />
            {q.kind === 'choice' && (
              <fieldset className="erp-stack">
                <legend>{t('rec.q.options')}</legend>
                {q.options.map((o, n) => (
                  <div key={o.code} className="erp-careers-actions">
                    <TextField label={t('rec.q.optionEn', { n: n + 1 })} isDisabled={isDisabled} value={o.label.en ?? ''} onChange={(v) => option(n, { en: v })} maxLength={200} />
                    <TextField label={t('rec.q.optionUr', { n: n + 1 })} isDisabled={isDisabled} value={o.label.ur ?? ''} onChange={(v) => option(n, { ur: v })} maxLength={200} />
                    {!isDisabled && q.options.length > 2 && <Button variant="quiet" aria-label={t('rec.q.optionRemoveNamed', { n: n + 1 })} onPress={() => patch(i, { options: q.options.filter((_, m) => m !== n), flag: q.flag === o.code ? '' : q.flag })}>{t('rec.q.optionRemove')}</Button>}
                  </div>
                ))}
                {!isDisabled && <div><Button variant="quiet" onPress={() => patch(i, { options: [...q.options, { code: freeCode(q.options), label: { en: '' } }] })}>{t('rec.q.optionAdd')}</Button></div>}
              </fieldset>
            )}
            <CheckboxField label={t('rec.q.required')} isDisabled={isDisabled} isSelected={q.required} onChange={(v) => patch(i, { required: v })} />
            {q.kind === 'number' && <TextField label={t('rec.q.flagNumber')} inputMode="numeric" isDisabled={isDisabled} value={q.flag} onChange={(v) => patch(i, { flag: v })} error={q.flag.trim() && decimalText(q.flag) === null ? t('car.err.number') : null} />}
            {(q.kind === 'yes_no' || q.kind === 'choice') && (
              <SelectField label={t(q.kind === 'yes_no' ? 'rec.q.flagYesNo' : 'rec.q.flagChoice')} isDisabled={isDisabled} value={q.flag || NOTHING} onChange={(v) => patch(i, { flag: v === NOTHING ? '' : v })}
                options={[{ id: NOTHING, label: t('rec.q.flagNone') }, ...(q.kind === 'yes_no' ? [{ id: 'yes', label: t('car.yes') }, { id: 'no', label: t('car.no') }]
                  : q.options.filter((o) => (o.label.en ?? '').trim()).map((o) => ({ id: o.code, label: nameOf(o.label, locale, o.label.en ?? '') })))]} />
            )}
            {!isDisabled && <div><Button variant="quiet" onPress={() => onChange(qs.filter((_, j) => j !== i))}>{t('rec.q.remove')}</Button></div>}
          </fieldset>
        );
      })}
    </>
  );
}
