// The file exchange manager (S1.74d4; FR-ADM-INT-05, R-2202, R-2070 to R-2076): files that come in or go out by themselves, when and where; pause, resume, run now, and what happened to each file. The
// server decides every rule: folders, patterns, rights of the owner. An exchange is never deleted, only paused, so its history stays.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle, useLabel } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, Link, PageHeader, ScrollRegion, StatusChip, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { fileExchangesApi, type ExchangeRun, type FileExchange } from '../../api/connectors-files';
import { nameOf } from '../../api/workflow';
import { companyName, useShell } from '../../shell/context';
import { exchangeList, FileExchangeForm } from './connectors-files-form';
import { KB, Loaded, useFormats, useProblemText } from './ops-parts';
import './connectors-files-messages';
import './exports-admin-messages';
import './configure.css';

export const EXCHANGES = ['itg', 'file-exchanges'];
const CHIP = { checking: 'pending', committing: 'pending', exporting: 'pending', attention: 'on_hold', done: 'approved', duplicate: 'inactive', failed: 'rejected' } as const;

export default function FileExchangesScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  useDocumentTitle(t('fex.title'));
  const allowed = can('itg.file_exchanges.manage');
  const [editing, setEditing] = useState<'new' | FileExchange | null>(null);
  const list = useQuery({ queryKey: EXCHANGES, queryFn: fileExchangesApi.list, refetchOnMount: 'always', enabled: allowed });
  return (
    <div className="erp-page">
      <PageHeader title={t('fex.title')} description={t('fex.description')} actions={allowed && writable && list.isSuccess ? <Button variant="primary" onPress={() => setEditing('new')}>{t('fex.new')}</Button> : undefined} />
      {!allowed ? <Banner tone="danger">{t('ops.denied')}</Banner> : (
        <Loaded query={list}>{(rows) => (rows.length === 0 ? <EmptyState title={t('fex.empty')}>{t('fex.empty.body')}</EmptyState>
          : <div className="erp-stack">{rows.map((x) => <Exchange key={x.id} exchange={x} onEdit={() => setEditing(x)} />)}</div>)}</Loaded>
      )}
      {editing && <FileExchangeForm exchange={editing === 'new' ? null : editing} onClose={() => setEditing(null)} />}
    </div>
  );
}

function Exchange({ exchange: x, onEdit }: { exchange: FileExchange; onEdit: () => void }) {
  const { t, server } = useText();
  const { writable, me } = useShell();
  const { locale } = useLocaleSettings();
  const label = useLabel();
  const f = useFormats();
  const toast = useToast();
  const client = useQueryClient();
  const problemText = useProblemText();
  const [failure, setFailure] = useState<string | null>(null);
  const [log, setLog] = useState(false);
  const [busy, setBusy] = useState(false);
  const act = async (action: 'pause' | 'resume' | 'run') => {
    setBusy(true);
    setFailure(null);
    try { await fileExchangesApi.act(x.id, action); await client.invalidateQueries({ queryKey: EXCHANGES }); toast.success(t(`fex.${action}.done`)); } catch (error) { setFailure(problemText(error)); } finally { setBusy(false); }
  };
  const minute = x.runTime.slice(-2);
  const when = x.frequency === 'hourly' ? t('fex.hourly', { minute }) : x.frequency === 'weekly' ? t('sched.weekly', { day: t(`sched.day.${x.weekday ?? 1}` as MessageKey), time: x.runTime })
    : x.frequency === 'monthly' ? t('sched.monthly', { day: f.int(x.monthDay ?? 1), time: x.runTime }) : t('sched.daily', { time: x.runTime });
  const company = me.companies.find((c) => c.id === x.companyId) ?? null;
  const active = x.status === 'active';
  return (
    <article className="erp-card erp-config-card" aria-label={x.name}>
      <span className="erp-row erp-wrap">
        <h2 className="erp-h3"><bdi>{x.name}</bdi></h2>
        <StatusChip status={active ? 'active' : 'on_hold'} label={t(`sched.state.${x.status}`)} />
        {active && x.consecutiveFailures > 0 && <StatusChip status="pending" label={t('fex.failing', { count: x.consecutiveFailures })} />}
      </span>
      {x.pausedReason && <Banner tone="warning">{server(x.pausedReason) ?? x.pausedReason}</Banner>}
      {active && x.lastErrorKey && <Banner tone="warning" title={t('fex.failed.last')}>{server(x.lastErrorKey) ?? x.lastErrorKey}</Banner>}
      {failure && <Banner tone="danger">{failure}</Banner>}
      <dl className="erp-row erp-wrap">
        <div><dt className="erp-small erp-muted">{t('fex.what')}</dt><dd>{t(`fex.content.${x.content}`)}{x.source && <>: <bdi>{exchangeList(label, x.source)}</bdi></>}{x.templateName && <>: <bdi>{nameOf(x.templateName, locale)}</bdi></>}</dd></div>
        <div><dt className="erp-small erp-muted">{t('fex.files')}</dt><dd><bdi dir="ltr" className="erp-code">{x.direction === 'inbound' ? x.filePattern : `${x.fileName}….${x.format}`}</bdi></dd></div>
        <div><dt className="erp-small erp-muted">{t('fex.place')}</dt><dd>{t(`fex.transport.${x.transport}`)} <bdi dir="ltr" className="erp-code">/{x.folder}</bdi></dd></div>
        <div><dt className="erp-small erp-muted">{t('sched.when')}</dt><dd>{when} <span className="erp-small erp-muted">(<bdi dir="ltr">{x.timeZone}</bdi>)</span></dd></div>
        <div><dt className="erp-small erp-muted">{t('sched.next')}</dt><dd>{active ? f.when(x.nextRunAt) : '–'}</dd></div>
        <div><dt className="erp-small erp-muted">{t('sched.last')}</dt><dd>{f.when(x.lastRunAt)}</dd></div>
        <div><dt className="erp-small erp-muted">{t('fex.company')}</dt><dd>{x.allCompanies ? <StatusChip status="pending" label={t('fex.company.all')} /> : <bdi>{company ? companyName(company, locale) : '–'}</bdi>}</dd></div>
        <div><dt className="erp-small erp-muted">{t('fex.owner')}</dt><dd><bdi>{x.ownerName ?? '–'}</bdi></dd></div>
      </dl>
      <div className="erp-config-actions">
        <Button variant="secondary" onPress={() => setLog(true)}>{t('fex.log')}</Button>
        {writable && <Button variant="secondary" onPress={onEdit}>{t('fex.change')}</Button>}
        {writable && active && <Button variant="secondary" isDisabled={busy} onPress={() => { void act('run'); }}>{t('fex.run')}</Button>}
        {writable && <Button variant="quiet" isDisabled={busy} onPress={() => { void act(active ? 'pause' : 'resume'); }}>{t(active ? 'sched.pause' : 'sched.resume')}</Button>}
      </div>
      {log && <Log exchange={x} onClose={() => setLog(false)} />}
    </article>
  );
}

function Log({ exchange, onClose }: { exchange: FileExchange; onClose: () => void }) {
  const { t, server } = useText();
  const f = useFormats();
  const problemText = useProblemText();
  const [failure, setFailure] = useState<string | null>(null);
  const runs = useQuery({ queryKey: [...EXCHANGES, exchange.id], queryFn: () => fileExchangesApi.runs(exchange.id), refetchOnMount: 'always' });
  const save = async (run: ExchangeRun) => { setFailure(null); try { await fileExchangesApi.copy(exchange.id, run); } catch (error) { setFailure(problemText(error)); } };
  return (
    <Dialog drawer title={t('fex.log.title', { name: exchange.name })} isOpen onOpenChange={(open) => { if (!open) onClose(); }} actions={(close) => <Button variant="secondary" onPress={close}>{t('common.close')}</Button>}>
      <div className="erp-stack">
        <p className="erp-small erp-muted">{t('fex.log.kept')}</p>
        {failure && <Banner tone="danger">{failure}</Banner>}
        <Loaded query={runs}>{(rows) => (rows.length === 0 ? <p>{t('fex.log.empty')}</p> : (
          <ScrollRegion className="erp-table-scroll" label={t('fex.log')}>
            <table className="erp-table erp-table-stack" aria-label={t('fex.log')}>
              <thead><tr><th scope="col">{t('sched.due')}</th><th scope="col">{t('fex.file')}</th><th scope="col">{t('sched.result')}</th><th scope="col"><span className="erp-visually-hidden">{t('fex.copy')}</span></th></tr></thead>
              <tbody>
                {rows.map((r) => (
                  <tr key={r.id}>
                    <th scope="row">{f.when(r.dueAt)}</th>
                    <td>{r.fileName ? <bdi dir="ltr" className="erp-code">{r.fileName}</bdi> : '–'}{r.sizeBytes !== null && <div className="erp-small erp-muted">{t('fex.kb', { size: f.decimal(r.sizeBytes / KB) })}</div>}</td>
                    <td><StatusChip status={CHIP[r.status]} label={t(r.status === 'done' ? 'fex.run.finished' : `fex.run.${r.status}`)} />{r.errorKey && <div className="erp-small">{server(r.errorKey) ?? r.errorKey}</div>}
                      {r.importBatchId && r.status !== 'done' && <div><Link href={`/admin/imports/batches/${r.importBatchId}`}>{t('fex.open')}</Link></div>}</td>
                    <td>{r.archived && <Button variant="secondary" aria-label={t('fex.copy.aria', { name: r.fileName ?? '' })} onPress={() => { void save(r); }}>{t('fex.copy')}</Button>}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        ))}</Loaded>
      </div>
    </Dialog>
  );
}
