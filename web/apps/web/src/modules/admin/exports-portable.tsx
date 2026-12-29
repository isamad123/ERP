// A complete copy of the customer's data to leave or move with (S1.74d3; FR-ADM-DAT-09, R-1518, R-1604): asked with a reason, approved by a second person, started by the person who asked and
// downloaded by nobody else. The page also works while the licence is read-only or locked, as an exit must: it reads the waiting request at the copy's own address. The copy holds what the asker may
// read (R-1604), so a finished one says what it does not hold before the files are offered. Each part has its checksum, so a damaged copy is noticed.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, EmptyState, PageHeader, ScrollRegion, SelectField, StatusChip, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { portableApi, type CopyRights, type PortableClosing, type PortableExport, type PortableWaiting } from '../../api/exports-admin';
import { nameOf } from '../../api/workflow';
import { useShell } from '../../shell/context';
import { partText } from './exports-areas';
import { KB, Loaded, useFormats, useProblemText } from './ops-parts';
import { ReasonDialog } from './users-parts';
import './configure.css';

const KEY = ['itg', 'portable-exports'];
const CHIP = { approved: 'info', queued: 'pending', running: 'pending', done: 'approved', failed: 'rejected', expired: 'inactive' } as const;
const UNREADABLE = 'not_readable_by_requester';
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
  const closing = useQuery({ queryKey: [...KEY, 'closing'], queryFn: portableApi.closing, refetchOnMount: 'always', enabled: allowed });
  const reload = () => client.invalidateQueries({ queryKey: KEY });
  return (
    <div className="erp-page">
      <PageHeader title={t('port.title')} description={t('port.description')} actions={allowed && waiting.data?.length === 0 ? <Button variant="primary" onPress={() => setOpen('ask')}>{t('port.ask')}</Button> : undefined} />
      {!allowed ? <Banner tone="danger">{t('ops.denied')}</Banner> : (
        <div className="erp-stack">
          <Loaded query={closing}>{(x) => (x.closed ? <><Closing closing={x} reload={reload} />{x.canState && <Rights />}</> : null)}</Loaded>
          <Banner tone="warning">{t('port.warning')}</Banner>
          <Loaded query={waiting}>{(rows) => <>{rows.map((c) => (c.mine ? <Banner key={c.requestId} tone="info">{t('port.waiting')}</Banner> : (
            <div key={c.requestId} className="erp-card erp-config-card">
              <p>{t('port.decide', { name: c.requestedByName ?? '–' })}</p>
              {c.reason && <p><bdi>{c.reason}</bdi></p>}
              {c.canApprove ? <div><Button variant="primary" onPress={() => setOpen(c)}>{t('port.approve')}</Button></div> : c.approveProblem && <p className="erp-muted">{server(c.approveProblem) ?? t('ops.error.generic')}</p>}
            </div>
          )))}</>}</Loaded>
          <Loaded query={list}>{(rows) => (rows.length === 0 ? <EmptyState title={t('port.empty')}>{t('port.empty.body')}</EmptyState> : <>{rows.map((r) => <Copy key={r.id} copy={r} closing={closing.data} reload={reload} />)}</>)}</Loaded>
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

/** The customer is closed (G19, R-3374): what happens when, and the one thing they are asked: is the copy with you, or is none wanted. */
function Closing({ closing: x, reload }: { closing: PortableClosing; reload: () => Promise<void> }) {
  const { t } = useText();
  const f = useFormats();
  const toast = useToast();
  const [open, setOpen] = useState(false);
  return (
    <section className="erp-card erp-config-card" aria-label={t('port.close.title')}>
      <h2 className="erp-h3">{t('port.close.title')}</h2>
      <p>{t('port.close.body', { when: f.when(x.closedAt) })}</p>
      {x.canState ? <p>{t('port.close.day', { day: f.day(x.notBefore) })}</p> : <Banner tone="warning">{t('port.close.begun')}</Banner>}
      {x.state && <Banner tone="info">{t(`port.close.${x.state}`, { name: x.statedBy ?? '–', when: f.when(x.statedAt) })}{x.canState && <> {t('port.close.change')}</>}</Banner>}
      {x.canState && x.state !== 'received' && <p>{t('port.close.how')}</p>}
      {x.canState && x.state !== 'declined' && <div><Button variant="secondary" onPress={() => setOpen(true)}>{t('port.close.decline')}</Button></div>}
      <ReasonDialog isOpen={open} danger title={t('port.close.decline')} effect={t('port.close.decline.effect', { day: f.day(x.notBefore) })} confirmLabel={t('port.close.decline')} onClose={() => setOpen(false)}
        onConfirm={async (reason) => { await portableApi.declined(reason); await reload(); toast.success(t('port.close.said')); }} />
    </section>
  );
}

/** Who makes the full copy (G19, R-3724): the pages for users and approvals of a closed customer do not open, so the one thing a copy needs of them is here. */
function Rights() {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const toast = useToast();
  const client = useQueryClient();
  const [open, setOpen] = useState<'give' | CopyRights['waiting'][number] | null>(null);
  const [f, setF] = useState({ user: '', role: '' });
  const query = useQuery({ queryKey: [...KEY, 'rights'], queryFn: portableApi.rights, refetchOnMount: 'always' });
  const after = async (text: string) => { await client.invalidateQueries({ queryKey: [...KEY, 'rights'] }); toast.success(text); };
  const line = (w: CopyRights['waiting'][number]) => t('port.rights.waiting', { role: nameOf(w.role, locale), person: nameOf(w.person, locale), name: w.requestedByName ?? '–' });
  return (
    <Loaded query={query}>{(x) => (x.mayGive || x.waiting.length > 0) && (
      <section className="erp-card erp-config-card" aria-label={t('port.rights')}>
        <h2 className="erp-h3">{t('port.rights')}</h2>
        <p>{t('port.rights.body')}</p>
        {x.waiting.map((w) => (
          <div key={w.requestId}><p><bdi>{line(w)}</bdi></p>
            {w.mine ? <p className="erp-muted">{t('port.waiting')}</p> : w.canApprove ? <Button variant="primary" onPress={() => setOpen(w)}>{t('port.approve')}</Button> : w.approveProblem && <p className="erp-muted">{server(w.approveProblem) ?? t('ops.error.generic')}</p>}
          </div>
        ))}
        {x.mayGive && <div><Button variant="secondary" onPress={() => setOpen('give')}>{t('port.rights.give')}</Button></div>}
        {open === 'give' && (
          <ReasonDialog isOpen title={t('port.rights.give')} effect={t('port.rights.body')} confirmLabel={t('port.rights.give')} isDisabled={!f.user.trim() || !f.role} onClose={() => setOpen(null)}
            onConfirm={async (reason) => { const { outcome } = await portableApi.give(f.user.trim(), f.role, reason); await after(t(outcome === 'pending' ? 'port.asked' : 'port.close.said')); }}>
            <TextField label={t('port.rights.person')} value={f.user} onChange={(user) => setF({ ...f, user })} isRequired isCode autoComplete="off" />
            <SelectField label={t('port.rights.role')} value={f.role} onChange={(role) => setF({ ...f, role })} isRequired options={x.roles.map((r) => ({ id: r.id, label: nameOf(r.name, locale) }))} />
          </ReasonDialog>
        )}
        {open !== null && open !== 'give' && (
          <ReasonDialog isOpen title={t('port.approve')} effect={line(open)} confirmLabel={t('port.approve')} onClose={() => setOpen(null)} onConfirm={async (reason) => { await portableApi.approveRight(open.requestId, reason); await after(t('port.approved')); }} />
        )}
      </section>
    )}</Loaded>
  );
}

function Copy({ copy: c, closing, reload }: { copy: PortableExport; closing: PortableClosing | undefined; reload: () => Promise<void> }) {
  const { t, server } = useText();
  const { me } = useShell();
  const f = useFormats();
  const problemText = useProblemText();
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  const [have, setHave] = useState(false);
  const receivable = closing?.canState === true && closing.receivable.includes(c.id) ? closing : null;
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
          <Files files={c.files} />
          {own && <Banner tone="info">{t('port.keep')}</Banner>}
          <ScrollRegion className="erp-table-scroll" label={t('port.parts')}>
            <table className="erp-table erp-table-stack" aria-label={t('port.parts')}>
              <thead><tr><th scope="col">{t('port.file')}</th><th scope="col">{t('port.size')}</th><th scope="col">{t('port.checksum')}</th><th scope="col"><span className="erp-visually-hidden">{t('port.download')}</span></th></tr></thead>
              <tbody>
                {c.parts.map((p) => (
                  <tr key={p.number}>
                    <th scope="row"><bdi dir="ltr" className="erp-code">{p.name}</bdi></th><td>{t('port.mb', { size: f.decimal(p.size / KB / KB) })}</td><td><bdi dir="ltr" className="erp-code">{p.sha256}</bdi></td>
                    <td>{own && <Button variant="secondary" isDisabled={busy} aria-label={t('port.download.aria', { name: p.name })} onPress={() => { void run(async () => { await portableApi.download(c.id, p); await reload(); }); }}>{t('port.download')}</Button>}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
          {c.manifestSha256 && <p className="erp-small erp-muted">{t('port.manifest')} <bdi dir="ltr" className="erp-code">{c.manifestSha256}</bdi></p>}
        </>
      )}
      {receivable && <div><Button variant="primary" onPress={() => setHave(true)}>{t('port.close.have')}</Button></div>}
      {have && receivable && <HaveIt copy={c} closing={receivable} onClose={() => setHave(false)} reload={reload} />}
    </article>
  );
}

/** What the copy does not hold: first what the asker had no right to read, as a warning; then what stays out of every copy. */
function LeftOut({ rows }: { rows: PortableExport['leftOut'] }) {
  const { t } = useText();
  const name = (area: string) => partText(t, 'area', area);
  const why = (reason: string) => partText(t, 'reason', reason);
  const of = (reason: string) => rows.filter((r) => r.reason === reason);
  const others = [...new Set(rows.map((r) => r.reason))].filter((r) => r !== UNREADABLE);
  return (
    <>
      {rows.some((r) => r.reason === UNREADABLE) && <Banner tone="warning" title={t('port.left.warning')}><ul>{of(UNREADABLE).map((r) => <li key={r.area}>{t(r.whole ? 'port.left.whole' : 'port.left.part', { area: name(r.area) })}</li>)}</ul></Banner>}
      {others.length > 0 && <details><summary>{t('port.left')}</summary><dl className="erp-num-facts">{others.map((r) => <div key={r}><dt>{why(r)}</dt><dd>{of(r).map((x) => name(x.area)).join(' · ')}</dd></div>)}</dl></details>}
    </>
  );
}

/** "We have this copy": said for the company, after reading once more what the copy does not hold. */
function HaveIt({ copy: c, closing, reload, onClose }: { copy: PortableExport; closing: PortableClosing; reload: () => Promise<void>; onClose: () => void }) {
  const { t } = useText();
  const f = useFormats();
  const toast = useToast();
  const problemText = useProblemText();
  const [read, setRead] = useState(false);
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  const say = async () => {
    setBusy(true);
    setFailure(null);
    try {
      await portableApi.received(c.id, read);
      toast.success(t('port.close.said'));
      onClose();
    } catch (error) { setFailure(problemText(error)); } finally { setBusy(false); await reload(); }
  };
  return (
    <Dialog role="alertdialog" title={t('port.close.have')} isOpen onOpenChange={(open) => { if (!open && !busy) onClose(); }}
      actions={() => <><Button variant="secondary" isDisabled={busy} onPress={onClose}>{t('common.cancel')}</Button><Button variant="primary" isPending={busy} isDisabled={!read} onPress={() => { void say(); }}>{t('port.close.have')}</Button></>}>
      <div className="erp-stack">
        {failure && <Banner tone="danger">{failure}</Banner>}
        <p>{t('port.close.have.effect', { day: f.day(closing.notBefore) })}</p>
        <LeftOut rows={c.leftOut} />
        <Files files={c.files} />
        <CheckboxField label={t('port.close.read')} isSelected={read} onChange={setRead} />
      </div>
    </Dialog>
  );
}

/** The attached files (G19, R-3370): how many are in the copy, what the store could not give any more, and which kinds stayed out and why. */
function Files({ files }: { files: PortableExport['files'] | undefined }) {
  const { t } = useText();
  const f = useFormats();
  if (!files) return <Banner tone="warning">{t('port.files.none')}</Banner>;
  const of = (reason: string) => files.leftOut.filter((r) => r.reason === reason).map((r) => partText(t, 'kind', r.ownerType));
  const others = [...new Set(files.leftOut.map((r) => r.reason))].filter((r) => r !== UNREADABLE);
  return (
    <>
      <p>{t('port.files', { count: files.count, size: f.decimal(files.bytes / KB / KB) })}</p>
      {files.lost > 0 && <Banner tone="danger">{t('port.files.lost', { count: files.lost })}</Banner>}
      {of(UNREADABLE).length > 0 && <Banner tone="warning">{t('port.files.warning')} {of(UNREADABLE).join(' · ')}</Banner>}
      {others.length > 0 && <details><summary>{t('port.files.left')}</summary><dl className="erp-num-facts">{others.map((r) => <div key={r}><dt>{partText(t, 'reason', r)}</dt><dd>{of(r).join(' · ')}</dd></div>)}</dl></details>}
    </>
  );
}
