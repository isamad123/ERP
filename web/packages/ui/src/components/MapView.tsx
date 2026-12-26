// The shared map component (slice S1.64a Build item 6; FR-KRN-GEO-02, spec 13): fence overlays (circles and polygons), markers with their accuracy
// circles, clusters of nearby markers, and a table that says the same in words. No tile provider is built in and nothing is fetched from another host
// unless the customer set a tile address (the server's content security policy then allows that host only); without one the shapes are drawn on a
// plain grid (the offline boundary fallback). The map itself is geographic and never mirrored in right-to-left layouts; its caption and table are.
// Imported from '@erp/ui/map' by the screens that need it, so neither its code nor its styles are part of the shell.
import { useId, useMemo, useRef, type MouseEvent, type ReactNode } from 'react';
import '../styles/map.css';

/** A point in decimal degrees. */
export interface MapPoint { latitude: number; longitude: number }

/** A boundary: a circle (centre and radius in metres) or a polygon (its corners in order); or a line: an open route through its points in order (S1.81d). */
export interface MapShape {
  id: string;
  kind: 'circle' | 'polygon' | 'line';
  center?: MapPoint | null;
  radiusM?: number | null;
  vertices?: MapPoint[];
  label: string;
  /** primary: the boundary in focus; muted: other boundaries (another version, another site); draft: being drawn. */
  tone?: 'primary' | 'muted' | 'draft';
}

/** A marker, with the accuracy the position was reported with (drawn as a circle around it). */
export interface MapMarker { id: string; point: MapPoint; label: string; accuracyM?: number | null }

/** The texts of the component, given by the screen (its own lazy catalogue), so the design system adds nothing to the shell's texts. */
export interface MapTexts {
  /** The table's caption (the text alternative of the drawing). */
  table: string;
  name: string;
  kind: string;
  where: string;
  size: string;
  circle: string;
  polygon: string;
  marker: string;
  /** The kind word of a line, and the words in its size column (a line's length is never said); needed only by a screen that draws one. */
  line?: string;
  lineNote?: string;
  /** "{n} points" of a cluster or a line. */
  cluster: (count: number) => string;
  /** "radius {m} m". */
  radius: (metres: number) => string;
  /** "{n} corners". */
  corners: (count: number) => string;
  /** Shown under a map drawn without tiles. */
  grid: string;
  empty: string;
}

const WIDTH = 640;
const HEIGHT = 400;
const TILE = 256;
const EARTH = 6_371_008.8;
/** The radius of the Web Mercator tiles (WGS 84 equator), the scale every tile provider draws with. */
const MERCATOR = 6_378_137;
const CLUSTER_PX = 24;
const MAX_ZOOM = 19;

/** Web Mercator pixel coordinates of a point at a zoom level. */
export function project(p: MapPoint, zoom: number): { x: number; y: number } {
  const scale = TILE * 2 ** zoom;
  const lat = Math.max(-85.05112878, Math.min(85.05112878, p.latitude)) * Math.PI / 180;
  return {
    x: ((p.longitude + 180) / 360) * scale,
    y: ((1 - Math.log(Math.tan(lat) + 1 / Math.cos(lat)) / Math.PI) / 2) * scale,
  };
}

/** The point at pixel coordinates of a zoom level, rounded to six decimal places. */
export function unproject(x: number, y: number, zoom: number): MapPoint {
  const scale = TILE * 2 ** zoom;
  const longitude = (x / scale) * 360 - 180;
  const n = Math.PI - (2 * Math.PI * y) / scale;
  const latitude = (180 / Math.PI) * Math.atan(Math.sinh(n));
  const round = (v: number) => Math.round(v * 1e6) / 1e6;
  return { latitude: round(latitude), longitude: round(longitude) };
}

/** Metres per pixel at a latitude and zoom level. */
export function metresPerPixel(latitude: number, zoom: number): number {
  return (Math.cos((latitude * Math.PI) / 180) * 2 * Math.PI * MERCATOR) / (TILE * 2 ** zoom);
}

/** Every point a shape reaches (a circle's four extremes), for fitting the view. */
function extent(shape: MapShape): MapPoint[] {
  if (shape.kind === 'circle' && shape.center && shape.radiusM) {
    const dLat = (shape.radiusM / EARTH) * (180 / Math.PI);
    const dLon = dLat / Math.max(0.01, Math.cos((shape.center.latitude * Math.PI) / 180));
    const c = shape.center;
    return [{ latitude: c.latitude + dLat, longitude: c.longitude }, { latitude: c.latitude - dLat, longitude: c.longitude }, { latitude: c.latitude, longitude: c.longitude + dLon }, { latitude: c.latitude, longitude: c.longitude - dLon }];
  }

  return shape.vertices ?? (shape.center ? [shape.center] : []);
}

/** The highest zoom (at most 19) at which every point fits in the view with a margin, and the pixel offset that centres them. */
export function fit(points: MapPoint[]): { zoom: number; dx: number; dy: number } {
  if (points.length === 0) return { zoom: 1, dx: (WIDTH - TILE * 2) / 2, dy: (HEIGHT - TILE * 2) / 2 };
  let zoom = MAX_ZOOM;
  for (; zoom > 0; zoom--) {
    const px = points.map((p) => project(p, zoom));
    const w = Math.max(...px.map((p) => p.x)) - Math.min(...px.map((p) => p.x));
    const h = Math.max(...px.map((p) => p.y)) - Math.min(...px.map((p) => p.y));
    if (w <= WIDTH * 0.8 && h <= HEIGHT * 0.8) break;
  }

  const px = points.map((p) => project(p, zoom));
  const cx = (Math.max(...px.map((p) => p.x)) + Math.min(...px.map((p) => p.x))) / 2;
  const cy = (Math.max(...px.map((p) => p.y)) + Math.min(...px.map((p) => p.y))) / 2;
  return { zoom, dx: WIDTH / 2 - cx, dy: HEIGHT / 2 - cy };
}

/** Markers closer than 24 pixels to an earlier one join its cluster (FR-KRN-GEO-02: clusters); in input order, so the answer is stable. */
export function clusters(markers: MapMarker[], at: (p: MapPoint) => { x: number; y: number }): { x: number; y: number; first: MapMarker; members: MapMarker[] }[] {
  const out: { x: number; y: number; first: MapMarker; members: MapMarker[] }[] = [];
  for (const m of markers) {
    const p = at(m.point);
    const near = out.find((c) => Math.hypot(c.x - p.x, c.y - p.y) < CLUSTER_PX);
    if (near) near.members.push(m);
    else out.push({ x: p.x, y: p.y, first: m, members: [m] });
  }
  return out;
}

/** The tile address of a tile, from the customer's template with {z}, {x} and {y}. */
export function tileHref(template: string, z: number, x: number, y: number): string {
  return template.replace('{z}', String(z)).replace('{x}', String(x)).replace('{y}', String(y));
}

const six = (v: number) => v.toFixed(6);

export function MapView({ label, shapes = [], markers = [], tileUrl, attribution, texts, onPick, toolbar }: {
  /** The accessible name of the drawing. */
  label: string;
  shapes?: MapShape[];
  markers?: MapMarker[];
  tileUrl?: string | null;
  attribution?: string | null;
  texts: MapTexts;
  /** A click on the map gives its point (the editor places a centre or a corner); keyboard users type the coordinates in the editor's fields. */
  onPick?: (point: MapPoint) => void;
  toolbar?: ReactNode;
}) {
  const svg = useRef<SVGSVGElement>(null);
  const gridId = `erp-map-grid-${useId().replace(/:/g, '')}`; // one pattern per map on a page (review S1.64 L7)
  const view = useMemo(() => fit([...shapes.flatMap(extent), ...markers.map((m) => m.point)]), [shapes, markers]);
  const at = (p: MapPoint) => { const q = project(p, view.zoom); return { x: q.x + view.dx, y: q.y + view.dy }; };
  const groups = clusters(markers, at);
  const tiles = useMemo(() => {
    if (!tileUrl) return [];
    const count = 2 ** view.zoom;
    const list: { key: string; href: string; x: number; y: number }[] = [];
    for (let tx = Math.floor(-view.dx / TILE); tx <= Math.floor((WIDTH - view.dx) / TILE); tx++) {
      for (let ty = Math.floor(-view.dy / TILE); ty <= Math.floor((HEIGHT - view.dy) / TILE); ty++) {
        if (ty < 0 || ty >= count) continue;
        const wx = ((tx % count) + count) % count;
        list.push({ key: `${tx}.${ty}`, href: tileHref(tileUrl, view.zoom, wx, ty), x: tx * TILE + view.dx, y: ty * TILE + view.dy });
      }
    }
    return list;
  }, [tileUrl, view]);

  const pick = (e: MouseEvent<SVGSVGElement>) => {
    if (!onPick || !svg.current) return;
    const box = svg.current.getBoundingClientRect();
    if (box.width === 0 || box.height === 0) return;
    const x = ((e.clientX - box.left) / box.width) * WIDTH - view.dx;
    const y = ((e.clientY - box.top) / box.height) * HEIGHT - view.dy;
    onPick(unproject(x, y, view.zoom));
  };

  const where = (s: MapShape) => {
    if (s.kind === 'line') {
      const ends = [s.vertices?.[0], s.vertices?.[s.vertices.length - 1]];
      return ends.flatMap((v) => (v ? [v] : [])).map((v) => `${six(v.latitude)}, ${six(v.longitude)}`).join(' → ');
    }
    const c = s.kind === 'circle' ? s.center : s.vertices && s.vertices.length > 0
      ? { latitude: s.vertices.reduce((a, v) => a + v.latitude, 0) / s.vertices.length, longitude: s.vertices.reduce((a, v) => a + v.longitude, 0) / s.vertices.length } : null;
    return c ? `${six(c.latitude)}, ${six(c.longitude)}` : '';
  };

  return (
    <figure className="erp-map">
      {toolbar && <div className="erp-map-toolbar">{toolbar}</div>}
      <div className="erp-map-frame" dir="ltr">
        <svg ref={svg} className="erp-map-canvas" viewBox={`0 0 ${WIDTH} ${HEIGHT}`} role="img" aria-label={label} data-pickable={onPick ? '' : undefined} onClick={pick}>
          <defs>
            <pattern id={gridId} width="32" height="32" patternUnits="userSpaceOnUse">
              <path d="M 32 0 L 0 0 0 32" className="erp-map-gridline" />
            </pattern>
          </defs>
          <rect className="erp-map-ground" width={WIDTH} height={HEIGHT} />
          {tiles.length === 0 ? <rect width={WIDTH} height={HEIGHT} fill={`url(#${gridId})`} /> : tiles.map((t) => <image key={t.key} href={t.href} x={t.x} y={t.y} width={TILE} height={TILE} />)}
          {shapes.map((s) => {
            const tone = s.tone ?? 'primary';
            if (s.kind === 'circle' && s.center && s.radiusM) {
              const c = at(s.center);
              return (
                <g key={s.id} data-tone={tone} className="erp-map-shape">
                  <circle cx={c.x} cy={c.y} r={Math.max(2, s.radiusM / metresPerPixel(s.center.latitude, view.zoom))} />
                  <circle cx={c.x} cy={c.y} r={2} className="erp-map-centre" />
                </g>
              );
            }
            const pts = (s.vertices ?? []).map(at);
            if (s.kind === 'line') {
              return (
                <g key={s.id} data-tone={tone} className="erp-map-line">
                  {pts.length > 1 ? <polyline points={pts.map((p) => `${p.x},${p.y}`).join(' ')} /> : pts.map((p, i) => <circle key={i} cx={p.x} cy={p.y} r={3} />)}
                </g>
              );
            }
            return (
              <g key={s.id} data-tone={tone} className="erp-map-shape">
                {tone === 'draft' && pts.length < 3 ? <polyline points={pts.map((p) => `${p.x},${p.y}`).join(' ')} /> : <polygon points={pts.map((p) => `${p.x},${p.y}`).join(' ')} />}
                {tone === 'draft' && pts.map((p, i) => <circle key={i} cx={p.x} cy={p.y} r={3} className="erp-map-centre" />)}
              </g>
            );
          })}
          {groups.map((g) => (g.members.length > 1
            ? (
              <g key={g.first.id} className="erp-map-cluster">
                <circle cx={g.x} cy={g.y} r={12} />
                <text x={g.x} y={g.y} textAnchor="middle" dominantBaseline="central">{g.members.length}</text>
              </g>
            )
            : (
              <g key={g.first.id} className="erp-map-marker">
                {g.first.accuracyM ? <circle className="erp-map-accuracy" cx={g.x} cy={g.y} r={g.first.accuracyM / metresPerPixel(g.first.point.latitude, view.zoom)} /> : null}
                <circle cx={g.x} cy={g.y} r={5} />
              </g>
            )))}
        </svg>
      </div>
      <figcaption className="erp-small erp-muted">{tiles.length === 0 ? texts.grid : attribution ?? ''}</figcaption>
      <table className="erp-table erp-map-table">
        <caption>{texts.table}</caption>
        <thead><tr><th scope="col">{texts.name}</th><th scope="col">{texts.kind}</th><th scope="col">{texts.where}</th><th scope="col">{texts.size}</th></tr></thead>
        <tbody>
          {shapes.length === 0 && markers.length === 0 && <tr><td colSpan={4}>{texts.empty}</td></tr>}
          {shapes.map((s) => (
            <tr key={s.id}>
              <th scope="row">{s.label}</th>
              <td>{s.kind === 'circle' ? texts.circle : s.kind === 'line' ? texts.line : texts.polygon}</td>
              <td dir="ltr">{where(s)}</td>
              <td>{s.kind === 'circle' ? texts.radius(s.radiusM ?? 0) : s.kind === 'line' ? texts.lineNote ?? '' : texts.corners(s.vertices?.length ?? 0)}</td>
            </tr>
          ))}
          {groups.filter((g) => g.members.length > 1).map((g) => (
            <tr key={`c${g.first.id}`}><th scope="row">{texts.cluster(g.members.length)}</th><td>{texts.marker}</td><td dir="ltr">{g.members.map((m) => `${six(m.point.latitude)}, ${six(m.point.longitude)}`).join('; ')}</td><td /></tr>
          ))}
          {groups.filter((g) => g.members.length === 1).map((g) => (
            <tr key={`m${g.first.id}`}>
              <th scope="row">{g.first.label}</th><td>{texts.marker}</td><td dir="ltr">{`${six(g.first.point.latitude)}, ${six(g.first.point.longitude)}`}</td>
              <td>{g.first.accuracyM ? texts.radius(g.first.accuracyM) : ''}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </figure>
  );
}
