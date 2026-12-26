// Shared pieces of the work-trail screens (slice S1.81d, CR-199 Part B): refusals in the server's words, days and times, the map of a route with its table, and the list of
// gaps. A position is shown only as the server answered it, and held in memory only while it is on show; nothing is written to browser storage, the address, the title
// or a log. No distance, speed or other figure is worked out from positions.
import { useState } from 'react';
import { Button, ScrollRegion } from '@erp/ui';
import { MapView, type MapMarker, type MapShape, type MapTexts } from '@erp/ui/map';
import { formatDate, formatDateTime, formatDecimal, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import type { TrailGap, TrailMap, TrailPoint } from '../../api/trails';
import './trails-messages';
import './location.css';
import './trails.css';

export const TRAILS_KEY = ['hrm', 'trails'] as const;
/** Answers with positions are dropped as soon as nothing shows them, never refetched on their own (each look is logged). */
export const CONFIDENTIAL = { gcTime: 0, staleTime: Infinity, retry: false, refetchOnWindowFocus: false, refetchOnReconnect: false } as const;
const ROWS = 100;

export function useTrailRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (!(error instanceof ApiProblem)) return t('trail.error.generic');
    if (error.status === 0) return t('trail.error.network');
    return server(Object.values(error.fieldErrors)[0]?.[0] ?? error.key) ?? t('trail.error.generic');
  };
}

export function useTrailFormat() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang: 'en' | 'ur' = locale === 'ur' ? 'ur' : 'en';
  return {
    lang,
    count: (n: number) => formatInteger(n, numbers),
    day: (iso: string) => formatDate(`${iso}T12:00:00Z`, lang, timeZone, numbers),
    instant: (iso: string) => formatDateTime(iso, lang, timeZone, numbers),
    coordinate: (v: number, places = 6) => formatDecimal(v.toFixed(places), { ...numbers, digits: 'western' }),
  };
}

function useTrailMapTexts(): MapTexts {
  const { t } = useText();
  return {
    table: t('trail.map.table'), name: t('trail.map.name'), kind: t('trail.map.kind'), where: t('trail.map.where'), size: t('trail.map.size'), circle: '', polygon: '', line: t('trail.map.line'),
    marker: t('trail.map.point'), lineNote: t('trail.map.onMap'), cluster: (count) => t('trail.map.points', { count }), radius: () => '', corners: () => '', grid: t('trail.map.grid'), empty: t('trail.map.empty'),
  };
}

export type Stretch = { latitude: number; longitude: number }[];

/** The route of a session's points, broken wherever nothing was recorded between two of them: a gap is never drawn over (R-2211). */
export function stretchesOf(points: readonly TrailPoint[], gaps: readonly TrailGap[]): Stretch[] {
  const out: Stretch[] = [];
  let last: number | null = null;
  let current: Stretch = [];
  for (const p of points) {
    const at = Date.parse(p.capturedAt);
    const after = last;
    if (after === null || gaps.some((g) => Date.parse(g.from) < at && Date.parse(g.to) > after)) {
      current = [];
      out.push(current);
    }
    current.push({ latitude: p.latitude, longitude: p.longitude });
    last = at;
  }
  return out;
}

export function TrailMapView({ label, map, stretches, markers = [] }: { label: string; map: TrailMap; stretches: Stretch[]; markers?: MapMarker[] }) {
  const { t } = useText();
  const texts = useTrailMapTexts();
  const shapes: MapShape[] = stretches.map((vertices, i) => ({ id: `s${i}`, kind: 'line', vertices, label: t('trail.map.stretch', { no: i + 1 }) }));
  return <MapView label={label} shapes={shapes} markers={markers} tileUrl={map.tileUrl} attribution={map.attribution} texts={texts} />;
}

/** A table that shows its first rows and more on request. */
export function LongTable<T>({ caption, head, rows, row }: { caption: string; head: string[]; rows: readonly T[]; row: (item: T, index: number) => React.ReactNode }) {
  const { t } = useText();
  const f = useTrailFormat();
  const [shown, setShown] = useState(ROWS);
  return (
    <>
      <ScrollRegion className="erp-loc-scroll" label={caption}>
        <table className="erp-table erp-loc-table">
          <caption>{caption}</caption>
          <thead><tr>{head.map((h) => <th key={h} scope="col">{h}</th>)}</tr></thead>
          <tbody>{rows.slice(0, shown).map(row)}</tbody>
        </table>
      </ScrollRegion>
      {rows.length > shown && <div><Button variant="quiet" onPress={() => setShown(shown + ROWS)}>{t('trail.more', { shown: f.count(shown), total: f.count(rows.length) })}</Button></div>}
    </>
  );
}

/** When nothing was recorded; the reason only where the answer gives one. */
export function Gaps({ gaps }: { gaps: readonly TrailGap[] }) {
  const { t } = useText();
  const f = useTrailFormat();
  if (gaps.length === 0) return null;
  const why = gaps.some((g) => g.kind !== undefined);
  const head = [t('trail.from'), t('trail.to'), ...(why ? [t('trail.gap.why')] : [])];
  return (
    <LongTable caption={t('trail.gaps')} head={head} rows={gaps} row={(g, i) => (
      <tr key={i}><td>{f.instant(g.from)}</td><td>{f.instant(g.to)}</td>{why && <td>{g.kind ? t(`trail.gap.${g.kind}` as MessageKey) : ''}</td>}</tr>
    )} />
  );
}
