// The task event map (slice S1.67c Build item 20; FR-HRM-TFA-47, -52, -54): by default the counts of task events by result and by place, never a person. A person who holds
// "see single event positions" may switch to the points, which opens a logged view and draws them on the shared map with its table alternative (the map has no tiles here: the
// task answer carries no map address, so the shapes are drawn on the plain grid). The senior-management view is aggregated only and works only while the tenant switch is on.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, CheckboxField, DateField, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton } from '@erp/ui';
import { MapView, type MapMarker, type MapTexts } from '@erp/ui/map';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import type { DateValue } from 'react-aria-components';
import { tasksApi, type MapAggregate, type MapFilter, type MapPoints } from '../../api/tasks';
import { ApiProblem } from '../../api/client';
import { useShell } from '../../shell/context';
import { useCompanyChoice, useOrgNames } from './live-parts';
import { TASKS_KEY, useRefusal, useWhen } from './tasks-parts';
import './tasks-messages';

const ALL = 'all';
const RESULTS = ['inside', 'outside', 'accuracy_insufficient', 'location_unavailable', 'services_disabled', 'mock_suspected', 'unrecognized_location', 'not_validated'] as const;
const KINDS = ['start', 'progress', 'checkpoint', 'submission', 'other'] as const;

function useMapTexts(): MapTexts {
  const { t } = useText();
  return {
    table: t('tf.map.table'), name: t('tf.map.name'), kind: t('tf.map.kind'), where: t('tf.map.where'), size: t('tf.map.size'), circle: t('tf.map.circle'), polygon: t('tf.map.polygon'),
    marker: t('tf.map.marker'), cluster: (count) => t('tf.map.cluster', { count }), radius: (metres) => t('tf.map.radius', { metres }), corners: (count) => t('tf.map.corners', { count }),
    grid: t('tf.map.grid'), empty: t('tf.map.empty'),
  };
}

const resultLabel = (t: ReturnType<typeof useText>['t'], r: string) => t(`tf.map.result.${r}` as MessageKey);

function Aggregated({ data, locations }: { data: MapAggregate; locations: (id: string | null) => string }) {
  const { t } = useText();
  const { numbers, locale } = useLocaleSettings();
  const n = (v: number) => formatInteger(v, numbers);
  return (
    <div className="erp-stack">
      {data.executive && <Banner tone="info" title={t('tf.map.executive')}>{t('tf.map.executive.body')}</Banner>}
      <p role="status">{t('tf.map.total', { count: n(data.total), n: data.total })}</p>
      <ScrollRegion label={t('tf.map.byResult')}>
        <table className="erp-table" aria-label={t('tf.map.byResult')}>
          <thead><tr><th scope="col">{t('tf.map.col.result')}</th><th scope="col">{t('tf.map.col.count')}</th></tr></thead>
          <tbody>{data.byResult.map((r) => <tr key={r.result}><th scope="row">{resultLabel(t, r.result)}</th><td>{n(r.count)}</td></tr>)}</tbody>
        </table>
      </ScrollRegion>
      {data.byPlace.length > 0 && (
        <ScrollRegion label={t('tf.map.byPlace')}>
          <table className="erp-table" aria-label={t('tf.map.byPlace')}>
            <thead><tr><th scope="col">{t('tf.map.col.place')}</th><th scope="col">{t('tf.map.col.result')}</th><th scope="col">{t('tf.map.col.count')}</th></tr></thead>
            <tbody>{data.byPlace.map((r, i) => <tr key={`${r.locationId}-${r.result}-${i}`}><th scope="row"><bdi>{(r.name && (r.name[locale] || r.name.en)) || locations(r.locationId)}</bdi></th><td>{resultLabel(t, r.result)}</td><td>{n(r.count)}</td></tr>)}</tbody>
          </table>
        </ScrollRegion>)}
      {data.hiddenPlaces && <p className="erp-small erp-muted">{t('tf.map.hiddenPlaces')}</p>}
    </div>
  );
}

function Points({ data }: { data: MapPoints }) {
  const { t } = useText();
  const when = useWhen();
  const texts = useMapTexts();
  if (data.points.length === 0) return <EmptyState title={t('tf.map.empty.title')} />;
  const markers: MapMarker[] = data.points.map((p, i) => ({
    id: `${p.taskId}-${i}`, point: { latitude: p.latitude, longitude: p.longitude }, accuracyM: p.accuracyM,
    label: `${t(`tf.locationEvent.${p.kind}` as MessageKey)} · ${resultLabel(t, p.result)}`,
  }));
  return (
    <div className="erp-stack">
      <Banner tone="warning" title={t('tf.map.points.logged')}>{null}</Banner>
      <MapView label={t('tf.map.points.label')} markers={markers} texts={texts} />
      <ScrollRegion label={t('tf.map.points.region')}>
        <table className="erp-table" aria-label={t('tf.map.points.region')}>
          <thead><tr><th scope="col">{t('tf.map.col.when')}</th><th scope="col">{t('tf.map.col.kind')}</th><th scope="col">{t('tf.map.col.result')}</th><th scope="col">{t('tf.map.col.distance')}</th></tr></thead>
          <tbody>{data.points.map((p, i) => (
            <tr key={`${p.taskId}-${i}`}><td>{when.moment(p.capturedAt)}</td><td>{t(`tf.locationEvent.${p.kind}` as MessageKey)}</td><td>{resultLabel(t, p.result)}</td><td>{p.distanceM === null ? '' : t('tf.map.metres', { m: p.distanceM })}</td></tr>))}</tbody>
        </table>
      </ScrollRegion>
    </div>
  );
}

export default function TaskMapScreen() {
  const { t } = useText();
  const { can } = useShell();
  const refusal = useRefusal();
  useDocumentTitle(t('tf.map.title'));
  const { company, setCompany, options } = useCompanyChoice();
  // Who holds only the map for senior management gets counts for each place, with the names of the places in the answer, and has no list to filter by (G35, R-3949).
  // Somebody who may read both chooses.
  const [whole, setWhole] = useState(false);
  const both = can('hrm.tasks.map') && can('hrm.tasks.map_executive');
  const senior = !can('hrm.tasks.map') || (both && whole);
  const names = useOrgNames(company, !senior);
  const [from, setFrom] = useState<DateValue | null>(null);
  const [to, setTo] = useState<DateValue | null>(null);
  const [location, setLocation] = useState(ALL);
  const [unit, setUnit] = useState(ALL);
  const [result, setResult] = useState(ALL);
  const [kind, setKind] = useState(ALL);
  const [detail, setDetail] = useState(false);
  const mayMap = can('hrm.tasks.map') || can('hrm.tasks.map_executive');
  const mayPoints = !senior && can('hrm.tasks.view_location');
  const filter: MapFilter = {
    companyId: company, from: from?.toString(), to: to?.toString(),
    ...(senior ? { senior: both ? true : undefined } : {
      locationId: location === ALL ? undefined : location, orgUnitId: unit === ALL ? undefined : unit,
      result: result === ALL ? undefined : result, eventKind: kind === ALL ? undefined : kind, detail: detail && mayPoints ? true : undefined,
    }),
  };
  const map = useQuery({ queryKey: [...TASKS_KEY, 'map', filter], queryFn: ({ signal }) => tasksApi.map(filter, signal), enabled: mayMap && !!company, retry: false, gcTime: 0 });
  if (!mayMap) return <div className="erp-page"><PageHeader title={t('tf.map.title')} /><EmptyState title={t('tf.map.denied')} /></div>;
  const off = map.isError && map.error instanceof ApiProblem && map.error.key === 'errors.hrm.task.map_executive_off';
  return (
    <div className="erp-page">
      <PageHeader title={t('tf.map.title')} description={t('tf.map.description')} />
      <Banner tone="info" title={t('tf.map.promise')}>{t('tf.map.promise.body')}</Banner>
      <form className="erp-row erp-wrap" role="search" aria-label={t('tf.filters')} onSubmit={(e) => e.preventDefault()}>
        {options.length > 1 && <SelectField label={t('tf.filter.company')} options={options} value={company} onChange={setCompany} />}
        {both && <CheckboxField label={t('tf.map.executive')} help={t('tf.map.executive.body')} isSelected={whole} onChange={setWhole} />}
        <DateField label={t('tf.map.from')} value={from} onChange={setFrom} />
        <DateField label={t('tf.map.to')} value={to} onChange={setTo} />
        {!senior && (<>
          <SelectField label={t('tf.form.location')} options={[{ id: ALL, label: t('tf.all') }, ...names.locations]} value={location} onChange={setLocation} />
          <SelectField label={t('tf.form.unit')} options={[{ id: ALL, label: t('tf.all') }, ...names.units]} value={unit} onChange={setUnit} />
          <SelectField label={t('tf.map.col.result')} options={[{ id: ALL, label: t('tf.all') }, ...RESULTS.map((r) => ({ id: r, label: resultLabel(t, r) }))]} value={result} onChange={setResult} />
          <SelectField label={t('tf.map.col.kind')} options={[{ id: ALL, label: t('tf.all') }, ...KINDS.map((k) => ({ id: k, label: t(`tf.locationEvent.${k}` as MessageKey) }))]} value={kind} onChange={setKind} />
        </>)}
        {mayPoints && <CheckboxField label={t('tf.map.showPoints')} help={t('tf.map.showPoints.help')} isSelected={detail} onChange={setDetail} />}
      </form>
      {map.isPending && <Skeleton lines={6} />}
      {off && <Banner tone="info" title={t('tf.map.off')}>{t('tf.map.off.body')}</Banner>}
      {map.isError && !off && <ErrorPanel title={t('tf.loadError')} message={refusal(map.error)} />}
      {map.data?.mode === 'aggregated' && <Aggregated data={map.data} locations={(id) => (id ? names.locationName(id) : t('tf.map.noPlace'))} />}
      {map.data?.mode === 'points' && <Points data={map.data} />}
    </div>
  );
}
