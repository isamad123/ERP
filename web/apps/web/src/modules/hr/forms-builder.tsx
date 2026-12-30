// The form builder (slice S1.48b Build item 5; FR-HRM-PRF-03): the versions of one form and, for the draft, a list of blocks to add, order, change and remove (no drag canvas), the rating
// scales the form names, a preview as each role sees it, saving, publishing and starting the next version. A published version is read only; changing it starts a new draft. The server checks
// the whole schema again and answers with a message key per block, shown beside it.
import { useEffect, useState } from 'react';
import { useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, EmptyState, ErrorPanel, NumberField, PageHeader, SelectField, Skeleton, StatusChip, TextField, useToast, type Status } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { formsApi, type BlockKind, type FormBlock, type FormSchema, type FormVersionRow, type Role } from '../../api/forms';
import { ApiProblem } from '../../api/client';
import { useShell } from '../../shell/context';
import { FormFill } from './forms-fill';
import { KINDS, clean, labelIn, move, newBlock } from './forms-model';
import './forms-messages';
import './forms.css';

export const FORMS_PATH = '/people/forms';
const ROLES: Role[] = ['employee', 'manager', 'hr'];
const VERSION_CHIP: Record<string, Status> = { draft: 'pending', active: 'approved', retired: 'inactive' };

export default function FormBuilder() {
  const { id = '' } = useParams();
  const { t, server } = useText();
  const { can, writable } = useShell();
  const navigate = useNavigate();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const allowed = can('hrm.form_definitions.design');
  const detail = useQuery({ queryKey: ['hrm', 'forms', id], queryFn: ({ signal }) => formsApi.detail(id, signal), enabled: allowed && id !== '' });
  const [versionId, setVersionId] = useState<string | null>(null);
  const [draft, setDraft] = useState<FormSchema | null>(null);
  const [previewRole, setPreviewRole] = useState<Role | null>(null);
  const versions = detail.data?.versions ?? [];
  const current: FormVersionRow | undefined = versions.find((v) => v.id === versionId) ?? versions.at(-1);
  useDocumentTitle(detail.data ? labelIn(detail.data.nameI18n, lang) || detail.data.code : t('form.builder.title'));
  useEffect(() => {
    if (current) setDraft(structuredClone(current.schema));
  }, [current?.id, current?.rowVersion]); // eslint-disable-line react-hooks/exhaustive-deps
  const refresh = () => queryClient.invalidateQueries({ queryKey: ['hrm', 'forms'] });
  const refusal = (error: unknown) => (error instanceof ApiProblem ? server(error.key) ?? t('form.error.generic') : t('form.error.generic'));
  const save = useMutation({
    mutationFn: () => { if (!current || !draft) throw new Error('no draft'); return formsApi.saveSchema(current.id, clean(draft), current.rowVersion); },
    onSuccess: () => { toast.success(t('form.saved')); void refresh(); },
  });
  const publish = useMutation({
    mutationFn: async () => { if (!current || !draft) throw new Error('no draft'); await formsApi.saveSchema(current.id, clean(draft), current.rowVersion); return formsApi.publish(current.id); },
    onSuccess: (done) => { toast.success(t('form.published', { version: done.version })); void refresh(); },
  });
  const next = useMutation({
    mutationFn: () => formsApi.newVersion(id),
    onSuccess: (made) => { toast.success(t('form.newVersion.started', { version: made.version })); setVersionId(made.id); void refresh(); },
  });
  const retire = useMutation({ mutationFn: () => formsApi.retire(id), onSuccess: () => { toast.success(t('form.retired')); void refresh(); } });
  const preview = useQuery({
    queryKey: ['hrm', 'forms', 'preview', current?.id, previewRole], enabled: allowed && !!current && previewRole !== null,
    queryFn: ({ signal }) => (current && previewRole ? formsApi.preview(current.id, [previewRole], signal) : Promise.reject(new Error('no version'))),
  });
  if (!allowed) return <div className="erp-page"><PageHeader title={t('form.builder.title')} /><EmptyState title={t('form.denied')} /></div>;
  if (detail.isPending) return <div className="erp-page"><Skeleton /></div>;
  if (detail.isError) return <div className="erp-page"><ErrorPanel message={t('form.error.load')} /></div>;
  const form = detail.data;
  const editable = current?.status === 'draft' && writable && draft !== null;
  const problem = save.error ?? publish.error ?? next.error ?? retire.error;
  const fields = problem instanceof ApiProblem ? problem.fieldErrors : {};
  const named = problem instanceof ApiProblem && Array.isArray(problem.extensions.policies) ? problem.extensions.policies as string[] : []; // the policies that name a form in use (R-3708)
  const update = (index: number, patch: Partial<FormBlock>) => setDraft((d) => (d ? { ...d, blocks: d.blocks.map((b, i) => (i === index ? { ...b, ...patch } : b)) } : d));
  const addBlock = (kind: BlockKind) => setDraft((d) => (d ? { ...d, blocks: [...d.blocks, newBlock(d.blocks, kind, d.scales[0]?.code)] } : d));
  return (
    <div className="erp-page">
      <PageHeader title={labelIn(form.nameI18n, lang) || form.code} description={t('form.builder.intro')}
        actions={<Button variant="secondary" onPress={() => { void navigate(FORMS_PATH); }}>{t('form.back')}</Button>} />
      <section aria-label={t('form.versions')} className="erp-row">
        {versions.map((v) => (
          <Button key={v.id} variant={v.id === current?.id ? 'primary' : 'secondary'} onPress={() => setVersionId(v.id)}>
            {t('form.version', { version: v.version })} <StatusChip status={VERSION_CHIP[v.status] ?? 'inactive'} label={t(`form.status.${v.status}` as MessageKey)} />
          </Button>
        ))}
        {writable && form.isActive && !versions.some((v) => v.status === 'draft') && <Button variant="secondary" isPending={next.isPending} onPress={() => next.mutate()}>{t('form.newVersion')}</Button>}
        {writable && form.isActive && <Button variant="secondary" isPending={retire.isPending} onPress={() => retire.mutate()}>{t('form.retire')}</Button>}
      </section>
      {!form.isActive && <Banner tone="info">{t('form.isRetired')}</Banner>}
      {problem && <Banner tone="danger">{refusal(problem)}{named.length > 0 && <> <bdi>{named.join(', ')}</bdi></>}</Banner>}
      {current && current.status !== 'draft' && <Banner tone="info">{t('form.readOnly')}</Banner>}
      {draft && (
        <>
          <ScalesEditor schema={draft} onChange={setDraft} editable={editable} />
          <section aria-label={t('form.blocks')} className="erp-stack">
            <h2>{t('form.blocks')}</h2>
            {draft.blocks.length === 0 && <EmptyState title={t('form.blocks.empty')} />}
            {draft.blocks.map((b, i) => (
              <BlockEditor key={b.id} block={b} index={i} count={draft.blocks.length} schema={draft} editable={editable} errors={fields[`blocks.${b.id}`]}
                onChange={(patch) => update(i, patch)} onMove={(to) => setDraft({ ...draft, blocks: move(draft.blocks, i, to) })}
                onRemove={() => setDraft({ ...draft, blocks: draft.blocks.filter((_, j) => j !== i) })} />
            ))}
            {editable && (
              <div className="erp-row">
                <SelectField label={t('form.block.add')} options={KINDS.map((k) => ({ id: k, label: t(`form.kind.${k}` as MessageKey) }))} value={null} onChange={(k) => addBlock(k as BlockKind)} />
              </div>
            )}
          </section>
          {editable && (
            <div className="erp-row">
              <Button variant="secondary" isPending={save.isPending} onPress={() => save.mutate()}>{t('form.save')}</Button>
              <Button variant="primary" isPending={publish.isPending} isDisabled={draft.blocks.length === 0} onPress={() => publish.mutate()}>{t('form.publish')}</Button>
            </div>
          )}
        </>
      )}
      <section aria-label={t('form.preview')} className="erp-stack">
        <h2>{t('form.preview')}</h2>
        <div className="erp-row" role="group" aria-label={t('form.preview.as')}>
          {ROLES.map((r) => <Button key={r} variant={previewRole === r ? 'primary' : 'secondary'} onPress={() => setPreviewRole(r)}>{t(`form.role.${r}` as MessageKey)}</Button>)}
        </div>
        {previewRole === null && <p className="erp-muted">{t('form.preview.choose')}</p>}
        {preview.isError && <Banner tone="danger">{refusal(preview.error)}</Banner>}
        {preview.data && (preview.data.blocks.length === 0 ? <p className="erp-muted">{t('form.preview.empty')}</p> : <FormFill view={preview.data} answers={{}} readOnly />)}
      </section>
    </div>
  );
}

function ScalesEditor({ schema, onChange, editable }: { schema: FormSchema; onChange: (s: FormSchema) => void; editable: boolean }) {
  const { t } = useText();
  const setScale = (i: number, patch: Partial<FormSchema['scales'][number]>) => onChange({ ...schema, scales: schema.scales.map((s, j) => (j === i ? { ...s, ...patch } : s)) });
  return (
    <section aria-label={t('form.scales')} className="erp-stack">
      <h2>{t('form.scales')}</h2>
      <p className="erp-muted">{t('form.scales.help')}</p>
      {schema.scales.map((s, i) => (
        <div key={i} className="erp-row erp-form-edit">
          <TextField label={t('form.scale.code')} isCode isDisabled={!editable} value={s.code} onChange={(v) => setScale(i, { code: v })} />
          <TextField label={t('form.scale.name.en')} isDisabled={!editable} value={s.name.en ?? ''} onChange={(v) => setScale(i, { name: { ...s.name, en: v } })} />
          <TextField label={t('form.scale.name.ur')} isDisabled={!editable} value={s.name.ur ?? ''} onChange={(v) => setScale(i, { name: { ...s.name, ur: v } })} />
          <NumberField label={t('form.scale.min')} isDisabled={!editable} minValue={0} value={s.min} onChange={(v) => setScale(i, { min: v })} />
          <NumberField label={t('form.scale.max')} isDisabled={!editable} minValue={1} value={s.max} onChange={(v) => setScale(i, { max: v })} />
          {editable && <Button variant="secondary" onPress={() => onChange({ ...schema, scales: schema.scales.filter((_, j) => j !== i) })}>{t('form.remove')}</Button>}
        </div>
      ))}
      {editable && <Button variant="secondary" onPress={() => onChange({ ...schema, scales: [...schema.scales, { code: `scale_${schema.scales.length + 1}`, name: { en: '' }, min: 1, max: 5 }] })}>{t('form.scale.add')}</Button>}
    </section>
  );
}

interface BlockEditorProps {
  block: FormBlock; index: number; count: number; schema: FormSchema; editable: boolean; errors: readonly string[] | undefined;
  onChange: (patch: Partial<FormBlock>) => void; onMove: (to: number) => void; onRemove: () => void;
}

function BlockEditor({ block, index, count, schema, editable, errors, onChange, onMove, onRemove }: BlockEditorProps) {
  const { t, server } = useText();
  const name = t(`form.kind.${block.kind}` as MessageKey);
  const text = (field: 'label' | 'help', lang: 'en' | 'ur') => block[field]?.[lang] ?? '';
  const setText = (field: 'label' | 'help', lang: 'en' | 'ur', v: string) => onChange({ [field]: { ...(block[field] ?? {}), [lang]: v } });
  const options = block.options ?? [];
  const setOption = (i: number, patch: Partial<NonNullable<FormBlock['options']>[number]>) => onChange({ options: options.map((o, j) => (j === i ? { ...o, ...patch } : o)) });
  return (
    <fieldset className="erp-form-block" aria-label={`${name} ${index + 1}`} disabled={!editable}>
      <legend>{name} <bdi>{block.id}</bdi></legend>
      {errors && errors.length > 0 && <p className="erp-field-error" role="alert">{errors.map((k) => server(k) ?? k).join(' ')}</p>}
      <div className="erp-row erp-form-edit">
        <TextField label={t('form.block.label.en')} isDisabled={!editable} value={text('label', 'en')} onChange={(v) => setText('label', 'en', v)} />
        <TextField label={t('form.block.label.ur')} isDisabled={!editable} value={text('label', 'ur')} onChange={(v) => setText('label', 'ur', v)} />
      </div>
      {block.kind !== 'section' && (
        <>
          <div className="erp-row erp-form-edit">
            <TextField label={t('form.block.help.en')} isDisabled={!editable} value={text('help', 'en')} onChange={(v) => setText('help', 'en', v)} />
            <TextField label={t('form.block.help.ur')} isDisabled={!editable} value={text('help', 'ur')} onChange={(v) => setText('help', 'ur', v)} />
          </div>
          <CheckboxField label={t('form.block.mandatory')} isDisabled={!editable} isSelected={block.mandatory === true} onChange={(on) => onChange({ mandatory: on })} />
        </>
      )}
      {block.kind === 'section' && (
        <div className="erp-row" role="group" aria-label={t('form.block.access')}>
          {ROLES.map((r) => (
            <CheckboxField key={r} label={t(`form.role.${r}` as MessageKey)} isDisabled={!editable} isSelected={(block.access ?? []).includes(r)}
              onChange={(on) => onChange({ access: on ? [...(block.access ?? []), r] : (block.access ?? []).filter((x) => x !== r) })} />
          ))}
        </div>
      )}
      {(block.kind === 'rating' || block.kind === 'competency') && (
        <SelectField label={t('form.block.scale')} isDisabled={!editable} isRequired options={schema.scales.map((s) => ({ id: s.code, label: s.name.en || s.code }))} value={block.scale ?? null} onChange={(id) => onChange({ scale: id })} />
      )}
      {block.kind === 'competency' && (
        <NumberField label={t('form.block.weight')} isDisabled={!editable} minValue={0} value={Number(block.weight ?? 0)} onChange={(v) => onChange({ weight: v })} help={t('form.block.weight.help')} />
      )}
      {block.kind === 'number' && (
        <div className="erp-row">
          <TextField label={t('form.block.min')} isCode isDisabled={!editable} value={block.min === undefined || block.min === null ? '' : String(block.min)} onChange={(v) => onChange({ min: v })} />
          <TextField label={t('form.block.max')} isCode isDisabled={!editable} value={block.max === undefined || block.max === null ? '' : String(block.max)} onChange={(v) => onChange({ max: v })} />
        </div>
      )}
      {(block.kind === 'choice' || block.kind === 'multi_choice') && (
        <div className="erp-stack">
          {options.map((o, i) => (
            <div key={i} className="erp-row erp-form-edit">
              <TextField label={t('form.option.code')} isCode isDisabled={!editable} value={o.code} onChange={(v) => setOption(i, { code: v })} />
              <TextField label={t('form.option.label.en')} isDisabled={!editable} value={o.label.en ?? ''} onChange={(v) => setOption(i, { label: { ...o.label, en: v } })} />
              <TextField label={t('form.option.label.ur')} isDisabled={!editable} value={o.label.ur ?? ''} onChange={(v) => setOption(i, { label: { ...o.label, ur: v } })} />
              {editable && <Button variant="secondary" onPress={() => onChange({ options: options.filter((_, j) => j !== i) })}>{t('form.remove')}</Button>}
            </div>
          ))}
          {editable && <Button variant="secondary" onPress={() => onChange({ options: [...options, { code: `o${options.length + 1}`, label: { en: '' } }] })}>{t('form.option.add')}</Button>}
        </div>
      )}
      {editable && (
        <div className="erp-row">
          <Button variant="secondary" isDisabled={index === 0} onPress={() => onMove(index - 1)}>{t('form.moveUp')}</Button>
          <Button variant="secondary" isDisabled={index === count - 1} onPress={() => onMove(index + 1)}>{t('form.moveDown')}</Button>
          <Button variant="secondary" onPress={onRemove}>{t('form.remove')}</Button>
        </div>
      )}
    </fieldset>
  );
}
