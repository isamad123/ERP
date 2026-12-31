// HR's letters screen (slice S1.24b; FR-HRM-DOC-04, -05, -07, -08): the letters in the caller's scope with their status, drafting a letter for an employee (the type, the language), the PDF
// preview, sending for approval or issuing, cancelling (an issued letter keeps its number as void; a reissue starts a new draft) and the letter types' approval and self-service switches.
// What a person sees is decided by the server (data scope, the salary rule); a letter that is hidden from them is simply not in the list.
import { lazy, Suspense, useState, type ReactNode } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, Tabs, TextAreaField, useToast, type Status } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, CANCELLED, unclear } from '../../api/client';
import { lettersApi, type LetterEntry, type LetterHandler, type LetterSalary, type LetterTypeRow, type LetterTypeWrite } from '../../api/letters';
import { useAnswerWords, useChange, type Change } from '../../app/answer';
import { useShell } from '../../shell/context';
import './letters-messages';

const NewLetterType = lazy(async () => ({ default: (await import('./letters-draft')).NewLetterType }));
const DraftDialog = lazy(async () => ({ default: (await import('./letters-draft')).DraftDialog }));
const WordsDialog = lazy(async () => ({ default: (await import('./letters-draft')).WordsDialog }));

export const LETTERS_KEY = ['hrm', 'letters'] as const;
export const TYPES_KEY = ['hrm', 'letter-types'] as const;
const STATUSES = ['draft', 'pending_approval', 'approved', 'issued', 'acknowledged', 'cancelled'] as const;
const TONE: Record<string, Status> = { draft: 'draft', pending_approval: 'pending', approved: 'approved', issued: 'on_hold', acknowledged: 'approved', cancelled: 'rejected' };

export const typeName = (row: { label: Record<string, string>; code: string }, lang: string) => row.label[lang] ?? row.label.en ?? row.code;
export const letterName = (e: LetterEntry, lang: string) => typeName({ label: e.typeLabel, code: e.letterType }, lang);

/** The words when something could not be read. A change says more: `useLetterChange`. */
export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => (error instanceof ApiProblem && server(error.key)) || t('letters.error.generic');
}

export type LetterChange = Change & { reread: () => Promise<unknown> };
/** Sends one change at a time; without a clear answer it says `unsure`, or that it is not known, and the letters (or the types) are read again. */
export function useLetterChange(unsure?: string, queryKey: readonly string[] = LETTERS_KEY): LetterChange {
  const { t } = useText();
  const client = useQueryClient();
  const words = useAnswerWords(t('letters.error.generic'));
  const reread = () => client.invalidateQueries({ queryKey });
  return { ...useChange((e) => (unsure && unclear(e) && !(e instanceof ApiProblem && e.key === CANCELLED) ? unsure : words(e)), reread), reread };
}

/** The dialog of the letter pages: it neither closes nor sends again while its change is on the way. `send` answers what is said once it is done. */
export function LetterDialog<T>({ title, action, change, ready, send, done, onClose, children }: {
  title: string; action: string; change: LetterChange; ready: boolean; send: () => Promise<T>; done: (answer: T) => string; onClose: () => void; children: ReactNode;
}) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const open = writable && ready;
  const press = () => { if (open) void change.run(send, async (answer) => { toast.success(done(answer)); onClose(); await change.reread(); }); };
  return (
    <Dialog title={title} isOpen onOpenChange={(stays) => { if (!stays && !change.busy) onClose(); }}
      actions={() => <><Button variant="quiet" isDisabled={change.busy} onPress={onClose}>{t('common.close')}</Button><Button variant="primary" isPending={change.busy} isDisabled={!open} onPress={press}>{action}</Button></>}>
      <form className="erp-stack" noValidate onSubmit={(e) => { e.preventDefault(); press(); }}>
        {children}
        {change.problem && <Banner tone="danger">{change.problem}</Banner>}
        <button type="submit" hidden aria-hidden="true" tabIndex={-1} />
      </form>
    </Dialog>
  );
}

/** The languages a letter can be made in. */
export const useLanguages = () => { const { t } = useText(); return (['en', 'ur'] as const).map((id) => ({ id, label: t(`letters.language.${id}`) })); };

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
  const [status, setStatus] = useState('all');
  const [drafting, setDrafting] = useState(false);
  const [cancelling, setCancelling] = useState<LetterEntry | null>(null);
  const [wording, setWording] = useState<LetterEntry | null>(null);
  const types = useQuery({ queryKey: TYPES_KEY, queryFn: ({ signal }) => lettersApi.types(signal) });
  const list = useQuery({ queryKey: [...LETTERS_KEY, status], queryFn: ({ signal }) => lettersApi.list(status !== 'all' ? { status } : {}, signal) });
  const act = useLetterChange();
  const go = (e: LetterEntry, how: 'submit' | 'issue') => act.run(() => lettersApi[how](e.id, e.rowVersion), async () => { toast.success(t(how === 'submit' ? 'letters.submitted' : 'letters.issued')); await act.reread(); });
  const date = (d: string | null) => (d ? <bdi>{formatDate(d, lang, timeZone, numbers)}</bdi> : '');
  const items = list.data?.items ?? [];
  return (
    <div className="erp-stack">
      <div className="erp-row erp-wrap">
        {can('hrm.employee_letters.create') && <Button variant="primary" isDisabled={!writable || !types.data} onPress={() => setDrafting(true)}>{t('letters.act.draft')}</Button>}
      </div>
      <SelectField label={t('letters.filter.status')} options={[{ id: 'all', label: t('letters.filter.status.all') }, ...STATUSES.map((s) => ({ id: s, label: t(`letters.status.${s}` as MessageKey) }))]} value={status} onChange={setStatus} />
      {act.problem && <Banner tone="danger">{act.problem}</Banner>}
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
                <td>{letterName(e, lang)}{e.language ? <> · <bdi>{e.language}</bdi></> : null}{e.containsSalary ? <> · {t('letters.salary')}</> : null}</td>
                <td><bdi>{e.letterNo ?? ''}</bdi></td>
                <td><StatusChip status={TONE[e.status] ?? 'inactive'} label={t(`letters.status.${e.status}` as MessageKey)} />
                  {e.cancelReason ? <div className="erp-muted">{e.cancelReason}</div> : null}</td>
                <td>{date(e.issuedAt)}</td>
                <td className="erp-row erp-wrap">
                  {!e.cancelOnly && <Button variant="quiet" onPress={() => { void openPdf(e.status === 'issued' || e.status === 'acknowledged' ? lettersApi.file(e.id) : lettersApi.preview(e.id)).catch((x: unknown) => toast.error(refusal(x))); }}>
                    {e.status === 'issued' || e.status === 'acknowledged' ? t('letters.act.open') : t('letters.act.preview')}</Button>}
                  {!e.cancelOnly && e.status === 'draft' && can('hrm.employee_letters.update') && <Button variant="quiet" isDisabled={!writable} onPress={() => setWording(e)}>{t('letters.act.text')}</Button>}
                  {(['submit', 'issue'] as const).filter((how) => !e.cancelOnly && (how === 'submit' ? e.status === 'draft' && e.needsApproval && can('hrm.employee_letters.update')
                    : can('hrm.employee_letters.issue') && (e.status === 'approved' || (e.status === 'draft' && !e.needsApproval && can('hrm.employee_letters.update'))))).map((how) => (
                    <Button key={how} variant="quiet" isDisabled={!writable || act.busy} onPress={() => { void go(e, how); }}>{t(`letters.act.${how}`)}</Button>))}
                  {['draft', 'approved', 'issued', 'acknowledged'].includes(e.status) && can('hrm.employee_letters.cancel') && <Button variant="quiet" isDisabled={!writable} onPress={() => setCancelling(e)}>{t('common.cancel')}</Button>}
                </td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      ))}
      <Suspense fallback={null}>
        {drafting && types.data && <DraftDialog types={types.data} onClose={() => setDrafting(false)} />}
        {wording && <WordsDialog entry={wording} needed={types.data?.find((x) => x.code === wording.letterType)?.needsText ?? false} onClose={() => setWording(null)} />}
      </Suspense>
      {cancelling && <CancelDialog entry={cancelling} onClose={() => setCancelling(null)} />}
    </div>
  );
}

/** Cancels a letter with a reason; an issued letter keeps its number as void. */
function CancelDialog({ entry, onClose }: { entry: LetterEntry; onClose: () => void }) {
  const { t } = useText();
  const change = useLetterChange();
  const [reason, setReason] = useState('');
  const [reissue, setReissue] = useState(false);
  const numbered = entry.status === 'issued' || entry.status === 'acknowledged';
  return (
    <LetterDialog title={t('letters.cancel.title')} action={t('letters.cancel.confirm')} change={change} ready={!(numbered || reissue) || reason.trim() !== ''} onClose={onClose}
      send={() => lettersApi.cancel(entry.id, { reason: reason.trim(), reissue, rowVersion: entry.rowVersion })} done={() => t('letters.cancelled')}>
      <p><bdi>{entry.letterNo ?? entry.employeeNo}</bdi></p>
      {numbered && <p>{t('letters.cancel.void')}</p>}
      <TextAreaField label={t('letters.cancel.reason')} isRequired={numbered} value={reason} onChange={setReason} maxLength={1000} />
      {entry.cancelOnly ? <p>{t('letters.cancel.closed')}</p> : <CheckboxField label={t('letters.cancel.reissue')} isSelected={reissue} onChange={setReissue} />}
    </LetterDialog>
  );
}

const SALARY = ['none', 'optional', 'required'] as const;
const HANDLERS = ['hr', 'hr_and_payroll'] as const;

function Types() {
  const { t } = useText();
  const { facts, writable } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const [adding, setAdding] = useState(false);
  const everywhere = !facts.permissions.get('hrm.letter_types.manage'); // a new type belongs to every company, so the right must cover them all (R-2860)
  const types = useQuery({ queryKey: TYPES_KEY, queryFn: ({ signal }) => lettersApi.types(signal) });
  const change = useLetterChange(undefined, TYPES_KEY);
  const save = (row: LetterTypeRow, write: LetterTypeWrite) => change.run(() => lettersApi.changeType(row.code, { needsApproval: row.needsApproval, selfService: row.selfService, ...write, rowVersion: row.rowVersion }),
    async () => { toast.success(t('letters.type.saved')); await change.reread(); });
  return (
    <div className="erp-stack">
      <p>{t('letters.types.help')}</p>
      <p className="erp-muted">{t('letters.types.salary.help')}</p>
      {everywhere && <div><Button variant="primary" isDisabled={!writable || !types.data} onPress={() => setAdding(true)}>{t('letters.type.add')}</Button></div>}
      {change.problem && <Banner tone="danger">{change.problem}</Banner>}
      {types.isPending && <Skeleton />}
      {types.isError && <ErrorPanel title={t('letters.loadError')} message={refusal(types.error)} />}
      {types.data && (
        <ScrollRegion label={t('letters.tab.types')}>
          <table className="erp-table erp-pos-table">
            <thead><tr><th scope="col">{t('letters.col.type')}</th><th scope="col">{t('letters.type.needsApproval')}</th><th scope="col">{t('letters.type.selfService')}</th><th scope="col">{t('letters.type.salary')}</th><th scope="col">{t('letters.type.handledBy')}</th></tr></thead>
            <tbody>{types.data.map((row) => (
              <tr key={row.code}>
                <td>{typeName(row, lang)}</td>
                <td><CheckboxField label={t('letters.type.needsApproval.for', { type: typeName(row, lang) })} isSelected={row.needsApproval} isDisabled={!writable || change.busy}
                  onChange={(v) => { void save(row, { needsApproval: v, selfService: row.selfService && !v }); }} /></td>
                <td><CheckboxField label={t('letters.type.selfService.for', { type: typeName(row, lang) })} isSelected={row.selfService} isDisabled={!writable || change.busy || row.needsApproval}
                  onChange={(v) => { void save(row, { selfService: v }); }} /></td>
                <td>{row.ownSalaryFields ? t('letters.type.salary.required') : row.handledBy === 'hr' ? t('letters.type.salary.none') : (
                  <SelectField label={t('letters.type.salary.for', { type: typeName(row, lang) })} options={SALARY.map((x) => ({ id: x, label: t(`letters.type.salary.${x}`) }))} value={row.salary} isDisabled={!writable || change.busy}
                    onChange={(v) => { if (v !== row.salary) void save(row, { salary: v as LetterSalary }); }} />)}</td>
                <td>{row.salary !== 'none' ? t('letters.type.handledBy.hr_and_payroll') : ( /* a type HR alone handles states no salary (R-3353) */
                  <SelectField label={t('letters.type.handledBy.for', { type: typeName(row, lang) })} options={HANDLERS.map((x) => ({ id: x, label: t(`letters.type.handledBy.${x}`) }))} value={row.handledBy} isDisabled={!writable || change.busy}
                    onChange={(v) => { if (v !== row.handledBy) void save(row, { handledBy: v as LetterHandler }); }} />)}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>)}
      {adding && types.data && <Suspense fallback={null}><NewLetterType types={types.data} onClose={() => setAdding(false)} /></Suspense>}
    </div>
  );
}
