// The forms of task types and templates (slice S1.67c Build item 17; FR-HRM-TFA-05, -07, -08, -37, -41, -63, -65): a change is always the next version (a task keeps exactly the rules
// it was made with), so "change" sends a new version of the one in force. A type holds its location policy (the events that note a position: none by default, and never with
// location switched off), the evidence it asks for, its checkpoints and the review rule.
import { useState, type ReactNode } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Plus, X } from 'lucide-react';
import { Banner, Button, CheckboxField, Dialog, IconButton, NumberField, SelectField, TextAreaField, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { COMPLETION_MODES, REVIEWER_RULES, TASK_PRIORITIES, taskSetupApi, type EvidenceRules, type LocationPolicy, type TaskTemplate, type TaskType } from '../../api/tasks';
import { useShell } from '../../shell/context';
import { checkpointWrites, type CheckpointDraft } from './tasks-model';
import { TASKS_KEY, useRefusal } from './tasks-parts';
import './tasks-messages';

export const LOCATION_EVENTS = ['start', 'progress', 'checkpoint', 'submission'] as const;
const OUT_OF_AREA = ['flag', 'block', 'accept'] as const;

function useSave(save: () => Promise<unknown>, doneKey: MessageKey, onClose: () => void) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const [text, setText] = useState<string | null>(null);
  const mutation = useMutation({
    mutationFn: () => save(),
    onSuccess: async () => { toast.success(t(doneKey)); await queryClient.invalidateQueries({ queryKey: TASKS_KEY }); onClose(); },
    onError: (e) => { setProblem(e instanceof ApiProblem ? e : null); setText(refusal(e)); },
  });
  return { mutation, problem, text };
}

export function Checkpoints({ rows, onChange }: { rows: CheckpointDraft[]; onChange: (rows: CheckpointDraft[]) => void }) {
  const { t } = useText();
  return (
    <fieldset className="erp-stack">
      <legend>{t('tf.form.checkpoints')}</legend>
      {rows.map((r, i) => (
        <div key={i} className="erp-row erp-wrap">
          <TextField label={t('tf.form.checkpoint.title', { n: i + 1 })} value={r.title} onChange={(v) => onChange(rows.map((x, j) => (j === i ? { ...x, title: v } : x)))} maxLength={200} />
          <CheckboxField label={t('tf.checkpoints.required')} isSelected={r.required} onChange={(v) => onChange(rows.map((x, j) => (j === i ? { ...x, required: v } : x)))} />
          <IconButton label={t('tf.form.checkpoint.remove', { n: i + 1 })} icon={<X size={16} aria-hidden="true" />} onPress={() => onChange(rows.filter((_, j) => j !== i))} />
        </div>))}
      <div><Button variant="secondary" icon={<Plus size={16} aria-hidden="true" />} onPress={() => onChange([...rows, { title: '', required: true }])}>{t('tf.form.checkpoint.add')}</Button></div>
    </fieldset>
  );
}

const NO_EVIDENCE: EvidenceRules = { photos: 0, documents: 0, signature: false, summaryRequired: false, workMinutesRequired: false };

function EvidenceFields({ value, onChange, children }: { value: EvidenceRules; onChange: (next: EvidenceRules) => void; children?: ReactNode }) {
  const { t } = useText();
  const set = (next: Partial<EvidenceRules>) => onChange({ ...value, ...next });
  return (
    <fieldset className="erp-stack">
      <legend>{t('tf.setup.evidence')}</legend>
      <div className="erp-row erp-wrap">
        <NumberField label={t('tf.setup.photos')} value={value.photos} onChange={(v) => set({ photos: v || 0 })} minValue={0} maxValue={50} />
        <NumberField label={t('tf.setup.documents')} value={value.documents} onChange={(v) => set({ documents: v || 0 })} minValue={0} maxValue={50} />
      </div>
      <CheckboxField label={t('tf.setup.signature')} isSelected={value.signature} onChange={(v) => set({ signature: v })} />
      <CheckboxField label={t('tf.setup.summaryRequired')} isSelected={value.summaryRequired} onChange={(v) => set({ summaryRequired: v })} />
      <CheckboxField label={t('tf.setup.minutesRequired')} isSelected={value.workMinutesRequired} onChange={(v) => set({ workMinutesRequired: v })} />
      {children}
    </fieldset>
  );
}

export function TypeDialog({ company, current, onClose }: { company: string; current: TaskType | null; onClose: () => void }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const [code, setCode] = useState(current?.code ?? '');
  const [nameEn, setNameEn] = useState(current?.name.en ?? '');
  const [nameUr, setNameUr] = useState(current?.name.ur ?? '');
  const [description, setDescription] = useState(current?.description ?? '');
  const [mode, setMode] = useState(current?.completionMode ?? 'shared');
  const [reviewer, setReviewer] = useState(current?.reviewerRule ?? 'line_manager');
  const [fieldDuty, setFieldDuty] = useState(current?.fieldDuty ?? false);
  const [ordered, setOrdered] = useState(current?.checkpointsOrdered ?? false);
  const [evidence, setEvidence] = useState<EvidenceRules>(current?.evidenceRules ?? NO_EVIDENCE);
  const [events, setEvents] = useState<string[]>(current?.locationPolicy.events ?? []);
  const [outOfArea, setOutOfArea] = useState(current?.locationPolicy.outOfArea ?? 'flag');
  const [needsPlace, setNeedsPlace] = useState(current?.locationPolicy.requiresAssignedLocation ?? false);
  const [retention, setRetention] = useState<number | undefined>(current?.evidenceRetentionMonths ?? undefined);
  const [rows, setRows] = useState<CheckpointDraft[]>((current?.checkpoints ?? []).map((c) => ({ title: c.title, required: c.required })));
  const policy: LocationPolicy = { events, outOfArea, requiresAssignedLocation: needsPlace };
  const body = {
    ...(current ? { rowVersion: current.rowVersion } : { companyId: company, code: code.trim() }), name: { en: nameEn.trim(), ...(nameUr.trim() ? { ur: nameUr.trim() } : {}) }, description: description.trim() || undefined,
    locationPolicy: policy, evidenceRules: evidence, checkpoints: checkpointWrites(rows),
    checkpointsOrdered: ordered, completionMode: mode, reviewerRule: reviewer, fieldDuty, evidenceRetentionMonths: retention ?? null,
  };
  const s = useSave(() => (current ? taskSetupApi.newTypeVersion(current.id, body) : taskSetupApi.createType(body)), current ? 'tf.setup.type.versioned' : 'tf.setup.type.created', onClose);
  const err = (n: string) => { const e = s.problem?.fieldErrors[n]?.[0]; return e ? server(e) ?? e : null; };
  return (
    <Dialog title={t(current ? 'tf.setup.type.change' : 'tf.setup.type.new')} isOpen onOpenChange={(open) => { if (!open) onClose(); }} drawer
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('tf.cancel')}</Button>
        <Button variant="primary" isPending={s.mutation.isPending} isDisabled={!writable || nameEn.trim() === '' || (!current && code.trim() === '')} onPress={() => s.mutation.mutate()}>{t('tf.setup.save')}</Button>
      </>)}>
      {s.text && Object.keys(s.problem?.fieldErrors ?? {}).length === 0 && <Banner tone="danger" title={s.text}>{null}</Banner>}
      {current && <Banner tone="info" title={t('tf.setup.versionNote', { n: current.versionNo + 1 })}>{null}</Banner>}
      <TextField label={t('tf.setup.code')} isCode isRequired isDisabled={current !== null} value={code} onChange={setCode} maxLength={60} error={err('code')} />
      <TextField label={t('tf.setup.name.en')} isRequired value={nameEn} onChange={setNameEn} maxLength={200} error={err('name')} />
      <TextField label={t('tf.setup.name.ur')} value={nameUr} onChange={setNameUr} maxLength={200} />
      <TextAreaField label={t('tf.form.description.label')} value={description} onChange={setDescription} maxLength={2000} />
      <div className="erp-row erp-wrap">
        <SelectField label={t('tf.form.mode')} value={mode} onChange={setMode} error={err('completionMode')} options={COMPLETION_MODES.map((m) => ({ id: m, label: t(`tf.mode.${m}` as MessageKey) }))} />
        <SelectField label={t('tf.form.reviewerRule')} value={reviewer} onChange={setReviewer} error={err('reviewerRule')} options={REVIEWER_RULES.map((r) => ({ id: r, label: t(`tf.reviewerRule.${r}` as MessageKey) }))} />
      </div>
      <CheckboxField label={t('tf.setup.fieldDuty')} help={t('tf.setup.fieldDuty.help')} isSelected={fieldDuty} onChange={setFieldDuty} />
      <EvidenceFields value={evidence} onChange={setEvidence}>
        <NumberField label={t('tf.setup.retention')} help={t('tf.setup.retention.help')} value={retention} onChange={setRetention} minValue={1} maxValue={600} error={err('evidenceRetentionMonths')} />
      </EvidenceFields>
      <fieldset className="erp-stack">
        <legend>{t('tf.setup.location')}</legend>
        <p className="erp-small">{t('tf.setup.location.help')}</p>
        {LOCATION_EVENTS.map((e) => (
          <CheckboxField key={e} label={t(`tf.locationEvent.${e}` as MessageKey)} isSelected={events.includes(e)} onChange={(on) => setEvents(on ? [...events, e] : events.filter((x) => x !== e))} />))}
        <SelectField label={t('tf.setup.outOfArea')} value={outOfArea} onChange={setOutOfArea} error={err('locationPolicy')} options={OUT_OF_AREA.map((o) => ({ id: o, label: t(`tf.outOfArea.${o}` as MessageKey) }))} />
        <CheckboxField label={t('tf.setup.needsPlace')} isSelected={needsPlace} onChange={setNeedsPlace} />
      </fieldset>
      <Checkpoints rows={rows} onChange={setRows} />
      <CheckboxField label={t('tf.form.ordered')} isSelected={ordered} onChange={setOrdered} />
    </Dialog>
  );
}

export function TemplateDialog({ company, types, current, onClose }: { company: string; types: TaskType[]; current: TaskTemplate | null; onClose: () => void }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const [code, setCode] = useState(current?.code ?? '');
  const [nameEn, setNameEn] = useState(current?.name.en ?? '');
  const [nameUr, setNameUr] = useState(current?.name.ur ?? '');
  const [typeCode, setTypeCode] = useState(current?.typeCode ?? '');
  const [title, setTitle] = useState(current?.title ?? '');
  const [instructions, setInstructions] = useState(current?.instructions ?? '');
  const [deliverables, setDeliverables] = useState(current?.deliverables ?? '');
  const [priority, setPriority] = useState(current?.priority ?? 'normal');
  const [expected, setExpected] = useState<number | undefined>(current?.expectedMinutes ?? undefined);
  const [reviewer, setReviewer] = useState(current?.reviewerRule ?? 'line_manager');
  const [rows, setRows] = useState<CheckpointDraft[]>((current?.checkpoints ?? []).map((c) => ({ title: c.title, required: c.required })));
  const [ownEvidence, setOwnEvidence] = useState(!!current?.evidenceRules);
  const [evidence, setEvidence] = useState<EvidenceRules>(current?.evidenceRules ?? NO_EVIDENCE);
  const body = {
    ...(current ? { rowVersion: current.rowVersion } : { companyId: company, code: code.trim() }), name: { en: nameEn.trim(), ...(nameUr.trim() ? { ur: nameUr.trim() } : {}) }, typeCode, title: title.trim(),
    instructions: instructions.trim() || undefined, deliverables: deliverables.trim() || undefined, priority, expectedMinutes: expected ?? null, reviewerRule: reviewer, checkpoints: checkpointWrites(rows), ...(ownEvidence ? { evidenceRules: evidence } : {}),
  };
  const s = useSave(() => (current ? taskSetupApi.newTemplateVersion(current.id, body) : taskSetupApi.createTemplate(body)), current ? 'tf.setup.template.versioned' : 'tf.setup.template.created', onClose);
  const err = (n: string) => { const e = s.problem?.fieldErrors[n]?.[0]; return e ? server(e) ?? e : null; };
  return (
    <Dialog title={t(current ? 'tf.setup.template.change' : 'tf.setup.template.new')} isOpen onOpenChange={(open) => { if (!open) onClose(); }} drawer
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('tf.cancel')}</Button>
        <Button variant="primary" isPending={s.mutation.isPending} isDisabled={!writable || nameEn.trim() === '' || typeCode === '' || title.trim() === '' || (!current && code.trim() === '')} onPress={() => s.mutation.mutate()}>{t('tf.setup.save')}</Button>
      </>)}>
      {s.text && Object.keys(s.problem?.fieldErrors ?? {}).length === 0 && <Banner tone="danger" title={s.text}>{null}</Banner>}
      {current && <Banner tone="info" title={t('tf.setup.versionNote', { n: current.versionNo + 1 })}>{null}</Banner>}
      <TextField label={t('tf.setup.code')} isCode isRequired isDisabled={current !== null} value={code} onChange={setCode} maxLength={60} error={err('code')} />
      <TextField label={t('tf.setup.name.en')} isRequired value={nameEn} onChange={setNameEn} maxLength={200} error={err('name')} />
      <TextField label={t('tf.setup.name.ur')} value={nameUr} onChange={setNameUr} maxLength={200} />
      <SelectField label={t('tf.form.type')} isRequired value={typeCode} onChange={setTypeCode} placeholder={t('tf.form.type.choose')} error={err('typeCode')} options={types.map((x) => ({ id: x.code, label: x.name.en ?? x.code }))} />
      <TextField label={t('tf.form.title')} isRequired value={title} onChange={setTitle} maxLength={200} error={err('title')} />
      <TextAreaField label={t('tf.form.instructions')} value={instructions} onChange={setInstructions} maxLength={8000} />
      <TextAreaField label={t('tf.form.deliverables')} value={deliverables} onChange={setDeliverables} maxLength={4000} />
      <div className="erp-row erp-wrap">
        <SelectField label={t('tf.filter.priority')} value={priority} onChange={setPriority} error={err('priority')} options={TASK_PRIORITIES.map((p) => ({ id: p, label: t(`tf.priority.${p}` as MessageKey) }))} />
        <NumberField label={t('tf.form.expected')} value={expected} onChange={setExpected} minValue={0} maxValue={100000} error={err('expectedMinutes')} />
        <SelectField label={t('tf.form.reviewerRule')} value={reviewer} onChange={setReviewer} error={err('reviewerRule')} options={REVIEWER_RULES.map((r) => ({ id: r, label: t(`tf.reviewerRule.${r}` as MessageKey) }))} />
      </div>
      <CheckboxField label={t('tf.setup.template.evidence')} help={t('tf.setup.template.evidence.help')} isSelected={ownEvidence} onChange={setOwnEvidence} />
      {ownEvidence && <EvidenceFields value={evidence} onChange={setEvidence} />}
      <Checkpoints rows={rows} onChange={setRows} />
    </Dialog>
  );
}
