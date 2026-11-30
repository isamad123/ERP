// The dialogs of the document vault screens (slice S1.24a; FR-HRM-DOC-01, DOC-02): ask for papers (a selection of employees by number, the paper, a due date), reject a handed-in paper with
// a reason, and add or change a document type. The server decides what is in scope and answers with keys; nothing here decides access.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, CheckboxField, DateField, Dialog, SelectField, TextAreaField, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { policiesApi } from '../../api/policies';
import { vaultApi, type DocumentTypeRow, type VaultEntry } from '../../api/vault';
import { useShell } from '../../shell/context';
import './documents-messages';

export const CATEGORIES = ['identity', 'education', 'employment', 'medical', 'other'] as const;

export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) return error.status === 0 ? t('docs.error.network') : server(error.key) ?? t('docs.error.generic');
    return t('docs.error.generic');
  };
}

export const typeName = (row: { label: Record<string, string>; code: string }, lang: string) => row.label[lang] ?? row.label.en ?? row.code;

/** The entries of the table need a reload after any change. */
export const VAULT_KEY = ['hrm', 'vault'] as const;

/** Rejects a handed-in paper: HR's reason is required and shown to the employee. */
export function RejectDialog({ entry, onOpenChange }: { entry: VaultEntry; onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const send = useMutation({
    mutationFn: () => vaultApi.reject(entry.id, entry.rowVersion, reason.trim()),
    onSuccess: async () => { toast.success(t('docs.rejected')); await queryClient.invalidateQueries({ queryKey: VAULT_KEY }); onOpenChange(false); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const reasonError = problem?.fieldErrors.reason?.[0];
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  return (
    <Dialog title={t('docs.reject.title')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('docs.dialog.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || reason.trim() === ''} onPress={() => send.mutate()}>{t('docs.reject.confirm')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      <p><bdi>{entry.employeeNo}</bdi></p>
      <TextAreaField label={t('docs.reject.reason')} isRequired value={reason} onChange={setReason} maxLength={1000} error={reasonError ? server(reasonError) ?? reasonError : null} />
    </Dialog>
  );
}

/** Asks one employee or a selection for a paper. Employee numbers are looked up in the chosen company; numbers not found are named and nothing is sent until they are fixed. */
export function RequestDialog({ types, onOpenChange }: { types: DocumentTypeRow[]; onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const { writable, me, activeCompany } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const [company, setCompany] = useState<string>(activeCompany?.id ?? me.companies[0]?.id ?? '');
  const [numbers, setNumbers] = useState('');
  const [type, setType] = useState('');
  const [due, setDue] = useState<CalendarDate | null>(null);
  const [note, setNote] = useState('');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const people = useQuery({ queryKey: ['hrm', 'policy-employments', company], queryFn: () => policiesApi.employments(company), enabled: !!company });
  const wanted = numbers.split(/[\s,;]+/).map((n) => n.trim()).filter((n) => n !== '');
  const found = wanted.map((n) => ({ n, id: (people.data ?? []).find((e) => e.employeeNo.toLowerCase() === n.toLowerCase())?.id }));
  const unknown = people.data ? found.filter((f) => !f.id).map((f) => f.n) : [];
  const ids = [...new Set(found.flatMap((f) => (f.id ? [f.id] : [])))];
  const send = useMutation({
    mutationFn: () => vaultApi.request({ employmentIds: ids, documentType: type, dueDate: due?.toString() ?? '', ...(note.trim() ? { note: note.trim() } : {}) }),
    onSuccess: async (result) => {
      toast.success(t('docs.request.done', { created: result.created.length, skipped: result.skipped.length }));
      await queryClient.invalidateQueries({ queryKey: VAULT_KEY });
      onOpenChange(false);
    },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  const options = me.companies.map((c) => ({ id: c.id, label: c.name.en ?? c.code }));
  const ready = ids.length > 0 && unknown.length === 0 && type !== '' && due !== null;
  return (
    <Dialog title={t('docs.request.title')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('docs.dialog.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || !ready} onPress={() => send.mutate()}>{t('docs.request.send')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {options.length > 1 && <SelectField label={t('docs.request.company')} options={options} value={company} onChange={setCompany} />}
      <TextAreaField label={t('docs.request.numbers')} help={t('docs.request.numbers.help')} isRequired value={numbers} onChange={setNumbers}
        error={unknown.length > 0 ? t('docs.request.unknown', { numbers: unknown.join(', ') }) : field('employmentIds')} />
      <SelectField label={t('docs.request.type')} isRequired options={types.filter((x) => x.isActive).map((x) => ({ id: x.code, label: typeName(x, lang) }))} value={type} onChange={setType} error={field('documentType')} />
      <DateField label={t('docs.request.due')} isRequired value={due} onChange={(v) => setDue(v ? parseDate(v.toString()) : null)} error={field('dueDate')} />
      <TextAreaField label={t('docs.request.note')} value={note} onChange={setNote} maxLength={1000} error={field('note')} />
    </Dialog>
  );
}

/** Adds a document type (a code and names) or changes the details of one. */
export function TypeDialog({ row, onOpenChange }: { row: DocumentTypeRow | null; onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [code, setCode] = useState(row?.code ?? '');
  const [labelEn, setLabelEn] = useState(row?.label.en ?? '');
  const [labelUr, setLabelUr] = useState(row?.label.ur ?? '');
  const [category, setCategory] = useState(row?.category ?? 'other');
  const [expires, setExpires] = useState(row?.expires ?? false);
  const [days, setDays] = useState(row?.reminderDays?.join(', ') ?? '');
  const [fieldClass, setFieldClass] = useState<string>(row?.fieldClass ?? 'personal');
  const [hrOnly, setHrOnly] = useState(row?.hrOnly ?? false);
  const [isActive, setIsActive] = useState(row?.isActive ?? true);
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const parsed = days.split(/[\s,;]+/).filter((d) => d !== '').map((d) => (/^\d{1,3}$/.test(d) ? Number(d) : Number.NaN));
  const badDays = parsed.some((d) => Number.isNaN(d));
  const save = useMutation({
    mutationFn: () => {
      const body = { labelEn: labelEn.trim(), labelUr: labelUr.trim(), category, expires, ...(parsed.length > 0 ? { reminderDays: parsed } : {}), fieldClass, hrOnly, isActive };
      return row ? vaultApi.changeType(row.code, { ...body, rowVersion: row.rowVersion }) : vaultApi.addType({ ...body, code: code.trim() });
    },
    onSuccess: async () => { toast.success(t('docs.type.saved')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'vault-types'] }); onOpenChange(false); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  const ready = labelEn.trim() !== '' && (row !== null || /^[a-z0-9][a-z0-9_-]{0,39}$/.test(code.trim())) && !badDays;
  return (
    <Dialog title={row ? t('docs.type.titleEdit') : t('docs.type.titleNew')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('docs.dialog.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!writable || !ready} onPress={() => save.mutate()}>{t('docs.type.save')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      <TextField label={t('docs.type.code')} isRequired isCode isDisabled={row !== null} value={code} onChange={setCode} maxLength={40} error={field('code')} />
      <TextField label={t('docs.type.labelEn')} isRequired value={labelEn} onChange={setLabelEn} maxLength={120} error={field('label')} />
      <TextField label={t('docs.type.labelUr')} value={labelUr} onChange={setLabelUr} maxLength={120} />
      <SelectField label={t('docs.type.category')} options={CATEGORIES.map((c) => ({ id: c, label: t(`docs.category.${c}` as MessageKey) }))} value={category} onChange={setCategory} error={field('category')} />
      <CheckboxField label={t('docs.type.expires')} isSelected={expires} onChange={setExpires} />
      <TextField label={t('docs.type.days')} help={t('docs.type.days.help')} value={days} onChange={setDays} isCode error={badDays ? t('docs.error.generic') : field('reminderDays')} />
      <SelectField label={t('docs.type.class')} options={(['personal', 'restricted'] as const).map((c) => ({ id: c, label: t(`docs.class.${c}` as MessageKey) }))} value={fieldClass} onChange={setFieldClass} error={field('fieldClass')} />
      <CheckboxField label={t('docs.type.hrOnly')} isSelected={hrOnly} onChange={setHrOnly} />
      {row && <CheckboxField label={t('docs.type.active')} isSelected={isActive} onChange={setIsActive} isDisabled={row.isSystem} />}
    </Dialog>
  );
}
