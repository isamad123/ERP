// One day of a person's trail as the server answered it to the person or to HR (slice S1.81d): each session with its facts, its route, the points in a table and the gaps.
import { useText, type MessageKey } from '@erp/i18n';
import type { TrailDaySession, TrailMap } from '../../api/trails';
import { Gaps, LongTable, TrailMapView, stretchesOf, useTrailFormat } from './trail-parts';

export function DaySessions({ sessions, map, label }: { sessions: TrailDaySession[]; map: TrailMap; label: string }) {
  return <div className="erp-stack">{sessions.map((s, i) => <Session key={s.sessionId} s={s} no={i + 1} map={map} label={label} />)}</div>;
}

function Session({ s, no, map, label }: { s: TrailDaySession; no: number; map: TrailMap; label: string }) {
  const { t } = useText();
  const f = useTrailFormat();
  const id = `trail-session-${s.sessionId}`;
  const fact = (name: MessageKey, value: string) => <><dt>{t(name)}</dt><dd>{value}</dd></>;
  const marker = (p: TrailDaySession['points'][number], key: MessageKey, mid: string) => ({ id: mid, point: p, label: t(key, { at: f.instant(p.capturedAt) }), accuracyM: p.accuracyM });
  const first = s.points[0];
  const last = s.points[s.points.length - 1];
  const ends = first && last ? [marker(first, 'trail.start', `${s.sessionId}-a`), ...(last !== first ? [marker(last, 'trail.stop', `${s.sessionId}-b`)] : [])] : [];
  return (
    <section className="erp-card erp-stack erp-trail-card" aria-labelledby={id}>
      <h3 id={id}>{t('trail.session', { no })}</h3>
      <dl className="erp-loc-facts">
        {fact('trail.from', f.instant(s.openedAt))}
        {fact('trail.to', s.closedAt ? f.instant(s.closedAt) : t('trail.running'))}
        {s.closeReason && fact('trail.ended', t(`trail.end.${s.closeReason}` as MessageKey))}
        {fact('trail.pointsKept', f.count(s.pointsCount))}
        {fact('trail.pointsRefused', f.count(s.refusedCount))}
      </dl>
      {s.forgotten && <p className="erp-small">{t('trail.forgotten')}</p>}
      {s.points.length === 0 ? <p className="erp-muted">{t('trail.noPoints')}</p> : (
        <>
          <TrailMapView label={`${label} · ${t('trail.session', { no })}`} map={map} stretches={stretchesOf(s.points, s.gaps)}
            markers={ends} />
          <LongTable caption={t('trail.points', { no })} head={[t('trail.time'), t('trail.place'), t('trail.accuracy'), t('trail.signals')]} rows={s.points} row={(p, i) => (
            <tr key={i}>
              <th scope="row">{f.instant(p.capturedAt)}</th>
              <td><span dir="ltr">{`${f.coordinate(p.latitude)}, ${f.coordinate(p.longitude)}`}</span></td>
              <td>{t('trail.metres', { metres: f.count(Math.round(p.accuracyM)) })}</td>
              <td>{[p.mock && t('trail.mock'), p.deviceRisk && t('trail.risk')].filter(Boolean).join(', ')}</td>
            </tr>
          )} />
        </>
      )}
      <Gaps gaps={s.gaps} />
    </section>
  );
}
