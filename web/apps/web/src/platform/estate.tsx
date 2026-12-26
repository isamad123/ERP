// The vendor's overview over all customers (S1.74d3): the licences issued and recorded, revoked ones named (FR-ADM-PLT-04, R-1511; never a key), the pack catalogue and who runs which version
// (FR-ADM-PLT-06, R-1512), and database servers, sizes, backlogs, alerts and customers worth moving (FR-ADM-PLT-08, R-1513). Figures are measured in the background, never asked of a customer here.
import { useEffect, useState, type ReactNode } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, Skeleton, StatusChip, Tabs, TextField, type Status } from '@erp/ui';
import { formatDate, formatDateTime, formatDecimal, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { estateApi, type TenantStat } from './api';
import { useProblem } from './sign-in';
import './customers-messages';
import './estate-messages';

const LICENCE_CHIP: Record<string, Status> = { active: 'active', warning: 'pending', grace: 'pending', read_only: 'on_hold', locked: 'blocked', scheduled: 'pending', superseded: 'inactive', revoked: 'blocked' };
const LIMIT = 100; // the most the server lists at once
const GB = 1024 ** 3;

function useFormats() {
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    day: (v: string | null) => (v ? formatDate(`${v.slice(0, 10)}T12:00:00Z`, lang, 'UTC', numbers) : '–'),
    when: (v: string | null) => (v ? `${formatDateTime(v, lang, 'UTC', numbers)} UTC` : '–'),
    int: (n: number | null) => (n === null ? '–' : formatInteger(n, numbers)),
    gb: (n: number | null) => (n === null ? '–' : formatDecimal((n / GB).toFixed(1), numbers)),
  };
}

export default function EstatePage() {
  const { t } = useText();
  useEffect(() => { document.title = `${t('pc.nav.estate')} – ${t('pc.product')}`; }, [t]);
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('pc.nav.estate')} />
      <Tabs label={t('pc.nav.estate')} tabs={[{ id: 'licences', title: t('pco.licences'), content: <Licences /> }, { id: 'packs', title: t('pcc.run.step.packs'), content: <Packs /> }, { id: 'capacity', title: t('pco.capacity'), content: <Capacity /> }]} />
    </div>
  );
}

function Loaded<T>({ query, children }: { query: { data: T | undefined; isError: boolean; refetch: () => unknown }; children: (data: T) => ReactNode }) {
  const { t } = useText();
  if (query.isError) return <ErrorPanel message={t('org.loadError')} action={<Button variant="primary" onPress={() => { void query.refetch(); }}>{t('pcc.retry')}</Button>} />;
  return query.data === undefined ? <Skeleton lines={4} /> : <>{children(query.data)}</>;
}

function Table({ label, heads, rows }: { label: string; heads: MessageKey[]; rows: { key: string; cells: ReactNode[] }[] }) {
  const { t } = useText();
  if (rows.length === 0) return <EmptyState title={t('pcc.none')} />;
  return (
    <ScrollRegion label={label}>
      <table className="erp-table erp-table-stack" aria-label={label}>
        <thead><tr>{heads.map((h) => <th key={h} scope="col">{t(h)}</th>)}</tr></thead>
        <tbody>{rows.map((r) => <tr key={r.key}>{r.cells.map((c, i) => { const cell = typeof c === 'string' ? <bdi>{c}</bdi> : c; return i === 0 ? <th key={i} scope="row">{cell}</th> : <td key={i}>{cell}</td>; })}</tr>)}</tbody>
      </table>
    </ScrollRegion>
  );
}

function Licences() {
  const { t } = useText();
  const f = useFormats();
  const [typed, setTyped] = useState('');
  const [customer, setCustomer] = useState('');
  const query = useQuery({ queryKey: ['platform', 'licences', customer], queryFn: ({ signal }) => estateApi.licences(customer, signal) });
  return (
    <div className="erp-stack">
      <form className="erp-row erp-wrap" role="search" onSubmit={(e) => { e.preventDefault(); setCustomer(typed.trim()); }}>
        <TextField label={t('pcc.col.name')} value={typed} onChange={setTyped} /><Button type="submit" variant="secondary">{t('pc.audit.search')}</Button>
      </form>
      {query.data?.length === LIMIT && <p className="erp-small erp-muted">{t('pco.more')}</p>}
      <Loaded query={query}>{(list) => (
        <Table label={t('pco.licences')} heads={['pcc.col.name', 'pcc.col.version', 'pcc.col.edition', 'pcc.col.status', 'pcc.ent.from', 'pcc.ent.to', 'pco.issued']} rows={list.map((l) => {
          const state = l.revoked ? 'revoked' : l.status;
          return { key: `${l.customer}/${l.version}`, cells: [
            l.customer, f.int(l.version), l.edition,
            <span key="s"><StatusChip status={LICENCE_CHIP[state] ?? 'info'} label={state === 'revoked' ? t('dlg.status.revoked') : t(`pcc.entStatus.${state}` as MessageKey)} />{l.revokedReason && <div className="erp-small"><bdi>{l.revokedReason}</bdi></div>}</span>,
            f.day(l.effectiveFrom), l.expiresAt ? f.day(l.expiresAt) : t('pcc.ent.perpetual'), f.when(l.issuedAt)] };
        })} />
      )}</Loaded>
    </div>
  );
}

function Packs() {
  const { t } = useText();
  const f = useFormats();
  const query = useQuery({ queryKey: ['platform', 'packs'], queryFn: ({ signal }) => estateApi.packs(signal) });
  return (
    <Loaded query={query}>{(packs) => (<><Measured />
      <Table label={t('pcc.run.step.packs')} heads={['pco.pack', 'pcc.col.version', 'pco.issued', 'pco.needs', 'pcc.customers.title']} rows={packs.flatMap((p) => p.versions.map((v) => ({ key: `${p.packId}/${v.version}`, cells: [
        <bdi key="p" className="erp-code">{p.packId}</bdi>, <span key="v"><bdi className="erp-code">{v.version}</bdi>{!v.published && <> <StatusChip status="pending" label={t('pco.unpublished')} /></>}{v.version === p.latestVersion && <> <StatusChip status="active" label={t('pco.latest')} /></>}</span>,
        f.day(v.releasedAt), <bdi key="n" className="erp-code">{v.compatibleFrom ?? '–'}</bdi>, v.customers.length === 0 ? '–' : <span key="r">{f.int(v.customers.length)}: <bdi>{v.customers.join(', ')}</bdi></span>] })))} />
    </>)}</Loaded>
  );
}

/** When the figures of both tabs were taken, and taking them again; a customer that could not be measured is then named. */
function Measured() {
  const { t } = useText();
  const f = useFormats();
  const client = useQueryClient();
  const problem = useProblem();
  const { data: c } = useCapacity();
  const measure = useMutation({ mutationFn: estateApi.measure, onSuccess: () => client.invalidateQueries({ queryKey: ['platform'] }) });
  const missing = measure.data?.filter((r) => !r.ok).map((r) => r.customer).join(', ');
  return (
    <>
      <span className="erp-row erp-wrap">{c && <span className="erp-small erp-muted">{t('pco.measured', { when: f.when(c.measuredAt), missing: missing || f.int(c.unmeasured) })}</span>}<Button variant="secondary" isPending={measure.isPending} onPress={() => measure.mutate()}>{t('pco.measure')}</Button></span>
      {measure.isError && <Banner tone="danger">{problem(measure.error)}</Banner>}
    </>
  );
}

const useCapacity = () => useQuery({ queryKey: ['platform', 'capacity'], queryFn: ({ signal }) => estateApi.capacity(signal) });

function Capacity() {
  const { t } = useText();
  const f = useFormats();
  const query = useCapacity();
  const tenants = (rows: TenantStat[], label: MessageKey) => (
    <><h2 className="erp-h3">{t(label)}</h2><Table label={t(label)} heads={['pcc.col.name', 'pcc.col.cluster', 'pco.size', 'pco.queued', 'pco.failed', 'pco.oldest']}
      rows={rows.map((r) => ({ key: r.customer, cells: [r.customer, r.cluster, f.gb(r.sizeBytes), f.int(r.jobsQueued), f.int(r.jobsFailed24h), f.int(r.oldestQueuedMinutes)] }))} /></>
  );
  return (
    <Loaded query={query}>{(c) => (
      <div className="erp-stack">
        <Measured />
        {c.alerts.length > 0 && <Banner tone="warning" title={t('pcc.health.attention')}><ul>{c.alerts.map((a, i) => <li key={i}><bdi>{a.subject}</bdi>: {t(`pco.${a.code}` as MessageKey, { count: a.count })}</li>)}</ul></Banner>}
        <h2 className="erp-h3">{t('pco.servers')}</h2>
        <Table label={t('pco.servers')} heads={['pcc.col.cluster', 'pcc.col.region', 'pco.databases', 'pco.size', 'pco.queued', 'pco.failed']} rows={c.clusters.map((s) => ({ key: s.name, cells: [
          s.name, s.region, t('pco.of', { used: s.databases, most: s.maxDatabases }), f.gb(s.sizeBytes), f.int(s.jobsQueued), f.int(s.jobsFailed24h)] }))} />
        {tenants(c.largest, 'pco.largest')}
        {tenants(c.slow, 'pco.slow')}
        <h2 className="erp-h3">{t('pco.moves')}</h2>
        <Table label={t('pco.moves')} heads={['pcc.col.name', 'pcc.col.cluster', 'pco.reason', 'pco.size', 'pco.targets']} rows={c.moveCandidates.map((m) => ({ key: m.customer, cells: [
          m.customer, m.fromCluster, t(`pco.${m.reason}` as MessageKey), f.gb(m.sizeBytes), m.targets.join(', ') || '–'] }))} />
      </div>
    )}</Loaded>
  );
}
