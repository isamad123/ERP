// Field journeys (slice S1.81a, CR-199 Part A; R-1919 to R-1922): the stops of one assigned person on a day, in time order, as a table and on the map: when, what, where and the verdict. Never a
// line. A position is shown only to holders of the evidence permission, after the acceptable-use acknowledgement and, when the company asks, a purpose; the server decides and records every look.
// HR decides on the second tab who has journeys. Nothing is kept in browser storage.
import { useMemo, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { useDocumentTitle } from '@erp/engine';
import { Banner, DateField, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs } from '@erp/ui';
import { MapView, type MapMarker } from '@erp/ui/map';
import { useText, type MessageKey } from '@erp/i18n';
import type { Precision } from '../../api/location';
import { journeysApi, type Journey, type JourneyStop } from '../../api/location-journeys';
import { useShell } from '../../shell/context';
import { useCompanyChoice } from './live-parts';
import { JourneyAssignmentsPanel } from './location-journey-assignments';
import { LOCATION_KEY, PointPlace, PositionGate, PrecisionField, ResultChip, gateOf, siteLabel, useLocationFormat, useLocationRefusal, useMapTexts } from './location-parts';

export default function FieldJourneysScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('loc.jny.title'));
  if (!can('hrm.field_journeys.read')) return <div className="erp-page"><PageHeader title={t('loc.jny.title')} /><EmptyState title={t('loc.jny.denied')} /></div>;
  return (
    <div className="erp-page">
      <PageHeader title={t('loc.jny.title')} description={t('loc.jny.description')} />
      {can('hrm.field_journeys.manage')
        ? <Tabs label={t('loc.jny.title')} tabs={[{ id: 'day', title: t('loc.jny.tab.day'), content: <DayPanel /> }, { id: 'who', title: t('loc.jny.tab.who'), content: <JourneyAssignmentsPanel /> }]} />
        : <DayPanel />}
    </div>
  );
}

function DayPanel() {
  const { t } = useText();
  const refusal = useLocationRefusal();
  const { company, setCompany, options } = useCompanyChoice();
  const [day, setDay] = useState<CalendarDate | null>(null);
  const [person, setPerson] = useState('');
  const [precision, setPrecision] = useState<Precision | ''>('');
  const [purpose, setPurpose] = useState<string | undefined>(undefined);
  const date = day?.toString();
  const people = useQuery({ queryKey: [...LOCATION_KEY, 'journey-people', company, date], queryFn: ({ signal }) => journeysApi.people(company, date, signal), enabled: !!company });
  const listed = people.data?.people ?? [];
  const chosen = listed.some((p) => p.employmentId === person) ? person : '';
  const asked = { employmentId: chosen, date: people.data?.date, precision: precision || undefined, purpose };
  const journey = useQuery({ queryKey: [...LOCATION_KEY, 'journey', asked], queryFn: ({ signal }) => journeysApi.journey(asked, signal), enabled: chosen !== '', gcTime: 0 });
  const gate = journey.isError ? gateOf(journey.error) : null;
  const toSite = () => { setPrecision('site'); setPurpose(undefined); };
  return (
    <div className="erp-stack">
      <form className="erp-row erp-loc-controls" role="search" aria-label={t('loc.map.filters')} onSubmit={(e) => e.preventDefault()}>
        {options.length > 1 && <SelectField label={t('loc.company')} options={options} value={company} onChange={(v) => { setCompany(v); setPerson(''); }} />}
        <DateField label={t('loc.map.day')} help={t('loc.map.day.help')} value={day} onChange={(v) => { setDay(v ? parseDate(String(v)) : null); setPurpose(undefined); }} />
        {listed.length > 0 && (
          <SelectField label={t('loc.col.employee')} value={chosen} onChange={(v) => { setPerson(v); setPurpose(undefined); }}
            options={[{ id: '', label: t('loc.jny.pick') }, ...listed.map((p) => ({ id: p.employmentId, label: p.name ? `${p.employeeNo} · ${p.name}` : p.employeeNo }))]} />
        )}
        {(journey.data?.evidence === true || gate !== null) && (
          <PrecisionField value={precision || journey.data?.precision || 'grid'} exact={journey.data?.exact} onChange={(v) => { setPrecision(v); setPurpose(undefined); }} />
        )}
      </form>
      {(people.isLoading || journey.isLoading) && <Skeleton lines={5} />}
      {people.isError && <ErrorPanel title={t('loc.error.generic')} message={refusal(people.error)} />}
      {people.data?.total === 0 && <EmptyState title={t('loc.jny.nobody')}>{t('loc.jny.nobody.body')}</EmptyState>}
      {people.data && people.data.total > people.data.people.length && <p className="erp-small erp-muted">{t('loc.jny.morePeople', { shown: people.data.people.length, total: people.data.total })}</p>}
      {journey.isError && gate === null && <ErrorPanel title={t('loc.error.generic')} message={refusal(journey.error)} />}
      {gate && <PositionGate gate={gate} error={purpose ? refusal(journey.error) : null} onAcknowledged={() => { void journey.refetch(); }} onPurpose={setPurpose} onWithout={toSite} />}
      {journey.data && <JourneyDay data={journey.data} />}
    </div>
  );
}

function JourneyDay({ data }: { data: Journey }) {
  const { t } = useText();
  const f = useLocationFormat();
  const texts = useMapTexts();
  const sites = useMemo(() => new Map(data.sites.map((s) => [s.siteId, s])), [data.sites]);
  const site = (s: JourneyStop) => (s.siteId ? siteLabel(sites.get(s.siteId), f.lang, t('loc.site.unknown')) : t('loc.site.none'));
  const what = (s: JourneyStop) => t((s.kind === 'task' ? `loc.jny.event.task.${s.event}` : `loc.direction.${s.event ?? 'unknown'}`) as MessageKey);
  const markers = data.stops.flatMap<MapMarker>((s, i) => {
    const point = s.latitude !== null && s.longitude !== null ? { latitude: s.latitude, longitude: s.longitude } : (s.siteId && sites.get(s.siteId)?.centre) || null;
    return point ? [{ id: s.eventId, point, label: t('loc.jny.marker', { no: i + 1, what: what(s), site: site(s) }), accuracyM: s.accuracyM }] : [];
  });
  const caption = t('loc.jny.caption', { employee: data.employeeNo, day: f.day(data.from) });
  if (data.stops.length === 0) return <EmptyState title={t('loc.jny.empty')} />;
  return (
    <div className="erp-stack">
      <p role="status" className="erp-muted">{t('loc.jny.separate')}</p>
      {data.truncated && <Banner tone="warning" title={t('loc.map.truncated')}>{null}</Banner>}
      <MapView label={caption} markers={markers} tileUrl={data.map.tileUrl} attribution={data.map.attribution} texts={texts} />
      <ScrollRegion className="erp-loc-scroll" label={caption}>
        <table className="erp-table erp-loc-table">
          <caption>{caption}</caption>
          <thead><tr>
            <th scope="col">{t('loc.jny.no')}</th><th scope="col">{t('loc.jny.time')}</th><th scope="col">{t('loc.jny.what')}</th><th scope="col">{t('loc.col.site')}</th><th scope="col">{t('loc.jny.task')}</th>
            <th scope="col">{t('loc.col.result')}</th>{data.evidence && <th scope="col">{t('loc.col.distance')}</th>}{data.evidence && <th scope="col">{t('loc.col.where')}</th>}<th scope="col">{t('loc.col.sentLater')}</th>
          </tr></thead>
          <tbody>{data.stops.map((s, i) => (
            <tr key={s.eventId}>
              <th scope="row">{f.count(i + 1)}</th><td>{f.instant(s.capturedAt)}</td><td>{what(s)}</td><td data-customer-data><bdi>{site(s)}</bdi></td>
              <td data-customer-data>{s.taskNo && <bdi>{s.taskTitle ? `${s.taskNo} · ${s.taskTitle}` : s.taskNo}</bdi>}</td>
              <td><ResultChip result={s.result} atFieldDuty={s.atFieldDuty} /></td>
              {data.evidence && <td className="erp-num">{f.metres(s.distanceM)}</td>}
              {data.evidence && <td><PointPlace point={s} /></td>}
              <td>{t(s.syncedLater ? 'loc.yes' : 'loc.no')}</td>
            </tr>))}</tbody>
        </table>
      </ScrollRegion>
    </div>
  );
}
