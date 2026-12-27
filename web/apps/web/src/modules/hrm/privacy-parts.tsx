// What the privacy pages share (slice S1.89 part b; FR-ADM-SEC-06, FR-HRM-PRV-04): how they read (memory only, while on show), a refusal in the server's words, and the plan of an erasure in plain words: what goes,
// what stays, why and until when. The names of the kinds of data and the reasons are the server's texts.
import type { ReactNode } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Button, ErrorPanel, Link, ScrollRegion, StatusChip, useToast, type Status } from '@erp/ui';
import { formatDate, formatDateTime, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, CANCELLED } from '../../api/client';
import type { PlanItem, PlannedSubject, RequestStatus } from '../../api/privacy';
import { salaryApi } from '../../api/salary';
import { useShell } from '../../shell/context';
import './privacy-messages';
import './cases.css';

export const PRIVACY_PATH = '/people/privacy';
export const PRIVACY_KEY = ['hrm', 'privacy'];
/** What is read about a person is forgotten as soon as it is off the screen, is never stored in the browser and is not read again behind the reader's back. */
export const CONFIDENTIAL = { gcTime: 0, staleTime: Infinity, retry: false, refetchOnWindowFocus: false, refetchOnReconnect: false } as const;
/** Kinds of data whose number of records is not shown to anybody here: that there is a case about somebody is for its team only (BR-14). */
const UNCOUNTED = ['cases'];
const SHARED_REASONS = ['privacy.refused.case_open', 'privacy.refused.kept_records_retention'];
/** It waits for records of another kind. Such a line reads the same whichever kind it is: one sentence and no day (R-2811). */
const waits = (i: Pick<PlanItem, 'reason' | 'until'>) => !!i.until || SHARED_REASONS.includes(i.reason ?? '');

export function usePrivacyFormat() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const { t, server } = useText();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    lang,
    day: (iso: string | null | undefined) => (iso ? formatDate(`${iso}T12:00:00Z`, lang, timeZone, numbers) : ''),
    when: (at: string | null | undefined) => (at ? formatDateTime(at, lang, timeZone, numbers) : ''),
    count: (n: number) => formatInteger(n, numbers),
    category: (code: string) => server(`privacy.category.${code}`) ?? code,
    /** Why something stays. What waits for records of another kind is always told in the same words, whichever kind it is: naming it would say that there is a case about somebody (BR-14, R-2811). */
    why: (i: Pick<PlanItem, 'reason' | 'until'>) => (waits(i) ? t('prv.reason.linked') : i.reason ? server(i.reason) ?? t('prv.reason.unknown') : ''),
    reason: (key: string) => server(key) ?? t('prv.reason.unknown'),
  };
}

const unclear = (e: unknown) => !(e instanceof ApiProblem) || e.status === 0 || e.status >= 500;

/** A refusal in the server's words. For a step that changes something (`change`), no answer or an unexpected one never means that nothing was done: the page says that it is not known (R-2810). */
export function usePrivacyRefusal(): (error: unknown, change?: boolean) => string {
  const { t, server } = useText();
  return (e, change = false) => {
    if (e instanceof ApiProblem && e.key === CANCELLED) return t(CANCELLED);
    if (change && unclear(e)) return t('prv.unsure');
    if (!(e instanceof ApiProblem)) return t('prv.error');
    if (e.status === 0) return t('prv.offline');
    if (e.status === 404) return t('prv.gone');
    return server(Object.values(e.fieldErrors)[0]?.[0] ?? e.key) ?? t('prv.error');
  };
}

/** After a step that failed, whatever the reason, the page is read again; when it turns out to be through (`settled`), the page says so, because the dialog with the refusal is gone. */
export function useReadAgain() {
  const { t } = useText();
  const toast = useToast();
  const client = useQueryClient();
  return async <T,>(e: unknown, key?: string[], settled?: (now: T) => boolean) => {
    if (e instanceof ApiProblem && e.key === CANCELLED) return;
    await client.invalidateQueries({ queryKey: PRIVACY_KEY });
    const now = key && client.getQueryData<T>([...PRIVACY_KEY, ...key]);
    if (now && settled?.(now)) toast.info(t('prv.settled'));
  };
}

export function PrivacyProblem({ error, retry }: { error: unknown; retry: () => void }) {
  const { t } = useText();
  const refusal = usePrivacyRefusal();
  const final = error instanceof ApiProblem && (error.status === 403 || error.status === 404);
  return <ErrorPanel title={t('prv.loadError')} message={refusal(error)} reference={error instanceof ApiProblem ? error.reference : null} action={final ? undefined : <Button onPress={retry}>{t('common.retry')}</Button>} />;
}

const TONE: Record<RequestStatus, Status> = { submitted: 'pending', approved: 'approved', rejected: 'rejected', completed: 'active', cancelled: 'inactive', expired: 'inactive' };
export function RequestChip({ status }: { status: RequestStatus }) {
  const { t } = useText();
  return <StatusChip status={TONE[status]} label={t(`prv.status.${status}` as MessageKey)} />;
}

export const BackLink = () => { const { t } = useText(); return <Link href={PRIVACY_PATH}>{t('prv.back')}</Link>; };

/** The names behind the requests of a page, as far as this person may read them. */
export function useNames(employments: (string | null)[]) {
  const { can } = useShell();
  const wanted = [...new Set(employments.filter((x): x is string => !!x))].sort().slice(0, 100);
  const people = useQuery({ queryKey: [...PRIVACY_KEY, 'names', wanted], queryFn: async ({ signal }) => (await salaryApi.people(wanted, signal)).items, enabled: wanted.length > 0 && can('hrm.employments.read'), ...CONFIDENTIAL });
  return (employment: string | null) => {
    const row = people.data?.find((x) => x.id === employment);
    return row ? [[row.person?.firstName, row.person?.middleName, row.person?.lastName].filter(Boolean).join(' '), row.employeeNo].filter(Boolean).join(' · ') : '';
  };
}

const ORDER = ['allowed', 'refused', 'kept', 'nothing'];
const CHIP: Record<string, Status> = { allowed: 'blocked', refused: 'on_hold', kept: 'info', nothing: 'inactive' };

/** The words for what an erasure does with one kind of data. */
export function fateOf(i: Pick<PlanItem, 'outcome' | 'action'>): MessageKey {
  if (i.outcome === 'allowed') return i.action === 'anonymise' ? 'prv.fate.anonymise' : 'prv.fate.erase';
  return `prv.fate.${i.outcome}` as MessageKey;
}

/** The whole plan of an erasure, what goes first; each line says why it stays, until when, and what to be careful about. */
export function PlanTable({ items, label }: { items: PlanItem[]; label: string }) {
  const { t } = useText();
  const f = usePrivacyFormat();
  // What always stays, but of which there is nothing about this person, is said to be nothing; a kind whose number is not shown keeps its words, whatever there is.
  const told = items.map((i) => (i.outcome === 'kept' && i.records === 0 && !UNCOUNTED.includes(i.category) ? { ...i, outcome: 'nothing', reason: null } : i));
  const rows = told.sort((a, b) => ORDER.indexOf(a.outcome) - ORDER.indexOf(b.outcome));
  return (
    <Facts label={label} head={[t('prv.col.data'), t('prv.col.records'), t('prv.col.fate'), t('prv.col.why')]}>
      {rows.map((i) => (
        <tr key={i.category}>
          <th scope="row">{f.category(i.category)}</th>
          <td>{i.records === null || UNCOUNTED.includes(i.category) ? t('prv.uncounted') : f.count(i.records)}</td>
          <td><StatusChip status={CHIP[i.outcome] ?? 'info'} label={t(fateOf(i))} /></td>
          <td>
            {f.why(i) && <div>{f.why(i)}</div>}
            {i.outcome === 'refused' && i.retainUntil && !waits(i) && <div>{t('prv.until', { day: f.day(i.retainUntil) })}</div>}
            {i.warnings.map((w) => <div key={w} className="erp-muted">{f.reason(w)}</div>)}
          </td>
        </tr>))}
    </Facts>
  );
}

export function Facts({ label, head, children }: { label: string; head: string[]; children: ReactNode }) {
  return (
    <ScrollRegion label={label}>
      <table className="erp-table erp-table-stack">
        <caption className="erp-visually-hidden">{label}</caption>
        <thead><tr>{head.map((h) => <th key={h} scope="col">{h}</th>)}</tr></thead>
        <tbody>{children}</tbody>
      </table>
    </ScrollRegion>
  );
}

/** What a request says it will do: the plan of one person, or of many people added up (a retention run), or where the records of a copy are. */
export function StoredPlan({ subjects }: { subjects: PlannedSubject[] }) {
  const { t } = useText();
  const f = usePrivacyFormat();
  const one = subjects.length === 1 ? subjects[0] : undefined;
  if (one?.holdings) {
    return (
      <Facts label={t('prv.plan.copy')} head={[t('prv.col.data'), t('prv.col.records')]}>
        {one.holdings.filter((h) => !UNCOUNTED.includes(h.category)).map((h) => <tr key={h.category}><th scope="row">{f.category(h.category)}</th><td>{f.count(h.records ?? 0)}</td></tr>)}
        {/* The same line for everybody, whatever the server answered (R-2811). */}
        {UNCOUNTED.map((c) => <tr key={c}><th scope="row">{f.category(c)}</th><td>{t('prv.uncounted')}</td></tr>)}
      </Facts>
    );
  }
  if (one) return <PlanTable items={one.items ?? []} label={t('prv.plan')} />;
  const going = new Map<string, { item: PlanItem; people: number; records: number }>();
  for (const i of subjects.flatMap((s) => s.items ?? []).filter((x) => x.outcome === 'allowed')) {
    const sum = going.get(i.category) ?? { item: i, people: 0, records: 0 };
    going.set(i.category, { item: i, people: sum.people + 1, records: sum.records + (i.records ?? 0) });
  }
  return (
    <div className="erp-stack">
      <p>{t('prv.plan.people', { count: f.count(subjects.length) })}</p>
      <Facts label={t('prv.plan')} head={[t('prv.col.data'), t('prv.col.people'), t('prv.col.records'), t('prv.col.fate')]}>
        {[...going.values()].map((g) => (
          <tr key={g.item.category}><th scope="row">{f.category(g.item.category)}</th><td>{f.count(g.people)}</td><td>{f.count(g.records)}</td><td><StatusChip status="blocked" label={t(fateOf(g.item))} /></td></tr>))}
      </Facts>
      <details><summary>{t('prv.plan.who')}</summary><p><bdi>{subjects.map((s) => s.personNo).join(', ')}</bdi></p></details>
    </div>
  );
}

/** Hands a file to the browser's own save; the object address is dropped at once. */
export function save(blob: Blob, name: string): void {
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = name;
  document.body.appendChild(link);
  link.click();
  link.remove();
  URL.revokeObjectURL(url);
}
