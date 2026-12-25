// The attendance map (slice S1.64c Build items 13, 14 and 19; FR-HRM-ATT-67 to -73, ROL-03, WSP-30): the phone punches of a day, or of a range of at most 31 days (one point
// per person, day and site, never a trail), by site with the verdict and the exception state. Positions (a rounded map cell, or exact) are shown only to holders of
// the evidence permission, after the acceptable-use acknowledgement and, when the company asks, a purpose; the server decides all of it and logs every look.
// The map is the shared MapView (no tile provider unless the customer set one); the table beside it says the same in words (R-435) and opens each punch's evidence.
// An executive tab counts punches per site for the whole company when the customer switched it on. Nothing is kept in browser storage.
import { useMemo, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, RadioGroupField, ScrollRegion, SelectField, Skeleton, Tabs, TextField } from '@erp/ui';
import { MapView, type MapMarker, type MapTexts } from '@erp/ui/map';
import { useText, type MessageKey } from '@erp/i18n';
import { locationApi, type MapAnswer, type MapPointRow, type MapSite, type Precision } from '../../api/location';
import { policiesApi } from '../../api/policies';
import { sitesApi } from '../../api/sites';
import { useShell } from '../../shell/context';
import { useCompanyChoice, useOrgNames } from './live-parts';
import { EvidenceDrawer, ExceptionChip, LOCATION_KEY, PurposeForm, ResultChip, UseGate, gateOf, isForbidden, useLocationFormat, useLocationRefusal } from './location-parts';

const ALL = 'all';

function useMapTexts(): MapTexts {
  const { t } = useText();
  return {
    table: t('loc.map.table'), name: t('loc.map.name'), kind: t('loc.map.kind'), where: t('loc.map.where'), size: t('loc.map.size'), circle: t('loc.map.circle'),
    polygon: t('loc.map.polygon'), marker: t('loc.map.marker'), cluster: (count) => t('loc.map.cluster', { count }), radius: (metres) => t('loc.map.radius', { metres }),
    corners: (count) => t('loc.map.corners', { count }), grid: t('loc.map.grid'), empty: t('loc.map.empty'),
  };
}

function siteLabel(site: MapSite | undefined, lang: 'en' | 'ur', unknown: string): string {
  if (!site) return unknown;
  return site.name?.[lang] ?? site.name?.en ?? site.code ?? unknown;
}

export default function LocationMapScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('loc.map.title'));
  if (!can('hrm.location_map.read')) return <div className="erp-page"><PageHeader title={t('loc.map.title')} /><EmptyState title={t('loc.map.denied')} /></div>;
  const executive = can('hrm.location_map.executive');
  return (
    <div className="erp-page">
      <PageHeader title={t('loc.map.title')} description={t('loc.map.description')} />
      {executive
        ? <Tabs label={t('loc.map.tabs')} tabs={[{ id: 'map', title: t('loc.map.tab.map'), content: <MapPanel /> }, { id: 'summary', title: t('loc.map.tab.summary'), content: <SummaryPanel /> }]} />
        : <MapPanel />}
    </div>
  );
}

const toDay = (v: unknown): CalendarDate | null => (v ? parseDate(String(v)) : null);

function MapPanel() {
  const { t } = useText();
  const { can } = useShell();
  const f = useLocationFormat();
  const refusal = useLocationRefusal();
  const texts = useMapTexts();
  const { company, setCompany, options } = useCompanyChoice();
  const names = useOrgNames(company);
  const [mode, setMode] = useState<'day' | 'range'>('day');
  const [day, setDay] = useState<CalendarDate | null>(null);
  const [from, setFrom] = useState<CalendarDate | null>(null);
  const [to, setTo] = useState<CalendarDate | null>(null);
  const [site, setSite] = useState(ALL);
  const [unit, setUnit] = useState(ALL);
  const [employeeNo, setEmployeeNo] = useState('');
  const [precision, setPrecision] = useState<Precision | ''>('');
  const [purpose, setPurpose] = useState<string | undefined>(undefined);
  const [opened, setOpened] = useState<string | null>(null);
  const evidenceRight = can('hrm.location_evidence.read');
  const sites = useQuery({ queryKey: ['hrm', 'sites', 'list', company, ''], queryFn: ({ signal }) => sitesApi.list({ companyId: company }, signal), enabled: !!company && can('hrm.attendance_sites.read') });
  const people = useQuery({ queryKey: ['hrm', 'policy-employments', company], queryFn: () => policiesApi.employments(company), enabled: !!company && employeeNo.trim() !== '' && can('hrm.employments.read'), staleTime: 60_000 });
  const wanted = employeeNo.trim().toLowerCase();
  const employment = wanted === '' ? undefined : (people.data ?? []).find((e) => e.employeeNo.toLowerCase() === wanted)?.id ?? null;
  const dates = mode === 'day' ? { date: day?.toString() } : from && to ? { from: from.toString(), to: to.toString() } : {};
  const filter = {
    companyId: company, ...dates, siteId: site === ALL ? undefined : site, unitId: unit === ALL ? undefined : unit,
    employmentId: employment ?? undefined, precision: precision || undefined, purpose,
  };
  const map = useQuery({
    queryKey: [...LOCATION_KEY, 'map', filter],
    queryFn: ({ signal }) => locationApi.map(filter, signal),
    enabled: !!company && employment !== null,
    gcTime: 0,
  });
  const gate = map.isError ? gateOf(map.error) : null;
  const data = map.data;
  const showsPrecision = data?.evidence === true || gate !== null;
  const siteOptions = sites.data
    ? sites.data.items.map((s) => ({ id: s.id, label: s.locationName?.[f.lang] ?? s.locationName?.en ?? s.locationCode ?? s.locationId }))
    : (data?.sites ?? []).map((s) => ({ id: s.siteId, label: siteLabel(s, f.lang, t('loc.site.unknown')) }));
  const toSite = () => { setPrecision('site'); setPurpose(undefined); };
  return (
    <div className="erp-stack">
      <form className="erp-row erp-loc-controls" role="search" aria-label={t('loc.map.filters')} onSubmit={(e) => e.preventDefault()}>
        {options.length > 1 && <SelectField label={t('loc.company')} options={options} value={company} onChange={(v) => { setCompany(v); setSite(ALL); setUnit(ALL); }} />}
        <SelectField label={t('loc.map.period')} options={[{ id: 'day', label: t('loc.map.period.day') }, { id: 'range', label: t('loc.map.period.range') }]} value={mode} onChange={(v) => setMode(v === 'range' ? 'range' : 'day')} />
        {mode === 'day'
          ? <DateField label={t('loc.map.day')} help={t('loc.map.day.help')} value={day} onChange={(v) => setDay(toDay(v))} />
          : (<>
            <DateField label={t('loc.map.from')} value={from} onChange={(v) => setFrom(toDay(v))} help={t('loc.map.range.help')} />
            <DateField label={t('loc.map.to')} value={to} onChange={(v) => setTo(toDay(v))} />
          </>)}
        <SelectField label={t('loc.map.site')} options={[{ id: ALL, label: t('loc.all') }, ...siteOptions]} value={site} onChange={setSite} />
        <SelectField label={t('loc.map.unit')} options={[{ id: ALL, label: t('loc.all') }, ...names.units]} value={unit} onChange={setUnit} />
        {can('hrm.employments.read') && (
          <TextField label={t('loc.map.person')} value={employeeNo} onChange={setEmployeeNo} isCode maxLength={40}
            error={employment === null && !people.isPending ? t('loc.map.person.unknown') : null} help={t('loc.map.person.help')} />
        )}
        {showsPrecision && (
          <RadioGroupField label={t('loc.map.precision')} value={precision || data?.precision || 'grid'} onChange={(v) => { setPrecision(v as Precision); setPurpose(undefined); }}
            options={(['site', 'grid', 'exact'] as const).filter((p) => p !== 'exact' || data?.exact !== false).map((p) => ({ id: p, label: t(`loc.precision.${p}` as MessageKey) }))} />
        )}
      </form>
      {!evidenceRight && <p className="erp-small erp-muted">{t('loc.map.siteOnly')}</p>}
      {map.isLoading && <Skeleton lines={6} />}
      {map.isError && gate === null && <ErrorPanel title={t('loc.map.loadError')} message={refusal(map.error)} action={isForbidden(map.error) ? null : <Button variant="primary" onPress={() => { void map.refetch(); }}>{t('loc.retry')}</Button>} />}
      {gate === 'use' && (
        <Dialog title={t('loc.use.dialog')} isOpen onOpenChange={(open) => { if (!open) toSite(); }}
          actions={(close) => <Button variant="quiet" onPress={close}>{t('loc.use.withoutPositions')}</Button>}>
          <UseGate onAcknowledged={() => { void map.refetch(); }} />
        </Dialog>
      )}
      {gate === 'purpose' && (
        <Dialog title={t('loc.purpose.title')} isOpen onOpenChange={(open) => { if (!open) toSite(); }}
          actions={(close) => <Button variant="quiet" onPress={close}>{t('loc.use.withoutPositions')}</Button>}>
          <PurposeForm onSubmit={setPurpose} error={purpose ? refusal(map.error) : null} />
        </Dialog>
      )}
      {data && <MapResult data={data} texts={texts} onOpen={data.evidence ? setOpened : null} />}
      {opened && <EvidenceDrawer eventId={opened} onClose={() => setOpened(null)} />}
    </div>
  );
}

function MapResult({ data, texts, onOpen }: { data: MapAnswer; texts: MapTexts; onOpen: ((eventId: string) => void) | null }) {
  const { t } = useText();
  const f = useLocationFormat();
  const bySite = useMemo(() => new Map(data.sites.map((s) => [s.siteId, s])), [data.sites]);
  const unknown = t('loc.site.unknown');
  const markers = useMemo<MapMarker[]>(() => {
    const list: MapMarker[] = [];
    for (const s of data.sites) {
      if (s.centre) list.push({ id: `site-${s.siteId}`, point: s.centre, label: t('loc.map.siteMarker', { name: siteLabel(s, f.lang, unknown) }) });
    }
    for (const p of data.points) {
      const centre = p.siteId ? bySite.get(p.siteId)?.centre ?? null : null;
      const point = p.latitude !== null && p.longitude !== null ? { latitude: p.latitude, longitude: p.longitude } : centre;
      if (point) list.push({ id: p.eventId, point, label: t('loc.map.pointMarker', { employee: p.employeeNo, result: t(`loc.result.${p.result}` as MessageKey) }), accuracyM: p.accuracyM });
    }
    return list;
  }, [data, bySite, f.lang, t, unknown]);
  const c = data.counts;
  const period = data.oneDay ? f.day(data.from) : t('loc.map.between', { from: f.day(data.from), to: f.day(data.to) });
  return (
    <div className="erp-stack">
      <p role="status" className="erp-muted">{t('loc.map.showing', { period, precision: t(`loc.precision.${data.precision}` as MessageKey) })}</p>
      {data.truncated && <Banner tone="warning" title={t('loc.map.truncated')}>{null}</Banner>}
      <dl className="erp-loc-counts" aria-label={t('loc.map.counts')}>
        {([['points', c.points], ['people', c.people], ['inside', c.inside], ['outside', c.outside], ['exceptions', c.exceptions], ['openExceptions', c.openExceptions], ['syncedLater', c.syncedLater]] as const).map(([k, n]) => (
          <div key={k} className="erp-loc-count"><dt>{t(`loc.count.${k}` as MessageKey)}</dt><dd>{f.count(n)}</dd></div>
        ))}
      </dl>
      {data.points.length === 0
        ? <EmptyState title={t('loc.map.empty.title')}>{t('loc.map.empty.body')}</EmptyState>
        : (<>
          <MapView label={t('loc.map.label', { period })} markers={markers} tileUrl={data.map.tileUrl} attribution={data.map.attribution} texts={texts} />
          <PointsTable points={data.points} sites={bySite} evidence={data.evidence} onOpen={onOpen} />
        </>)}
    </div>
  );
}

function PointsTable({ points, sites, evidence, onOpen }: { points: MapPointRow[]; sites: Map<string, MapSite>; evidence: boolean; onOpen: ((eventId: string) => void) | null }) {
  const { t } = useText();
  const f = useLocationFormat();
  const caption = t('loc.points.caption');
  return (
    <ScrollRegion className="erp-loc-scroll" label={caption}>
      <table className="erp-loc-table">
        <caption>{caption}</caption>
        <thead><tr>
          <th scope="col">{t('loc.col.employee')}</th><th scope="col">{t('loc.col.day')}</th><th scope="col">{t('loc.col.time')}</th><th scope="col">{t('loc.col.direction')}</th>
          <th scope="col">{t('loc.col.site')}</th><th scope="col">{t('loc.col.result')}</th>{evidence && <th scope="col">{t('loc.col.distance')}</th>}
          {evidence && <th scope="col">{t('loc.col.where')}</th>}
          <th scope="col">{t('loc.col.sentLater')}</th><th scope="col">{t('loc.col.exception')}</th>{onOpen && <th scope="col">{t('loc.col.actions')}</th>}
        </tr></thead>
        <tbody>{points.map((p) => (
          <tr key={p.eventId}>
            <th scope="row" data-customer-data><bdi>{p.employeeNo}</bdi></th>
            <td>{f.day(p.workDate)}</td>
            <td>{f.instant(p.capturedAt)}</td>
            <td>{p.direction ? t(`loc.direction.${p.direction}` as MessageKey) : ''}</td>
            <td><bdi>{p.siteId ? siteLabel(sites.get(p.siteId), f.lang, t('loc.site.unknown')) : t('loc.site.none')}</bdi></td>
            <td><ResultChip result={p.result} /></td>
            {evidence && <td className="erp-num">{f.metres(p.distanceM)}</td>}
            {evidence && <td>{p.latitude !== null && p.longitude !== null ? <span dir="ltr">{p.cell ?? `${f.coordinate(p.latitude)}, ${f.coordinate(p.longitude)}`}</span> : ''}</td>}
            <td>{p.syncedLater ? t('loc.yes') : t('loc.no')}</td>
            <td>{p.exception ? <ExceptionChip kind={p.exception.kind} status={p.exception.status} /> : ''}</td>
            {onOpen && <td><Button variant="quiet" onPress={() => onOpen(p.eventId)}>{t('loc.points.evidence', { employee: p.employeeNo })}</Button></td>}
          </tr>))}</tbody>
      </table>
    </ScrollRegion>
  );
}

/** The executive count per site of a day (MD-17: its own permission and the customer's switch); counts only, no person and no position. */
function SummaryPanel() {
  const { t } = useText();
  const f = useLocationFormat();
  const refusal = useLocationRefusal();
  const { company, setCompany, options } = useCompanyChoice();
  const [day, setDay] = useState<CalendarDate | null>(null);
  const summary = useQuery({ queryKey: [...LOCATION_KEY, 'summary', company, day?.toString() ?? ''], queryFn: ({ signal }) => locationApi.summary(company, day?.toString(), signal), enabled: !!company });
  const data = summary.data;
  const sites = new Map((data?.sites ?? []).map((s) => [s.siteId, s]));
  const caption = data ? t('loc.summary.caption', { day: f.day(data.date) }) : t('loc.map.tab.summary');
  return (
    <div className="erp-stack">
      <div className="erp-row erp-loc-controls">
        {options.length > 1 && <SelectField label={t('loc.company')} options={options} value={company} onChange={setCompany} />}
        <DateField label={t('loc.map.day')} help={t('loc.map.day.help')} value={day} onChange={(v) => setDay(toDay(v))} />
      </div>
      {summary.isLoading && <Skeleton lines={4} />}
      {summary.isError && <ErrorPanel title={t('loc.summary.loadError')} message={refusal(summary.error)} />}
      {data && (data.bySite.length === 0 ? <EmptyState title={t('loc.summary.empty')} /> : (
        <ScrollRegion className="erp-loc-scroll" label={caption}>
          <table className="erp-loc-table">
            <caption>{caption}</caption>
            <thead><tr>
              <th scope="col">{t('loc.col.site')}</th><th scope="col">{t('loc.count.points')}</th><th scope="col">{t('loc.count.people')}</th><th scope="col">{t('loc.count.inside')}</th>
              <th scope="col">{t('loc.count.outside')}</th><th scope="col">{t('loc.count.exceptions')}</th><th scope="col">{t('loc.count.syncedLater')}</th>
            </tr></thead>
            <tbody>{data.bySite.map((row) => (
              <tr key={row.siteId ?? 'none'}>
                <th scope="row" data-customer-data><bdi>{row.siteId ? siteLabel(sites.get(row.siteId), f.lang, t('loc.site.unknown')) : t('loc.site.none')}</bdi></th>
                <td className="erp-num">{f.count(row.punches)}</td><td className="erp-num">{f.count(row.people)}</td><td className="erp-num">{f.count(row.inside)}</td>
                <td className="erp-num">{f.count(row.outside)}</td><td className="erp-num">{f.count(row.exceptions)}</td><td className="erp-num">{f.count(row.sentLater)}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      ))}
    </div>
  );
}
