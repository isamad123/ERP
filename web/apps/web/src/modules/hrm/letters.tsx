// HR's letters screen (slice S1.24b; FR-HRM-DOC-04, -05, -07, -08): the letters in the caller's scope with their status, drafting a letter for an employee (the type, the language), the PDF
// preview, sending for approval or issuing, cancelling (an issued letter keeps its number as void; a reissue starts a new draft) and the letter types' approval and self-service switches.
// What a person sees is decided by the server (data scope, the salary rule); a letter that is hidden from them is simply not in the list.
import { lazy, Suspense, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, Tabs, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { lettersApi, type LetterEntry, type LetterTypeRow } from '../../api/letters';
import { policiesApi } from '../../api/policies';
import { useShell } from '../../shell/context';
import './letters-messages';

const NewLetterType = lazy(() => import('./letters-type-new'));

export const LETTERS_KEY = ['hrm', 'letters'] as const;
const STATUSES = ['draft', 'pending_approval', 'approved', 'issued', 'acknowledged', 'cancelled'] as const;
const TONE: Record<string, Status> = { draft: 'draft', pending_approval: 'pending', approved: 'approved', issued: 'on_hold', acknowledged: 'approved', cancelled: 'rejected' };

export const typeName = (row: { label: Record<string, string>; code: string }, lang: string) => row.label[lang] ?? row.label.en ?? row.code;

export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) return error.status === 0 ? t('letters.error.network') : server(error.key) ?? t('letters.error.generic');
    return t('letters.error.generic');
  };
}

/** Opens a PDF in a new tab through the signed-in client (no token in an address). */
export async function openPdf(blob: Promise<Blob>): Promise<void> {
  const url = URL.createObjectURL(await blob);
  window.open(url, '_blank', 'noopener');
  window.setTimeout(() => URL.revokeObjectURL(url), 60_000);
}

export default function LettersScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('letters.title'));
  const [tab, setTab] = useState('letters');
  if (!can('hrm.employee_letters.read') || !can('hrm.employee_letters.create')) return <div className="erp-page"><PageHeader title={t('letters.title')} /><EmptyState title={t('letters.denied')} /></div>;
  const tabs = [
    { id: 'letters', title: t('letters.tab.letters'), content: <LetterList /> },
    ...(can('hrm.letter_types.manage') ? [{ id: 'types', title: t('letters.tab.types'), content: <Types /> }] : []),
  ];
  return (
    <div className="erp-page">
      <PageHeader title={t('letters.title')} description={t('letters.description')} />
      <Tabs label={t('letters.tab.label')} tabs={tabs} selectedKey={tab} onSelectionChange={setTab} />
    </div>
  );
}

function LetterList() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [status, setStatus] = useState('all');
  const [drafting, setDrafting] = useState(false);
  const [cancelling, setCancelling] = useState<LetterEntry | null>(null);
  const types = useQuery({ queryKey: ['hrm', 'letter-types'], queryFn: ({ signal }) => lettersApi.types(signal) });
  const list = useQuery({ queryKey: [...LETTERS_KEY, status], queryFn: ({ signal }) => lettersApi.list(status !== 'all' ? { status } : {}, signal) });
  const done = (key: MessageKey) => async () => { toast.success(t(key)); await queryClient.invalidateQueries({ queryKey: LETTERS_KEY }); };
  const submit = useMutation({ mutationFn: (e: LetterEntry) => lettersApi.submit(e.id, e.rowVersion), onSuccess: done('letters.submitted'), onError: (e) => toast.error(refusal(e)) });
  const issue = useMutation({ mutationFn: (e: LetterEntry) => lettersApi.issue(e.id, e.rowVersion), onSuccess: done('letters.issued'), onError: (e) => toast.error(refusal(e)) });
  const date = (d: string | null) => (d ? <bdi>{formatDate(d, lang, timeZone, numbers)}</bdi> : '');
  const items = list.data?.items ?? [];
  return (
    <div className="erp-stack">
      <div className="erp-row erp-wrap">
        {can('hrm.employee_letters.create') && <Button variant="primary" isDisabled={!writable || !types.data} onPress={() => setDrafting(true)}>{t('letters.act.draft')}</Button>}
      </div>
      <SelectField label={t('letters.filter.status')} options={[{ id: 'all', label: t('letters.filter.status.all') }, ...STATUSES.map((s) => ({ id: s, label: t(`letters.status.${s}` as MessageKey) }))]} value={status} onChange={setStatus} />
      {list.isPending && <Skeleton />}
      {list.isError && <ErrorPanel title={t('letters.loadError')} message={refusal(list.error)} />}
      {list.data && (items.length === 0 ? <EmptyState title={t('letters.empty')}>{t('letters.empty.body')}</EmptyState> : (
        <ScrollRegion label={t('letters.title')}>
          <table className="erp-table erp-pos-table">
            <thead><tr>
              <th scope="col">{t('letters.col.employee')}</th><th scope="col">{t('letters.col.type')}</th><th scope="col">{t('letters.col.number')}</th>
              <th scope="col">{t('letters.col.status')}</th><th scope="col">{t('letters.col.issued')}</th><th scope="col">{t('letters.col.actions')}</th>
            </tr></thead>
            <tbody>{items.map((e) => (
              <tr key={e.id}>
                <td><bdi>{e.employeeNo}</bdi>{e.employeeName ? <> <bdi>{e.employeeName}</bdi></> : null}</td>
                <td>{typeName({ label: e.typeLabel, code: e.letterType }, lang)}{e.language ? <> · <bdi>{e.language}</bdi></> : null}{e.containsSalary ? <> · {t('letters.salary')}</> : null}</td>
                <td><bdi>{e.letterNo ?? ''}</bdi></td>
                <td><StatusChip status={TONE[e.status] ?? 'inactive'} label={t(`letters.status.${e.status}` as MessageKey)} />
                  {e.cancelReason ? <div className="erp-muted">{e.cancelReason}</div> : null}</td>
                <td>{date(e.issuedAt)}</td>
                <td className="erp-row erp-wrap">
                  <Button variant="quiet" onPress={() => { void openPdf(e.status === 'issued' || e.status === 'acknowledged' ? lettersApi.file(e.id) : lettersApi.preview(e.id)).catch((x: unknown) => toast.error(refusal(x))); }}>
                    {e.status === 'issued' || e.status === 'acknowledged' ? t('letters.act.open') : t('letters.act.preview')}</Button>
                  {e.status === 'draft' && can('hrm.employee_letters.update') && (e.needsApproval
                    ? <Button variant="quiet" isDisabled={!writable || submit.isPending} onPress={() => submit.mutate(e)}>{t('letters.act.submit')}</Button>
                    : can('hrm.employee_letters.issue') && <Button variant="quiet" isDisabled={!writable || issue.isPending} onPress={() => issue.mutate(e)}>{t('letters.act.issue')}</Button>)}
                  {e.status === 'approved' && can('hrm.employee_letters.issue') && <Button variant="quiet" isDisabled={!writable || issue.isPending} onPress={() => issue.mutate(e)}>{t('letters.act.issue')}</Button>}
                  {['draft', 'approved', 'issued', 'acknowledged'].includes(e.status) && can('hrm.employee_letters.cancel') && <Button variant="quiet" isDisabled={!writable} onPress={() => setCancelling(e)}>{t('letters.act.cancel')}</Button>}
                </td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      ))}
      {drafting && types.data && <DraftDialog types={types.data} onOpenChange={(open) => { if (!open) setDrafting(false); }} />}
      {cancelling && <CancelDialog entry={cancelling} onOpenChange={(open) => { if (!open) setCancelling(null); }} />}
    </div>
  );
}

/** Drafts a letter for one employee, found by employee number in the chosen company. */
function DraftDialog({ types, onOpenChange }: { types: LetterTypeRow[]; onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const { writable, me, activeCompany } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const [company, setCompany] = useState<string>(activeCompany?.id ?? me.companies[0]?.id ?? '');
  const [number, setNumber] = useState('');
  const [type, setType] = useState('');
  const [language, setLanguage] = useState('en');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const people = useQuery({ queryKey: ['hrm', 'policy-employments', company], queryFn: () => policiesApi.employments(company), enabled: !!company });
  const found = (people.data ?? []).find((e) => e.employeeNo.toLowerCase() === number.trim().toLowerCase());
  const unknown = people.data && number.trim() !== '' && !found;
  const send = useMutation({
    mutationFn: () => lettersApi.draft({ employmentId: found?.id ?? '', letterType: type, language }),
    onSuccess: async () => { toast.success(t('letters.drafted')); await queryClient.invalidateQueries({ queryKey: LETTERS_KEY }); onOpenChange(false); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  const options = me.companies.map((c) => ({ id: c.id, label: c.name.en ?? c.code }));
  return (
    <Dialog title={t('letters.draft.title')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('letters.dialog.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || !found || type === ''} onPress={() => send.mutate()}>{t('letters.draft.create')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {options.length > 1 && <SelectField label={t('letters.draft.company')} options={options} value={company} onChange={setCompany} />}
      <TextField label={t('letters.draft.number')} isRequired value={number} onChange={setNumber} error={unknown ? t('letters.draft.unknown', { number: number.trim() }) : field('employmentId')} />
      <SelectField label={t('letters.draft.type')} isRequired options={types.filter((x) => x.isActive).map((x) => ({ id: x.code, label: typeName(x, lang) }))} value={type} onChange={setType} error={field('letterType')} />
      <SelectField label={t('letters.draft.language')} options={[{ id: 'en', label: t('letters.language.en') }, { id: 'ur', label: t('letters.language.ur') }]} value={language} onChange={setLanguage} error={field('language')} />
    </Dialog>
  );
}

/** Cancels a letter with a reason; an issued letter keeps its number as void. */
function CancelDialog({ entry, onOpenChange }: { entry: LetterEntry; onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [reason, setReason] = useState('');
  const [reissue, setReissue] = useState(false);
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const send = useMutation({
    mutationFn: () => lettersApi.cancel(entry.id, { reason: reason.trim(), reissue, rowVersion: entry.rowVersion }),
    onSuccess: async () => { toast.success(t('letters.cancelled')); await queryClient.invalidateQueries({ queryKey: LETTERS_KEY }); onOpenChange(false); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const reasonError = problem?.fieldErrors.reason?.[0];
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  const numbered = entry.status === 'issued' || entry.status === 'acknowledged';
  return (
    <Dialog title={t('letters.cancel.title')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('letters.dialog.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || (numbered || reissue) && reason.trim() === ''} onPress={() => send.mutate()}>{t('letters.cancel.confirm')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      <p><bdi>{entry.letterNo ?? entry.employeeNo}</bdi></p>
      {numbered && <p>{t('letters.cancel.void')}</p>}
      <TextAreaField label={t('letters.cancel.reason')} isRequired={numbered} value={reason} onChange={setReason} maxLength={1000} error={reasonError ? server(reasonError) ?? reasonError : null} />
      <CheckboxField label={t('letters.cancel.reissue')} isSelected={reissue} onChange={setReissue} />
    </Dialog>
  );
}

function Types() {
  const { t } = useText();
  const { facts, writable } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [adding, setAdding] = useState(false);
  const everywhere = !facts.permissions.get('hrm.letter_types.manage'); // a new type belongs to every company, so the right must cover them all (R-2860)
  const types = useQuery({ queryKey: ['hrm', 'letter-types'], queryFn: ({ signal }) => lettersApi.types(signal) });
  const change = useMutation({
    mutationFn: (v: { row: LetterTypeRow; needsApproval: boolean; selfService: boolean }) => lettersApi.changeType(v.row.code, { needsApproval: v.needsApproval, selfService: v.selfService && !v.needsApproval, rowVersion: v.row.rowVersion }),
    onSuccess: async () => { toast.success(t('letters.type.saved')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'letter-types'] }); },
    onError: (e) => toast.error(refusal(e)),
  });
  return (
    <div className="erp-stack">
      <p>{t('letters.types.help')}</p>
      {everywhere && <div><Button variant="primary" isDisabled={!writable || !types.data} onPress={() => setAdding(true)}>{t('letters.type.add')}</Button></div>}
      {types.isPending && <Skeleton />}
      {types.isError && <ErrorPanel title={t('letters.loadError')} message={refusal(types.error)} />}
      {types.data && (
        <ScrollRegion label={t('letters.tab.types')}>
          <table className="erp-table erp-pos-table">
            <thead><tr><th scope="col">{t('letters.col.type')}</th><th scope="col">{t('letters.type.needsApproval')}</th><th scope="col">{t('letters.type.selfService')}</th><th scope="col">{t('letters.salary')}</th></tr></thead>
            <tbody>{types.data.map((row) => (
              <tr key={row.code}>
                <td>{typeName(row, lang)}</td>
                <td><CheckboxField label={t('letters.type.needsApproval.for', { type: typeName(row, lang) })} isSelected={row.needsApproval} isDisabled={!writable || change.isPending}
                  onChange={(v) => change.mutate({ row, needsApproval: v, selfService: row.selfService })} /></td>
                <td><CheckboxField label={t('letters.type.selfService.for', { type: typeName(row, lang) })} isSelected={row.selfService} isDisabled={!writable || change.isPending || row.needsApproval}
                  onChange={(v) => change.mutate({ row, needsApproval: row.needsApproval, selfService: v })} /></td>
                <td>{row.containsSalary ? t('letters.type.yes') : t('letters.type.no')}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>)}
      {adding && types.data && <Suspense fallback={null}><NewLetterType types={types.data} onClose={() => setAdding(false)} /></Suspense>}
    </div>
  );
}
