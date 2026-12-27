// Two tabs of the audit page (slice S1.98): who looked at protected values (FR-KRN-AUD-02, the access log of S1.07), and whether the change history is complete (FR-KRN-AUD-03 and -05: the check of a range of
// days and the archived months). The page shows what the server found; it works nothing out.
import { useCallback, useState, type FormEvent } from 'react';
import { useSearchParams } from 'react-router';
import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, DateField, EmptyState, ErrorPanel, Skeleton, StatusChip, TextField, useToast, type Option } from '@erp/ui';
import { intlLocale, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { securityApi, type AccessLook, type AuditArchive, type ChainCheck, type LookFilters } from '../../api/security';
import { users } from '../../api/users';
import { useShell } from '../../shell/context';
import { Loaded, useFormats, useProblemText } from './ops-parts';
import { useChangeProblem, useNames } from './security-parts';
import { PersonPicker } from './users-parts';

const PAGE = 50;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const LOOKS = ['view', 'export', 'print'];
const PROBLEMS = ['row_changed', 'link_broken', 'anchor_mismatch', 'control_plane_mismatch', 'rows_missing', 'archive_unverified', 'file_changed', 'file_missing', 'count_mismatch', 'chain_start_mismatch'];
const asDate = (v: { toString: () => string } | null) => (v ? parseDate(v.toString()) : null);

/** A finding is a code, with what it is about after a colon: the code in plain words, the rest as the server wrote it. */
function useFinding() {
  const { t } = useText();
  return (finding: string) => { const [code = '', ...rest] = finding.split(':'); return { text: PROBLEMS.includes(code) ? t(`sec.problem.${code}` as MessageKey) : code, detail: rest.join(':').trim() }; };
}

// ---------------------------------------------------------------------- who looked

export function LooksTab() {
  const { t } = useText();
  const f = useFormats();
  const names = useNames();
  const [search] = useSearchParams();
  const start = { entityType: search.get('entityType') ?? undefined, entityId: search.get('entityId') ?? undefined };
  const [person, setPerson] = useState<Option | null>(null);
  const [unchosen, setUnchosen] = useState(false);
  const [told, setTold] = useState(false);
  const [round, setRound] = useState(0); // "Clear" takes the typed text away as well
  const { can } = useShell();
  // Somebody who has left has looked as well: whoever reads the user list finds every account here, others the active people (review S1.98 L6).
  const everybody = useCallback(async (text: string, signal: AbortSignal): Promise<Option[]> => (await users.list({ search: text.trim() || undefined, limit: 20 }, signal)).items
    .map((u) => ({ id: u.id, label: u.displayName, detail: u.status === 'active' ? u.username : t('sec.looks.notActive', { username: u.username }) })), [t]);
  const [table, setTable] = useState(start.entityType ?? '');
  const [record, setRecord] = useState(start.entityId ?? '');
  const [from, setFrom] = useState<CalendarDate | null>(null);
  const [to, setTo] = useState<CalendarDate | null>(null);
  const [applied, setApplied] = useState<LookFilters>(start);
  const wrong = record.trim() !== '' && !UUID.test(record.trim());
  const submit = (event: FormEvent) => {
    event.preventDefault();
    setTold(unchosen);
    if (wrong || unchosen) return;
    setApplied({ userId: person?.id, entityType: table.trim() || undefined, entityId: record.trim() || undefined, from: from ? `${from.toString()}T00:00:00Z` : undefined, to: to ? `${to.add({ days: 1 }).toString()}T00:00:00Z` : undefined });
  };
  const reset = () => { setPerson(null); setUnchosen(false); setTold(false); setRound(round + 1); setTable(''); setRecord(''); setFrom(null); setTo(null); setApplied({}); };
  const list = useInfiniteQuery({
    queryKey: ['aud', 'access-log', applied], queryFn: ({ pageParam, signal }) => securityApi.looks({ ...applied, cursor: pageParam, limit: PAGE }, signal), initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next ?? null, placeholderData: keepPreviousData, refetchOnMount: 'always',
  });
  const rows = list.data?.pages.flatMap((p) => p.items) ?? [];
  const problem = list.error instanceof ApiProblem ? list.error : null;
  return (
    <div className="erp-stack">
      <p>{t('sec.looks.intro')}</p>
      <form className="erp-filters" role="search" aria-label={t('audit.filters')} onSubmit={submit}>
        <PersonPicker key={round} label={t('sec.looks.who')} value={person} onChange={(o) => { setPerson(o); if (o) setUnchosen(false); }} onUnchosen={setUnchosen} error={unchosen && told ? t('sec.looks.choose') : null} {...(can('iam.users.read') ? { find: everybody } : {})} />
        <TextField label={t('audit.table')} help={t('sec.looks.table.help')} value={table} onChange={setTable} isCode />
        <TextField label={t('audit.record')} help={t('audit.record.help')} value={record} onChange={setRecord} isCode error={wrong ? t('audit.record.invalid') : null} />
        <DateField label={t('audit.from')} value={from} onChange={(v) => setFrom(asDate(v))} />
        <DateField label={t('audit.to')} value={to} onChange={(v) => setTo(asDate(v))} />
        <Button type="submit" variant="primary">{t('audit.search')}</Button>
        <Button variant="quiet" onPress={reset}>{t('rep.clear')}</Button>
      </form>
      {list.isPending ? <Skeleton lines={6} /> : list.isError && rows.length === 0 ? (
        <ErrorPanel message={problem?.status === 403 ? t('sec.allCompanies') : t('audit.loadError')} reference={problem?.reference ?? null}
          action={problem?.status === 403 ? undefined : <Button variant="primary" onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>} />
      ) : rows.length === 0 ? <EmptyState title={t(Object.values(applied).some((v) => v !== undefined) ? 'audit.noMatches' : 'sec.looks.none')}>{t(Object.values(applied).some((v) => v !== undefined) ? 'sec.looks.noMatches' : 'sec.looks.none.body')}</EmptyState> : (
        <>
          <table className="erp-table erp-table-stack" aria-label={t('audit.tab.looks')}>
            <thead><tr>
              <th scope="col">{t('rep.col.when')}</th><th scope="col">{t('sec.looks.who')}</th><th scope="col">{t('sec.looks.what')}</th><th scope="col">{t('sec.looks.where')}</th><th scope="col">{t('sec.looks.fields')}</th><th scope="col">{t('sec.looks.records')}</th>
            </tr></thead>
            <tbody>
              {rows.map((r) => (
                <tr key={r.id}>
                  <th scope="row">{f.when(r.occurredAt)}</th>
                  <td><Looker r={r} /></td>
                  <td>{LOOKS.includes(r.action) ? t(`sec.looks.action.${r.action}` as MessageKey) : r.action}</td>
                  <td><bdi>{names.table(r.entityType)}</bdi>{r.entityId && <div><bdi className="erp-code erp-small">{r.entityId}</bdi></div>}</td>
                  <td><bdi className="erp-small">{r.fields.map((x) => names.field(r.entityType, x)).join(', ')}</bdi></td>
                  <td>{r.rowCount === null ? '–' : f.int(r.rowCount)}</td>
                </tr>
              ))}
            </tbody>
          </table>
          {list.isError && <Banner tone="danger">{problem?.status === 403 ? t('sec.allCompanies') : t('audit.loadError')}</Banner>}
          <p className="erp-small erp-muted">{t('rep.shown', { count: f.int(rows.length) })}</p>
          {list.hasNextPage && <div><Button variant="secondary" isPending={list.isFetchingNextPage} onPress={() => { void list.fetchNextPage(); }}>{t('rep.more')}</Button></div>}
        </>
      )}
    </div>
  );
}

/** Who looked. A look from outside the company, by the vendor's support or by a connected system, must never read like one of the system's own (review S1.98 M1). */
function Looker({ r }: { r: AccessLook }) {
  const { t } = useText();
  if (r.actorKind === 'system') return <>{t('rep.system')}</>;
  if (r.actorName && r.actorKind === 'user') return <bdi>{r.actorName}</bdi>;
  if (r.actorName && (r.actorKind === 'support' || r.actorKind === 'api_client')) return <>{t(`sec.looks.by.${r.actorKind}`)} <bdi>{r.actorName}</bdi></>;
  return <>{t('sec.looks.by.unknown')} <bdi className="erp-code erp-small">{r.actorUserId}</bdi></>;
}

// ---------------------------------------------------------------------- is it complete

export function CompleteTab() {
  return <div className="erp-stack"><RangeCheck /><Archives /></div>;
}

function RangeCheck() {
  const { t } = useText();
  const refusal = useProblemText();
  const { writable } = useShell();
  const [from, setFrom] = useState<CalendarDate | null>(null);
  const [to, setTo] = useState<CalendarDate | null>(null);
  const check = useMutation({ mutationFn: (range: { from: string; to: string }) => securityApi.verify(range.from, range.to) });
  return (
    <section className="erp-stack" aria-labelledby="sec-complete">
      <h2 id="sec-complete" className="erp-h3">{t('sec.complete.title')}</h2>
      <p>{t('sec.complete.intro')}</p>
      {!writable ? <p className="erp-muted">{t('sec.complete.readOnly')}</p> : <form className="erp-filters" aria-label={t('sec.complete.title')} onSubmit={(e) => { e.preventDefault(); if (from && to) check.mutate({ from: from.toString(), to: to.toString() }); }}>
        <DateField label={t('sec.complete.from')} value={from} onChange={(v) => setFrom(asDate(v))} isRequired />
        <DateField label={t('sec.complete.to')} help={t('sec.complete.range')} value={to} onChange={(v) => setTo(asDate(v))} isRequired />
        <Button type="submit" variant="primary" isPending={check.isPending} isDisabled={!from || !to}>{t('sec.complete.check')}</Button>
      </form>}
      {check.isPending && <Skeleton lines={2} />}
      {check.isError && <Banner tone="danger">{check.error instanceof ApiProblem && check.error.status === 403 ? t('sec.allCompanies') : refusal(check.error)}</Banner>}
      {check.isSuccess && <Result r={check.data} />}
    </section>
  );
}

function Result({ r }: { r: ChainCheck }) {
  const { t } = useText();
  const f = useFormats();
  const finding = useFinding();
  const values = { rows: f.int(r.rowsChecked), from: f.day(r.from), to: f.day(r.to) };
  return (
    <div className="erp-stack">
      <Banner tone={r.intact ? 'success' : 'danger'} title={t(r.intact ? 'sec.complete.whole' : 'sec.complete.broken')}>
        {t(r.intact ? 'sec.complete.whole.body' : 'sec.complete.broken.body', values)}
      </Banner>
      {!r.intact && r.brokenAt && <p>{t('sec.complete.first', { when: f.when(r.brokenAt) })} {r.brokenRowId && <bdi className="erp-code erp-small">{r.brokenRowId}</bdi>}</p>}
      {r.findings.length > 0 && <ul>{r.findings.map((x, i) => { const { text, detail } = finding(x); return <li key={i}>{text}{detail && <> <bdi dir="ltr" className="erp-small erp-muted">{detail}</bdi></>}</li>; })}</ul>}
      <p className="erp-small erp-muted">{t(r.controlPlaneCompared ? 'sec.complete.compared' : 'sec.complete.notCompared')}</p>
    </div>
  );
}

function Archives() {
  const { t } = useText();
  const { locale, numbers } = useLocaleSettings();
  const f = useFormats();
  const { writable } = useShell();
  const toast = useToast();
  const client = useQueryClient();
  const refusal = useChangeProblem();
  const finding = useFinding();
  const [refused, setRefused] = useState<string | null>(null);
  const key = ['aud', 'archives'];
  const query = useQuery({ queryKey: key, queryFn: ({ signal }) => securityApi.archives(signal), refetchOnMount: 'always' });
  const check = useMutation({
    mutationFn: (a: AuditArchive) => securityApi.verifyArchive(a.id),
    onSuccess: (r) => { setRefused(null); if (r.ok) toast.success(t('sec.archive.ok', { rows: f.int(r.rowsChecked) })); else toast.error(t('sec.archive.bad')); },
    onError: (e) => setRefused(refusal(e)),
    onSettled: () => client.invalidateQueries({ queryKey: key }),
  });
  const months = new Intl.DateTimeFormat(intlLocale(locale === 'ur' ? 'ur' : 'en', numbers), { month: 'long', year: 'numeric', timeZone: 'UTC' });
  const month = (a: AuditArchive) => months.format(new Date(`${a.month}T00:00:00Z`));
  const log = (a: AuditArchive) => t(a.table === 'access_log' ? 'sec.archive.looks' : 'sec.archive.changes');
  const state = (a: AuditArchive) => (a.verification?.ok === false ? 'bad' : a.verifiedAt ? 'good' : 'new');
  return (
    <section className="erp-stack" aria-labelledby="sec-archives">
      <h2 id="sec-archives" className="erp-h3">{t('sec.archive.title')}</h2>
      <p>{t('sec.archive.intro')}</p>
      {refused && <Banner tone="danger">{refused}</Banner>}
      <Loaded query={query} denied={t('sec.allCompanies')}>{(items) => items.length === 0 ? <EmptyState title={t('sec.archive.none')}>{t('sec.archive.none.body')}</EmptyState> : (
        <table className="erp-table erp-table-stack" aria-labelledby="sec-archives">
          <thead><tr>
            <th scope="col">{t('sec.archive.month')}</th><th scope="col">{t('sec.archive.log')}</th><th scope="col">{t('sec.archive.rows')}</th><th scope="col">{t('sec.archive.made')}</th><th scope="col">{t('sec.archive.state')}</th><th scope="col">{t('sec.archive.live')}</th>
            {writable && <th scope="col"><span className="erp-visually-hidden">{t('sec.actions')}</span></th>}
          </tr></thead>
          <tbody>
            {items.map((a) => (
              <tr key={a.id}>
                <th scope="row">{month(a)}</th><td>{log(a)}</td><td>{f.int(a.rows)}</td><td>{f.when(a.archivedAt)}</td>
                <td>
                  <StatusChip status={state(a) === 'good' ? 'approved' : state(a) === 'bad' ? 'rejected' : 'pending'} label={t(`sec.archive.state.${state(a)}` as MessageKey)} />
                  {a.verifiedAt && <div className="erp-small erp-muted">{f.when(a.verifiedAt)}</div>}
                  {(a.verification?.problems ?? []).map((p) => <div key={p} className="erp-small">{finding(p).text}</div>)}
                </td>
                <td>{a.droppedAt ? t('sec.archive.removed', { date: f.day(a.droppedAt) }) : t('sec.archive.still')}</td>
                {writable && <td><Button variant="quiet" aria-label={`${t('sec.archive.check')}: ${log(a)}, ${month(a)}`} isPending={check.isPending && check.variables?.id === a.id} isDisabled={check.isPending} onPress={() => check.mutate(a)}>{t('sec.archive.check')}</Button></td>}
              </tr>
            ))}
          </tbody>
        </table>
      )}</Loaded>
    </section>
  );
}
