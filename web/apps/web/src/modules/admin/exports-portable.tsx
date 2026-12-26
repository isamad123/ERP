// A complete copy of the customer's data to leave or move with (S1.74d3; FR-ADM-DAT-09, R-1518, R-1604): asked with a reason, approved by a second person, started by the person who asked and
// downloaded by nobody else. The page also works while the licence is read-only or locked, as an exit must: it reads the waiting request at the copy's own address. The copy holds what the asker may
// read (R-1604), so a finished one says what it does not hold before the files are offered. Each part has its checksum, so a damaged copy is noticed.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, PageHeader, ScrollRegion, StatusChip, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import en from '@erp/i18n/messages/exports-admin.en.json';
import { portableApi, type PortableExport, type PortableWaiting } from '../../api/exports-admin';
import { useShell } from '../../shell/context';
import { KB, Loaded, useFormats, useProblemText } from './ops-parts';
import { ReasonDialog } from './users-parts';
import './exports-admin-messages';
import './configure.css';

const KEY = ['itg', 'portable-exports'];
const CHIP = { approved: 'info', queued: 'pending', running: 'pending', done: 'approved', failed: 'rejected', expired: 'inactive' } as const;
const UNREADABLE = 'not_readable_by_requester';
/** An area or reason of a later release may have no text yet: its code is shown. */
const hasText = (key: string): key is MessageKey => key in en;
const working = (rows: PortableExport[] | undefined) => rows?.some((r) => r.status === 'queued' || r.status === 'running') ?? false;

export default function PortableScreen() {
  const { t, server } = useText();
  const { can } = useShell();
  const toast = useToast();
  const client = useQueryClient();
  useDocumentTitle(t('port.title'));
  const allowed = can('itg.portable_exports.manage');
  const [open, setOpen] = useState<'ask' | PortableWaiting | null>(null);
  const list = useQuery({ queryKey: KEY, queryFn: portableApi.list, refetchOnMount: 'always', enabled: allowed, refetchInterval: (q) => (working(q.state.data) ? 5_000 : false) });
  const waiting = useQuery({ queryKey: [...KEY, 'waiting'], queryFn: portableApi.waiting, refetchOnMount: 'always', enabled: allowed });
  const reload = () => client.invalidateQueries({ queryKey: KEY });
  return (
    <div className="erp-page">
      <PageHeader title={t('port.title')} description={t('port.description')} actions={allowed && waiting.data?.length === 0 ? <Button variant="primary" onPress={() => setOpen('ask')}>{t('port.ask')}</Button> : undefined} />
      {!allowed ? <Banner tone="danger">{t('ops.denied')}</Banner> : (
        <div className="erp-stack">
          <Banner tone="warning">{t('port.warning')}</Banner>
          <Loaded query={waiting}>{(rows) => <>{rows.map((c) => (c.mine ? <Banner key={c.requestId} tone="info">{t('port.waiting')}</Banner> : (
            <div key={c.requestId} className="erp-card erp-config-card">
              <p>{t('port.decide', { name: c.requestedByName ?? '–' })}</p>
              {c.reason && <p><bdi>{c.reason}</bdi></p>}
              {c.canApprove ? <div><Button variant="primary" onPress={() => setOpen(c)}>{t('port.approve')}</Button></div> : c.approveProblem && <p className="erp-muted">{server(c.approveProblem) ?? t('ops.error.generic')}</p>}
            </div>
          )))}</>}</Loaded>
          <Loaded query={list}>{(rows) => (rows.length === 0 ? <EmptyState title={t('port.empty')}>{t('port.empty.body')}</EmptyState> : <>{rows.map((r) => <Copy key={r.id} copy={r} reload={reload} />)}</>)}</Loaded>
        </div>
      )}
      {open === 'ask' && (
        <ReasonDialog isOpen title={t('port.ask')} effect={t('port.ask.effect')} confirmLabel={t('port.ask.confirm')} onClose={() => setOpen(null)}
          onConfirm={async (reason) => { await portableApi.ask(reason); await reload(); toast.success(t('port.asked')); }} />
      )}
      {open !== null && open !== 'ask' && (
        <ReasonDialog isOpen title={t('port.approve')} effect={t('port.approve.effect', { name: open.requestedByName ?? '–' })} confirmLabel={t('port.approve')} onClose={() => setOpen(null)}
          onConfirm={async (reason) => { await portableApi.approve(open.requestId, reason); await reload(); toast.success(t('port.approved')); }} />
      )}
    </div>
  );
}

function Copy({ copy: c, reload }: { copy: PortableExport; reload: () => Promise<void> }) {
  const { t, server } = useText();
  const { me } = useShell();
  const f = useFormats();
  const problemText = useProblemText();
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  const own = c.requestedBy === me.userId;
  const run = async (work: () => Promise<unknown>) => {
    setBusy(true);
    setFailure(null);
    try { await work(); } catch (error) { setFailure(problemText(error)); } finally { setBusy(false); }
  };
  return (
    <article className="erp-card erp-config-card" aria-label={t('port.of', { when: f.when(c.createdAt) })}>
      <span className="erp-row erp-wrap"><h2 className="erp-h3">{t('port.of', { when: f.when(c.createdAt) })}</h2><StatusChip status={CHIP[c.status]} label={t(`port.state.${c.status}`)} /></span>
      <p><bdi>{c.reason}</bdi></p>
      {c.errorKey && <Banner tone="danger">{server(c.errorKey) ?? c.errorKey}</Banner>}
      {failure && <Banner tone="danger">{failure}</Banner>}
      {c.status === 'approved' && (own ? <div><Button variant="primary" isPending={busy} onPress={() => { void run(async () => { await portableApi.start(c.id); await reload(); }); }}>{t('port.start')}</Button></div> : <p className="erp-muted">{t('port.start.other')}</p>)}
      {c.status === 'done' && (
        <>
          <p>{t('port.until', { when: f.when(c.expiresAt) })}{!own && <> {t('port.download.other')}</>}</p>
          <LeftOut rows={c.leftOut} />
          {own && <Banner tone="info">{t('port.keep')}</Banner>}
          <ScrollRegion className="erp-table-scroll" label={t('port.parts')}>
            <table className="erp-table erp-table-stack" aria-label={t('port.parts')}>
              <thead><tr><th scope="col">{t('port.file')}</th><th scope="col">{t('port.size')}</th><th scope="col">{t('port.checksum')}</th><th scope="col"><span className="erp-visually-hidden">{t('port.download')}</span></th></tr></thead>
              <tbody>
                {c.parts.map((p) => (
                  <tr key={p.number}>
                    <th scope="row"><bdi dir="ltr" className="erp-code">{p.name}</bdi></th><td>{t('port.mb', { size: f.decimal(p.size / KB / KB) })}</td><td><bdi dir="ltr" className="erp-code">{p.sha256}</bdi></td>
                    <td>{own && <Button variant="secondary" isDisabled={busy} aria-label={t('port.download.aria', { name: p.name })} onPress={() => { void run(() => portableApi.download(c.id, p)); }}>{t('port.download')}</Button>}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
          {c.manifestSha256 && <p className="erp-small erp-muted">{t('port.manifest')} <bdi dir="ltr" className="erp-code">{c.manifestSha256}</bdi></p>}
        </>
      )}
    </article>
  );
}

/** What the copy does not hold: first what the asker had no right to read, as a warning; then what stays out of every copy. */
function LeftOut({ rows }: { rows: PortableExport['leftOut'] }) {
  const { t } = useText();
  const name = (area: string) => { const key = `port.area.${area}`; return hasText(key) ? t(key) : area; };
  const why = (reason: string) => { const key = `port.reason.${reason}`; return hasText(key) ? t(key) : reason; };
  const of = (reason: string) => rows.filter((r) => r.reason === reason);
  const others = [...new Set(rows.map((r) => r.reason))].filter((r) => r !== UNREADABLE);
  return (
    <>
      {rows.some((r) => r.reason === UNREADABLE) && <Banner tone="warning" title={t('port.left.warning')}><ul>{of(UNREADABLE).map((r) => <li key={r.area}>{t(r.whole ? 'port.left.whole' : 'port.left.part', { area: name(r.area) })}</li>)}</ul></Banner>}
      {others.length > 0 && <details><summary>{t('port.left')}</summary><dl className="erp-num-facts">{others.map((r) => <div key={r}><dt>{why(r)}</dt><dd>{of(r).map((x) => name(x.area)).join(' · ')}</dd></div>)}</dl></details>}
    </>
  );
}
