// Shared parts of the pages about one person's attendance (slice S1.89a; FR-HRM-ATT-10, -12, -13): whose records, which month, why in words, and the
// reason dialog. The server's permission and data scope decide every answer; the choice of a person here only chooses (R-2701).
import { useCallback, useRef, useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, ComboBoxField, Dialog, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, TextAreaField, type Option } from '@erp/ui';
import { formatDate, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { employeesApi } from '../../api/employees';
import { meApi } from '../../api/me';
import { teamApi } from '../../api/team';
import { useShell } from '../../shell/context';
import { personName } from '../hr/employee-pickers';
import type { ExplanationLine } from '../../api/attendance-days';
import './attendance-days-messages';
import './live.css';

export const KEY = ['hrm', 'attendance-own'] as const;

export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (!(error instanceof ApiProblem)) return t('atd.error.generic');
    if (error.status === 0) return t('atd.error.network');
    const key = Object.values(error.fieldErrors)[0]?.[0] ?? error.key;
    return (key ? server(key) : null) ?? t('atd.error.generic');
  };
}

export function useDay(): (iso: string) => string {
  const { locale, numbers } = useLocaleSettings();
  return (iso) => formatDate(`${iso}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', 'UTC', numbers);
}

/** Today in the company's time zone, as yyyy-MM-dd. */
export function useToday(): string {
  const { timeZone } = useLocaleSettings();
  return new Intl.DateTimeFormat('en-CA', { timeZone, year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date());
}

/** The person the page speaks for: the signed-in person, or, for somebody who may see others, the person they pick. */
export function usePerson(): { employmentId: string | undefined; picked?: string; companyId: string | undefined; ready: boolean; picker: ReactNode } {
  const { t } = useText();
  const { can } = useShell();
  const all = can('hrm.attendance_days.process');
  const others = all || can('hrm.team.read');
  const [chosen, setChosen] = useState<Option | null>(null);
  const companies = useRef(new Map<string, string>()); // of the people found, so that a right is asked for their company
  const mine = useQuery({ queryKey: [...KEY, 'employments'], queryFn: ({ signal }) => meApi.employments(signal), staleTime: 60_000, retry: false });
  const own = mine.data ?? [];
  const [ownId, setOwnId] = useState('');
  const current = ownId || (own.find((e) => e.isPrimary) ?? own[0])?.id;
  const search = useCallback(async (text: string, signal: AbortSignal): Promise<Option[]> => {
    const term = text.trim();
    if (term.length < 2) return [];
    if (all) return (await employeesApi.list({ search: term, limit: 15 }, signal)).items.map((r) => { companies.current.set(r.id, r.companyId); return { id: r.id, label: personName(r) || r.employeeNo, detail: r.employeeNo }; });
    return (await teamApi.members({ search: term, pageSize: 15 }, signal)).items.map((m) => ({ id: m.employmentId, label: m.name ?? m.employeeNo, detail: m.employeeNo }));
  }, [all]);
  const picker = (
    <>
      {others && <ComboBoxField label={t('atd.person')} help={t('atd.person.help')} search={search} value={chosen} onChange={setChosen} />}
      {!chosen && own.length > 1 && <SelectField label={t('atd.employment')} options={own.map((e) => ({ id: e.id, label: e.employeeNo }))} value={current ?? ''} onChange={setOwnId} />}
    </>
  );
  const companyId = chosen ? companies.current.get(chosen.id) : own.find((e) => e.id === current)?.companyId;
  return { employmentId: chosen?.id ?? current, ...(chosen || ownId ? { picked: chosen?.id ?? ownId } : {}), companyId, ready: !mine.isPending, picker };
}

/** The last twelve months, newest first. */
export function useMonth(): { month: string; from: string; to: string; picker: ReactNode } {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const today = useToday();
  const [y, m] = today.split('-').map(Number) as [number, number];
  const format = new Intl.DateTimeFormat(locale === 'ur' ? 'ur' : 'en', { month: 'long', year: 'numeric', timeZone: 'UTC' });
  const months = Array.from({ length: 12 }, (_, i) => new Date(Date.UTC(y, m - 1 - i, 1)));
  const [month, setMonth] = useState(today.slice(0, 7));
  const [my, mm] = month.split('-').map(Number) as [number, number];
  const picker = <SelectField label={t('atd.month')} options={months.map((d) => ({ id: d.toISOString().slice(0, 7), label: format.format(d) }))} value={month} onChange={setMonth} />;
  return { month, from: `${month}-01`, to: `${month}-${new Date(Date.UTC(my, mm, 0)).getUTCDate()}`, picker };
}

/** One stored sentence of an explanation in the person's language; coded values inside it (a day type, a duty kind) are translated too. */
export function useSentence(): (line: ExplanationLine) => string {
  const { t, server } = useText();
  return (line) => {
    const values = Object.fromEntries(Object.entries(line.params ?? {}).map(([k, v]) =>
      [k, typeof v === 'string' && v.startsWith('hrm.att.value.') ? server(v) ?? v : String(v)]));
    return server(line.key, values) ?? t('atd.why.unknown');
  };
}

export function Why({ lines }: { lines: ExplanationLine[] }) {
  const say = useSentence();
  return <ul className="erp-stack">{lines.map((l, i) => <li key={`${l.key}-${i}`}><bdi>{say(l)}</bdi></li>)}</ul>;
}

export function Frame({ title, intro, allowed, actions, children }: { title: string; intro: string; allowed: boolean; actions?: ReactNode; children: ReactNode }) {
  const { t } = useText();
  useDocumentTitle(title);
  return (
    <div className="erp-page">
      <PageHeader title={title} description={intro} {...(allowed && actions ? { actions } : {})} />
      {allowed ? <div className="erp-stack">{children}</div> : <EmptyState title={t('atd.denied')}>{t('atd.denied.body')}</EmptyState>}
    </div>
  );
}

/** Loading, permission-denied and error states of one query. */
export function Loaded<T>({ query, children }: { query: { isPending: boolean; isError: boolean; error: unknown; data: T | undefined; refetch: () => unknown }; children: (data: T) => ReactNode }) {
  const { t } = useText();
  const refusal = useRefusal();
  if (query.isError) {
    if (query.error instanceof ApiProblem && (query.error.status === 403 || query.error.status === 404)) return <EmptyState title={t('atd.denied')}>{t('atd.denied.body')}</EmptyState>;
    return <ErrorPanel title={t('atd.error.load')} message={refusal(query.error)} action={<Button onPress={() => { void query.refetch(); }}>{t('common.retry')}</Button>} />;
  }
  if (query.data === undefined) return <Skeleton lines={6} />;
  return <>{children(query.data)}</>;
}

/** A dialog that asks for a reason (and whatever else the caller adds) and sends it. */
export function ReasonDialog({ title, send, sending, error, ready = true, onClose, children }: {
  title: string; send: (reason: string) => void; sending: boolean; error: string | null; ready?: boolean; onClose: () => void; children?: ReactNode;
}) {
  const { t } = useText();
  const [reason, setReason] = useState('');
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('atd.cancel')}</Button>
        <Button variant="primary" isPending={sending} isDisabled={!ready || reason.trim() === ''} onPress={() => send(reason.trim())}>{t('atd.send')}</Button>
      </>}>
      {error && <p role="alert">{error}</p>}
      {children}
      <TextAreaField label={t('atd.reason')} isRequired value={reason} onChange={setReason} maxLength={500} />
    </Dialog>
  );
}
