// Small charts of the HR dashboard (slice S1.51b; FR-UX-A11Y-09): bars drawn as SVG with design tokens, always with their numbers printed beside them (nothing is told by colour
// alone: the second series of a pair is hatched and named), a name on every bar, and counts that are links when the server names the list behind them. The design system has
// no chart component, so these live here. A table of the same numbers is the alternative (`TableView`).
import { useId, type ReactNode } from 'react';
import { Link, ScrollRegion } from '@erp/ui';
import { useText } from '@erp/i18n';
import './hr-dashboard.css';

export interface BarItem {
  key: string;
  label: string;
  /** The length of the bar. */
  value: number;
  /** The number as printed (already through the formatters). */
  display: string;
  /** Where the count leads; null for a plain number. */
  href: string | null;
}

function Bar({ value, max, name, fill }: { value: number; max: number; name: string; fill?: string }) {
  const width = max > 0 ? Math.max(0, Math.min(100, (value / max) * 100)) : 0;
  return (
    <svg className="erp-hrd-bar" viewBox="0 0 100 10" preserveAspectRatio="none" role="img" aria-label={name}>
      <rect className="erp-hrd-bar-track" x="0" y="0" width="100" height="10" />
      {width > 0 && <rect className={fill ? undefined : 'erp-hrd-bar-fill'} {...(fill ? { fill } : {})} x="0" y="0" width={width} height="10" />}
    </svg>
  );
}

/** A count: a link to the list behind it when there is one (its name says what it counts), else plain text. */
export function Count({ item, name }: { item: Pick<BarItem, 'display' | 'href' | 'label'>; name?: string }) {
  const { t } = useText();
  if (!item.href) return <span className="erp-hrd-count">{item.display}</span>;
  return <Link href={item.href} aria-label={t('hrDash.openList', { count: item.display, label: name ?? item.label })}><span className="erp-hrd-count">{item.display}</span></Link>;
}

/** One bar per item. */
export function BarList({ items, label }: { items: BarItem[]; label: string }) {
  const max = Math.max(0, ...items.map((i) => i.value));
  return (
    <ul className="erp-hrd-bars" aria-label={label}>
      {items.map((item) => (
        <li key={item.key} className="erp-hrd-bar-row">
          <span className="erp-hrd-bar-label"><bdi>{item.label}</bdi></span>
          <Bar value={item.value} max={max} name={`${item.label}: ${item.display}`} />
          <Count item={item} />
        </li>
      ))}
    </ul>
  );
}

export interface PairItem { key: string; label: string; a: Omit<BarItem, 'key' | 'label'>; b: Omit<BarItem, 'key' | 'label'> }

/** Two series per row: the first solid, the second hatched; each bar is named with its series and its number printed. */
export function PairBars({ items, label, seriesA, seriesB }: { items: PairItem[]; label: string; seriesA: string; seriesB: string }) {
  const id = useId().replace(/:/g, '');
  const hatch = `erp-hatch-${id}`;
  const max = Math.max(0, ...items.flatMap((i) => [i.a.value, i.b.value]));
  const series = (name: string, point: Omit<BarItem, 'key' | 'label'>, fill?: string) => (
    <li className="erp-hrd-pair-bar">
      <Bar value={point.value} max={max} name={`${name}: ${point.display}`} {...(fill ? { fill } : {})} />
      <span><span className="erp-muted">{name} </span><Count item={{ ...point, label: name }} name={name} /></span>
    </li>
  );
  return (
    <div className="erp-stack">
      <ul className="erp-hrd-legend" aria-label={label}>
        <li><svg className="erp-hrd-swatch" viewBox="0 0 16 12" aria-hidden="true"><rect className="erp-hrd-bar-fill" x="0" y="0" width="16" height="12" /></svg>{seriesA}</li>
        <li>
          <svg className="erp-hrd-swatch" viewBox="0 0 16 12" aria-hidden="true">
            <defs>
              <pattern id={hatch} width="4" height="4" patternUnits="userSpaceOnUse" patternTransform="rotate(45)"><rect className="erp-hrd-hatch-bg" width="4" height="4" /><line className="erp-hrd-hatch-line" x1="0" y1="0" x2="0" y2="4" /></pattern>
            </defs>
            <rect fill={`url(#${hatch})`} x="0" y="0" width="16" height="12" />
          </svg>{seriesB}
        </li>
      </ul>
      <ul className="erp-hrd-bars" aria-label={label}>
        {items.map((item) => (
          <li key={item.key} className="erp-hrd-pair-row">
            <span className="erp-hrd-bar-label"><bdi>{item.label}</bdi></span>
            <ul className="erp-hrd-pair-bars">{series(seriesA, item.a)}{series(seriesB, item.b, `url(#${hatch})`)}</ul>
          </li>
        ))}
      </ul>
    </div>
  );
}

export interface TableRow { key: string; cells: ReactNode[] }

/** The table alternative of a chart: the same numbers, with the same links. The first column names the row; the others are numbers or text. */
export function TableView({ caption, headers, rows, numeric = [] }: { caption: string; headers: string[]; rows: TableRow[]; numeric?: number[] }) {
  return (
    <ScrollRegion className="erp-hrd-scroll" label={caption}>
      <table className="erp-table erp-hrd-table">
        <caption>{caption}</caption>
        <thead><tr>{headers.map((h) => <th key={h} scope="col" className={numeric.includes(headers.indexOf(h)) ? 'erp-hrd-num' : undefined}>{h}</th>)}</tr></thead>
        <tbody>
          {rows.map((row) => (
            <tr key={row.key}>
              {row.cells.map((cell, i) => (i === 0
                ? <th key={i} scope="row"><bdi>{cell}</bdi></th>
                : <td key={i} className={numeric.includes(i) ? 'erp-hrd-num' : undefined}>{cell}</td>))}
            </tr>
          ))}
        </tbody>
      </table>
    </ScrollRegion>
  );
}
