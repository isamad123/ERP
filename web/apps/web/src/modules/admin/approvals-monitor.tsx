// All approval requests, for administrators (slice S1.99; FR-ADM-USR-03, FR-XM-29, FR-XM-32, R-3042): what runs, what is late, what nobody can decide, for whom each waits, and cancelling one with a reason. The server
// decides which requests a person sees and which they may cancel. A confidential request shows its title and its state, nothing else, and has neither a page nor a button here (R-1209).
import { useState } from 'react';
import { useInfiniteQuery, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, useToast, type Status } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, CANCELLED, lost, unclear } from '../../api/client';
import { routesApi } from '../../api/routes';
import { monitor, nameOf, type MonitorItem } from '../../api/workflow';
import { companyName, useShell } from '../../shell/context';
import { HistoryRow } from '../kernel/approvals-history';
import { PassOnDialog } from '../kernel/approvals-pass';
import '../kernel/approvals.css';
import './approvals-monitor-messages';

const KEY = ['wf', 'monitor'] as const;
const PAGE = 100;
const STATES = ['open', 'approved', 'rejected', 'cancelled', 'failed'] as const;
const ATTENTION = ['all', 'overdue', 'nobody'] as const;
const TONE: Record<MonitorItem['status'], Status> = { running: 'pending', returned: 'on_hold', approved: 'approved', rejected: 'rejected', cancelled: 'inactive', failed: 'blocked' };
const ANY = '-';

function useRefusal() {
  const { t, server } = useText();
  return (e: unknown, change = false): string => {
    if (e instanceof ApiProblem && e.key === CANCELLED) return t(CANCELLED);
    if (change && unclear(e)) return t('apm.unsure');
    if (e instanceof ApiProblem && e.status === 0) return t('error.network');
    return (e instanceof ApiProblem ? server(e.key) : null) ?? t('apm.error');
  };
}

export default function ApprovalsMonitorScreen() {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { me, can } = useShell();
  const refusal = useRefusal();
  useDocumentTitle(t('apm.title'));
  const allowed = can('wf.workflow_instances.read') && (can('wf.workflow_instances.cancel') || can('wf.workflow_tasks.reassign'));
  const companies = me.companies.filter((c) => can('wf.workflow_instances.read', c.id) && (can('wf.workflow_instances.cancel', c.id) || can('wf.workflow_tasks.reassign', c.id)));
  const [state, setState] = useState<(typeof STATES)[number]>('open');
  const [attention, setAttention] = useState<(typeof ATTENTION)[number]>('all');
  const [company, setCompany] = useState(ANY);
  const [type, setType] = useState(ANY);
  const [open, setOpen] = useState<MonitorItem | null>(null);
  const [cancelling, setCancelling] = useState<MonitorItem | null>(null);
  const [passing, setPassing] = useState<MonitorItem | null>(null);
  const types = useQuery({ queryKey: ['wf', 'document-types'], queryFn: routesApi.types, enabled: allowed && can('wf.workflow_definitions.read'), staleTime: 300_000, retry: false });
  const filters = { status: state === 'open' ? undefined : state, companyId: company === ANY ? undefined : company, documentType: type === ANY ? undefined : type, overdue: attention === 'overdue' || undefined, cannotAssign: attention === 'nobody' || undefined };
  const list = useInfiniteQuery({
    queryKey: [...KEY, filters], initialPageParam: undefined as string | undefined, queryFn: ({ pageParam }) => monitor.list({ ...filters, after: pageParam }, PAGE), enabled: allowed, refetchOnMount: 'always',
    getNextPageParam: (last) => (last.length < PAGE ? undefined : last[last.length - 1]?.id),
  });
  const rows = list.data?.pages.flat() ?? [];
  if (!allowed) return <div className="erp-page"><PageHeader title={t('apm.title')} /><EmptyState title={t('apm.denied')} /></div>;
  return (
    <div className="erp-page">
      <PageHeader title={t('apm.title')} description={t('apm.description')} />
      <div className="erp-stack">
        <div className="erp-filters" role="search" aria-label={t('apm.filters')}>
          <SelectField label={t('apm.state')} value={state} onChange={(s) => { setState(s as typeof state); if (s !== 'open') setAttention('all'); }} options={STATES.map((s) => ({ id: s, label: t(`apm.state.${s}` as MessageKey) }))} />
          {state === 'open' && <SelectField label={t('apm.attention')} value={attention} onChange={(a) => setAttention(a as typeof attention)} options={ATTENTION.map((a) => ({ id: a, label: t(`apm.attention.${a}` as MessageKey) }))} />}
          {companies.length > 1 && <SelectField label={t('apm.company')} value={company} onChange={setCompany} options={[{ id: ANY, label: t('apm.any') }, ...companies.map((c) => ({ id: c.id, label: companyName(c, locale) }))]} />}
          {types.data && <SelectField label={t('apm.type')} value={type} onChange={setType} options={[{ id: ANY, label: t('apm.any') }, ...types.data.map((x) => ({ id: x.code, label: nameOf(x.name, locale) || x.code })).sort((a, b) => a.label.localeCompare(b.label, locale))]} />}
        </div>
        {list.isPending && <Skeleton lines={6} />}
        {lost(list) ? <ErrorPanel title={t('apm.loadError')} message={refusal(list.error)} reference={list.error instanceof ApiProblem ? list.error.reference : null} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>} />
          : list.isError && <Banner tone="warning" action={<Button onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>}>{t('apm.stale')}</Banner>}
        {list.data && !lost(list) && (rows.length === 0 ? <EmptyState title={t(state === 'open' && attention === 'all' ? 'apm.empty' : 'apm.empty.filter')} /> : <Rows rows={rows} onOpen={setOpen} onCancel={setCancelling} onPass={setPassing} />)}
        {list.hasNextPage && <div><Button isPending={list.isFetchingNextPage} onPress={() => { void list.fetchNextPage(); }}>{t('apm.more')}</Button></div>}
      </div>
      {open && <RequestDialog item={open} onClose={() => setOpen(null)} />}
      {cancelling && <CancelDialog item={cancelling} onClose={() => setCancelling(null)} />}
      {passing && <PassOnDialog title={nameOf(passing.title, locale)} waiting={passing.waitingFor ?? []} onClose={() => setPassing(null)} />}
    </div>
  );
}

function Rows({ rows, onOpen, onCancel, onPass }: { rows: MonitorItem[]; onOpen: (item: MonitorItem) => void; onCancel: (item: MonitorItem) => void; onPass: (item: MonitorItem) => void }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const { me, writable } = useShell();
  const when = (at: string) => formatDateTime(at, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
  const many = me.companies.length > 1;
  return (
    <ScrollRegion label={t('apm.title')}>
      <table className="erp-table erp-table-stack" aria-label={t('apm.title')}>
        <thead><tr>
          <th scope="col">{t('apm.col.request')}</th><th scope="col">{t('apm.col.sent')}</th><th scope="col">{t('apm.state')}</th><th scope="col">{t('apm.col.waiting')}</th>{many && <th scope="col">{t('apm.company')}</th>}<th scope="col">{t('apm.col.actions')}</th>
        </tr></thead>
        <tbody>{rows.map((r) => {
          const title = nameOf(r.title, locale) || nameOf(r.typeName, locale);
          const company = me.companies.find((c) => c.id === r.companyId);
          return (
            <tr key={r.id}>
              <th scope="row"><bdi>{title}</bdi>{!r.confidential && <div className="erp-small erp-muted">{nameOf(r.typeName, locale)}</div>}</th>
              <td>{!r.confidential && when(r.startedAt)}{r.requesterName && <div className="erp-small"><bdi>{r.requesterName}</bdi></div>}</td>
              <td><span className="erp-row erp-wrap"><StatusChip status={TONE[r.status]} label={t(`apm.status.${r.status}` as MessageKey)} />{r.overdue && <StatusChip status="blocked" label={t('apm.late')} />}{r.cannotAssign && <StatusChip status="blocked" label={t('apm.nobody')} />}</span></td>
              <td>{r.confidential ? <span className="erp-muted">{t('apm.confidential')}</span> : r.waitingFor?.map((w, i) => <div key={i}><bdi>{w.person ?? (w.role ? t('apm.role', { role: nameOf(w.role, locale) }) : t('apm.nobody'))}</bdi></div>)}</td>
              {many && <td>{company && <bdi>{companyName(company, locale)}</bdi>}</td>}
              <td>{!r.confidential && <span className="erp-row erp-wrap">
                <Button variant="quiet" aria-label={t('apm.open.of', { title })} onPress={() => onOpen(r)}>{t('apm.open')}</Button>
                {r.canPassOn && writable && <Button variant="quiet" aria-label={t('passOn.of', { title })} onPress={() => onPass(r)}>{t('passOn.action')}</Button>}
                {r.canCancel && writable && <Button variant="quiet" aria-label={t('apm.cancel.of', { title })} onPress={() => onCancel(r)}>{t('apm.cancel')}</Button>}
              </span>}</td>
            </tr>);
        })}</tbody>
      </table>
    </ScrollRegion>
  );
}

/** One request with what happened to it; its own record stays behind its own rights. */
function RequestDialog({ item, onClose }: { item: MonitorItem; onClose: () => void }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const refusal = useRefusal();
  const detail = useQuery({ queryKey: [...KEY, 'one', item.id], queryFn: () => monitor.one(item.id), gcTime: 0, retry: false, refetchOnMount: 'always' });
  return (
    <Dialog drawer title={nameOf(item.title, locale)} isOpen onOpenChange={(open) => { if (!open) onClose(); }} actions={(close) => <Button variant="secondary" onPress={close}>{t('common.close')}</Button>}>
      <div className="erp-stack">
        <p><Link href={item.link}>{t('apm.record')}</Link> <span className="erp-small erp-muted">{t('apm.record.help')}</span></p>
        <h3>{t('apm.history')}</h3>
        {detail.isPending && <Skeleton lines={4} />}
        {detail.isError && <Banner tone="danger" action={<Button onPress={() => { void detail.refetch(); }}>{t('common.retry')}</Button>}>{refusal(detail.error)}</Banner>}
        {detail.data && <ol className="erp-history">{detail.data.history.map((h) => <HistoryRow key={h.id} entry={h} />)}</ol>}
      </div>
    </Dialog>
  );
}

/** The kinds after whose cancelling somebody still has something to do: the page says what (R-3122). */
const OWN_EFFECT = ['apm.cancel.effect.hrm.task_review', 'apm.cancel.effect.hrm.location_exception'] as const;

function CancelDialog({ item, onClose }: { item: MonitorItem; onClose: () => void }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const refusal = useRefusal();
  const toast = useToast();
  const client = useQueryClient();
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const title = nameOf(item.title, locale);
  const send = async () => {
    setBusy(true);
    setProblem(null);
    try {
      await monitor.cancel(item.id, reason.trim());
      toast.success(t('apm.cancelled', { title }));
      onClose();
    } catch (e) { setProblem(refusal(e, true)); } finally { setBusy(false); void client.invalidateQueries({ queryKey: ['wf'] }); }
  };
  return (
    <Dialog role="alertdialog" title={t('apm.cancel.title', { title })} isOpen onOpenChange={(open) => { if (!open && !busy) onClose(); }}
      actions={() => (<><Button variant="secondary" isDisabled={busy} onPress={onClose}>{t('apm.keep')}</Button><Button variant="danger" isPending={busy} isDisabled={reason.trim() === ''} onPress={() => { void send(); }}>{t('apm.cancel')}</Button></>)}>
      <div className="erp-stack">
        <p>{t(OWN_EFFECT.find((k) => k.endsWith(`.${item.documentType}`)) ?? 'apm.cancel.effect')}</p>
        <TextAreaField label={t('apm.reason')} help={t('apm.reason.help')} isRequired maxLength={500} value={reason} onChange={setReason} />
        {problem && <Banner tone="danger">{problem}</Banner>}
      </div>
    </Dialog>
  );
}
