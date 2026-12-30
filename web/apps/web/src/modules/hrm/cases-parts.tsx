// What the employee-relations case screens share (slice S1.72e): the refusal in the server's words, names and dates, the status words, the dialog every action uses, and the
// pickers. The answers of these screens are confidential: they live in this page's memory only while they are on show (no cache kept after leaving, nothing in browser storage).
import { useCallback, useState, type ReactNode } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { X } from 'lucide-react';
import { Banner, Button, CheckboxField, ComboBoxField, Dialog, IconButton, StatusChip, useToast, type Option, type Status } from '@erp/ui';
import { formatDate, formatDateTime, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { casesApi, type CaseFile, type Names, type Party } from '../../api/cases';
import { PersonPicker } from '../admin/users-parts';
import { lastMoment } from './cases-model';
import './cases-messages';
import './cases.css';

export const CASES_KEY = ['hrm', 'cases'] as const;

/** Case content is forgotten as soon as nothing shows it, and never asked for again behind the reader's back (every read is in the access log). */
export const CONFIDENTIAL = { gcTime: 0, staleTime: Infinity, retry: false } as const;

export const MAX_TEXT = 20_000;
export const MAX_REASON = 500;

const STATUS_TONE: Record<string, Status> = { open: 'active', decision_pending: 'pending', decided: 'approved', closed: 'inactive', withdrawn: 'inactive' };

/** The refusal in the server's words: the first field message, else the message itself, else a plain web text. */
export function useCaseRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return useCallback((error: unknown) => {
    if (!(error instanceof ApiProblem)) return t('cas.error.generic');
    if (error.status === 0) return t('cas.error.network');
    if (error.status === 404) return t('cas.error.gone');
    const key = Object.values(error.fieldErrors)[0]?.[0] ?? error.key;
    return server(key) ?? server(error.key) ?? t('cas.error.generic');
  }, [t, server]);
}

export const isMissing = (error: unknown): boolean => error instanceof ApiProblem && error.status === 404;
export const isDenied = (error: unknown): boolean => error instanceof ApiProblem && error.status === 403;

export function useCaseFormat() {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    lang,
    name: (n: Names | null | undefined, fallback = '') => n?.[lang] ?? n?.en ?? fallback,
    when: (at: string | null | undefined) => (at ? formatDateTime(at, lang, timeZone, numbers) : ''),
    day: (at: string | null | undefined) => (at ? formatDate(at, lang, timeZone, numbers) : ''),
    /** The day something entered the case. An anonymous entry keeps only its UTC day (midnight UTC), which is named as that day wherever the company is. */
    entered: (at: string | null | undefined) => (at ? formatDate(at, lang, /T00:00:00(?:\.0+)?(?:Z|\+00:00)$/.test(at) ? 'UTC' : timeZone, numbers) : ''),
    /** The last day of a deadline (it is stored as the moment after it). */
    lastDay: (dueAt: string | null | undefined) => (dueAt ? formatDate(lastMoment(dueAt), lang, timeZone, numbers) : ''),
    count: (n: number) => formatInteger(n, numbers),
    party: (p: Party) => (p.anonymised ? t('cas.party.anonymised') : [p.name, p.employeeNo].filter(Boolean).join(' · ')),
  };
}

export function CaseStatusChip({ status }: { status: string }) {
  const { t } = useText();
  return <StatusChip status={STATUS_TONE[status] ?? 'info'} label={t(`cas.status.${status}` as MessageKey)} />;
}

export function LevelChip({ level }: { level: string }) {
  const { t } = useText();
  return <StatusChip status={level === 'sensitive' ? 'blocked' : level === 'restricted' ? 'on_hold' : 'info'} label={t(`cas.level.${level}` as MessageKey)} />;
}

/**
 * The dialog of one action: it sends once, shows a refusal in place and keeps what was typed, and after success tells the person and reads the case again. A case the person
 * may no longer read answers "not found" on that next read, and the page then says so.
 */
export function ActionDialog<T>({ title, submit, send, done, onDone, onClose, isDisabled, danger, children }: {
  title: string; submit: string; send: () => Promise<T>; done: string | ((answer: T) => string); onDone?: (answer: T) => void; onClose: () => void; isDisabled?: boolean; danger?: boolean; children: ReactNode;
}) {
  const { t } = useText();
  const toast = useToast();
  const client = useQueryClient();
  const refusal = useCaseRefusal();
  const run = useMutation({
    mutationFn: send,
    onSuccess: (answer) => {
      toast.success(typeof done === 'function' ? done(answer) : done);
      onClose();
      onDone?.(answer);
      void client.invalidateQueries({ queryKey: CASES_KEY });
    },
    onError: (e) => { if (e instanceof ApiProblem && (e.status === 409 || e.status === 404)) void client.invalidateQueries({ queryKey: CASES_KEY }); },
  });
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open && !run.isPending) onClose(); }}
      actions={() => (<>
        <Button variant="secondary" isDisabled={run.isPending} onPress={onClose}>{t('common.cancel')}</Button>
        <Button variant={danger ? 'danger' : 'primary'} isPending={run.isPending} isDisabled={isDisabled ?? false} onPress={() => run.mutate()}>{submit}</Button>
      </>)}>
      {run.isError && <Banner tone="danger">{refusal(run.error)}</Banner>}
      {children}
    </Dialog>
  );
}

type Find = (text: string, signal: AbortSignal) => Promise<Option[]>;

/** Looks up an employee of one company by name or number, as somebody who runs cases there (G1, R-3268), or through another list. */
export function EmploymentField({ label, help, companyId, value, onChange, find }: { label: string; help?: string; companyId: string; value: Option | null; onChange: (o: Option | null) => void; find?: Find }) {
  const search = useCallback<Find>(async (text, signal) => (text.trim().length < 2 ? []
    : (await casesApi.people({ companyId, search: text.trim(), team: false }, signal)).map((p) => ({ id: p.employmentId, label: p.name || p.employeeNo, detail: p.employeeNo }))), [companyId]);
  return <ComboBoxField label={label} search={find ?? search} value={value} onChange={onChange} {...(help ? { help } : {})} />;
}

/** People who can sit on a case's team: a current employment and a sign-in (G1, R-3268). */
export function useTeamSearch(companyId: string): Find {
  return useCallback<Find>(async (text, signal) => (text.trim().length < 2 ? []
    : (await casesApi.people({ companyId, search: text.trim(), team: true }, signal)).flatMap((p) => (p.userId ? [{ id: p.userId, label: p.name || p.employeeNo, detail: p.employeeNo }] : []))), [companyId]);
}

/** A list of people built one by one (a type's intake or committee). */
export function PeopleField({ label, help, companyId, people, onChange, isDisabled }: { label: string; help: string; companyId: string; people: { id: string; label: string; available: boolean }[]; onChange: (next: { id: string; label: string; available: boolean }[]) => void; isDisabled?: boolean }) {
  const { t } = useText();
  const [round, setRound] = useState(0);
  const find = useTeamSearch(companyId);
  return (
    <div className="erp-stack" role="group" aria-label={label}>
      <PersonPicker key={round} label={label} help={help} value={null} find={find}
        onChange={(o) => { if (o) { if (!people.some((p) => p.id === o.id)) onChange([...people, { id: o.id, label: o.label, available: true }]); setRound(round + 1); } }} />
      {people.length === 0 ? <span className="erp-muted">{t('cas.people.none')}</span> : (
        <ul className="erp-case-list">
          {people.map((p) => (
            <li key={p.id} className="erp-case-row">
              <bdi>{p.label}</bdi>
              {!p.available && <StatusChip status="inactive" label={t('cas.people.left')} />}
              <IconButton label={t('cas.people.remove', { name: p.label })} icon={<X size={16} aria-hidden="true" />} isDisabled={isDisabled ?? false} onPress={() => onChange(people.filter((x) => x.id !== p.id))} />
            </li>))}
        </ul>)}
    </div>
  );
}

/** The case's files that passed the virus scan, to put with a note; nothing is uploaded from here. */
export function FileChoice({ files, chosen, onChange }: { files: CaseFile[]; chosen: string[]; onChange: (next: string[]) => void }) {
  const { t } = useText();
  const clean = files.filter((f) => f.status === 'clean');
  if (clean.length === 0) return <p className="erp-help">{t('cas.files.noneToAttach')}</p>;
  return (
    <div className="erp-stack" role="group" aria-label={t('cas.files.attach')}>
      <span className="erp-label">{t('cas.files.attach')}</span>
      {clean.map((f) => (
        <CheckboxField key={f.id} label={f.fileName} isSelected={chosen.includes(f.id)} onChange={(on) => onChange(on ? [...chosen, f.id] : chosen.filter((x) => x !== f.id))} />))}
    </div>
  );
}

/** Hands a downloaded file to the browser's own save (an object address that is dropped at once). */
export function saveFile(blob: Blob, fileName: string): void {
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = fileName;
  document.body.appendChild(link);
  link.click();
  link.remove();
  URL.revokeObjectURL(url);
}
