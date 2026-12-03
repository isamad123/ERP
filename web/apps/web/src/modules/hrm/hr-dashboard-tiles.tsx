// The six tiles of the HR dashboard (slice S1.51b; FR-HRM-RPT-01, RPT-04, FR-UX-A11Y-09). Each shows the server's numbers as they are (a count equals the list behind it, so nothing is
// worked out here), a small chart and, on request, the same numbers as a table. Every count that names a list is a link to the report runner with the same filters.
import { useId, useState, type ReactNode } from 'react';
import { EmptyState, Link, SwitchField } from '@erp/ui';
import { formatDecimal, formatMoney, useLocaleSettings, intlLocale, useText, type MessageKey } from '@erp/i18n';
import type { Drill, HrDashboard, LeaveValuation } from '../../api/hr-reports';
import { BarList, Count, PairBars, TableView, type BarItem } from './hr-charts';
import { drillHref } from './hr-dashboard-model';
import { useNumberText } from './live-parts';
import './hr-dashboard.css';

type Tiles = HrDashboard['tiles'];

/** A tile's frame: its title, the switch to the table alternative and the body (which gets the switch's state). */
function Tile({ title, children, withTable = true }: { title: string; children: (table: boolean) => ReactNode; withTable?: boolean }) {
  const { t } = useText();
  const [table, setTable] = useState(false);
  const id = useId();
  return (
    <section className="erp-hrd-tile" aria-labelledby={id}>
      <div className="erp-hrd-tile-head">
        <h2 className="erp-hrd-tile-title" id={id}>{title}</h2>
        {withTable && <SwitchField label={t('hrDash.tableView')} isSelected={table} onChange={setTable} />}
      </div>
      {children(table)}
    </section>
  );
}

function useCounts() {
  const text = useNumberText();
  return (n: number, drill: Drill | null | undefined, label = ''): BarItem => ({ key: label, label, value: n, display: text.count(n), href: drillHref(drill) });
}

export function HeadcountTile({ tile, today }: { tile: Tiles['headcount']; today: string }) {
  const { t } = useText();
  const text = useNumberText();
  const count = useCounts();
  const unassigned = t('hrDash.unassigned');
  const unitItems = tile.byUnit.groups.map((g, i) => ({ ...count(g.count, g.drill, g.name ?? unassigned), key: g.id ?? `u${i}` }));
  const gradeItems = tile.byGrade.groups.map((g, i) => ({ ...count(g.count, g.drill, g.name ?? g.code ?? unassigned), key: g.id ?? `g${i}` }));
  return (
    <Tile title={t('hrDash.headcount.title')}>
      {(table) => (
        <>
          <div className="erp-stack">
            <span className="erp-muted">{t('hrDash.headcount.total', { date: text.date(today) })}</span>
            <span className="erp-hrd-big"><Count item={{ display: text.count(tile.total), href: drillHref(tile.drill), label: t('hrDash.headcount.title') }} /></span>
          </div>
          {tile.total === 0 && <p className="erp-muted">{t('hrDash.headcount.none')}</p>}
          {tile.total > 0 && (table ? (
            <>
              <TableView caption={t('hrDash.headcount.byUnit')} headers={[t('hrDash.headcount.unit'), t('hrDash.col.count')]} numeric={[1]}
                rows={unitItems.map((i) => ({ key: i.key, cells: [i.label, <Count key="c" item={i} />] }))} />
              <TableView caption={t('hrDash.headcount.byGrade')} headers={[t('hrDash.headcount.grade'), t('hrDash.col.count')]} numeric={[1]}
                rows={gradeItems.map((i) => ({ key: i.key, cells: [i.label, <Count key="c" item={i} />] }))} />
            </>
          ) : (
            <>
              {unitItems.length > 0 && <div className="erp-stack"><h3 className="erp-hrd-sub">{t('hrDash.headcount.byUnit')}</h3><BarList items={unitItems} label={t('hrDash.headcount.byUnit')} /></div>}
              {gradeItems.length > 0 && <div className="erp-stack"><h3 className="erp-hrd-sub">{t('hrDash.headcount.byGrade')}</h3><BarList items={gradeItems} label={t('hrDash.headcount.byGrade')} /></div>}
            </>
          ))}
        </>
      )}
    </Tile>
  );
}

/** "Jan 2026" for a month bucket: built from the bucket's first day, through the person's language and digits. */
function useMonthName() {
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (day: string) => new Intl.DateTimeFormat(intlLocale(lang, numbers), { month: 'short', year: 'numeric', timeZone: 'UTC' }).format(new Date(`${day}T12:00:00Z`));
}

export function MovementsTile({ tile }: { tile: Tiles['movements'] }) {
  const { t } = useText();
  const count = useCounts();
  const month = useMonthName();
  const joiners = t('hrDash.movements.joiners');
  const exits = t('hrDash.movements.exits');
  return (
    <Tile title={t('hrDash.movements.title')}>
      {(table) => (
        <>
          <div className="erp-row">
            <span>{joiners} <span className="erp-hrd-big">{count(tile.joiners, null).display}</span></span>
            <span>{exits} <span className="erp-hrd-big">{count(tile.exits, null).display}</span></span>
          </div>
          {tile.months.length === 0 || (tile.joiners === 0 && tile.exits === 0) ? <p className="erp-muted">{t('hrDash.movements.none')}</p> : table ? (
            <TableView caption={t('hrDash.movements.chart')} headers={[t('hrDash.movements.month'), joiners, exits]} numeric={[1, 2]}
              rows={tile.months.map((m) => ({ key: m.month, cells: [month(m.from), <Count key="a" item={count(m.joiners, m.joinersDrill)} name={`${joiners}, ${month(m.from)}`} />, <Count key="b" item={count(m.exits, m.exitsDrill)} name={`${exits}, ${month(m.from)}`} />] }))} />
          ) : (
            <PairBars label={t('hrDash.movements.chart')} seriesA={joiners} seriesB={exits}
              items={tile.months.map((m) => ({ key: m.month, label: month(m.from), a: count(m.joiners, m.joinersDrill), b: count(m.exits, m.exitsDrill) }))} />
          )}
        </>
      )}
    </Tile>
  );
}

function ageLabel(band: { from: number | null; to: number | null }, t: ReturnType<typeof useText>['t'], n: (v: number) => string): string {
  if (band.from !== null && band.to !== null) return t('hrDash.age.band', { from: n(band.from), to: n(band.to) });
  if (band.from !== null) return t('hrDash.age.from', { from: n(band.from) });
  return t('hrDash.age.to', { to: n(band.to ?? 0) });
}

export function DemographicsTile({ tile }: { tile: Tiles['demographics'] }) {
  const { t } = useText();
  const text = useNumberText();
  const count = useCounts();
  const g = tile.gender;
  const genderItems: BarItem[] = [
    { ...count(g.male, g.maleDrill, t('hrDash.gender.male')), key: 'male' },
    { ...count(g.female, g.femaleDrill, t('hrDash.gender.female')), key: 'female' },
    { ...count(g.other, null, t('hrDash.gender.other')), key: 'other' },
  ];
  const ageItems: BarItem[] = (tile.ageBands ?? []).map((b, i) => ({ ...count(b.count, b.drill, ageLabel(b, t, text.count)), key: `a${i}` }));
  if (tile.unknownAge !== null && tile.unknownAge > 0) ageItems.push({ ...count(tile.unknownAge, null, t('hrDash.age.unknown')), key: 'unknown' });
  return (
    <Tile title={t('hrDash.demographics.title')}>
      {(table) => (
        <>
          {table ? (
            <TableView caption={t('hrDash.demographics.gender')} headers={[t('hrDash.col.name'), t('hrDash.col.count')]} numeric={[1]}
              rows={genderItems.map((i) => ({ key: i.key, cells: [i.label, <Count key="c" item={i} />] }))} />
          ) : (
            <div className="erp-stack"><h3 className="erp-hrd-sub">{t('hrDash.demographics.gender')}</h3><BarList items={genderItems} label={t('hrDash.demographics.gender')} /></div>
          )}
          {!tile.ageAvailable
            ? <p className="erp-muted" role="note">{t('hrDash.age.notAvailable')}</p>
            : ageItems.length > 0 && (table ? (
              <TableView caption={t('hrDash.demographics.age')} headers={[t('hrDash.age.group'), t('hrDash.col.count')]} numeric={[1]}
                rows={ageItems.map((i) => ({ key: i.key, cells: [i.label, <Count key="c" item={i} />] }))} />
            ) : (
              <div className="erp-stack"><h3 className="erp-hrd-sub">{t('hrDash.demographics.age')}</h3><BarList items={ageItems} label={t('hrDash.demographics.age')} /></div>
            ))}
        </>
      )}
    </Tile>
  );
}

export function AttritionTile({ tile }: { tile: Tiles['attrition'] }) {
  const { t } = useText();
  const text = useNumberText();
  const { numbers } = useLocaleSettings();
  const count = useCounts();
  const rate = tile.ratePercent === null ? null : t('hrDash.percent', { value: formatDecimal(tile.ratePercent, numbers) });
  const items: BarItem[] = [
    { ...count(tile.opening, tile.openingDrill, t('hrDash.attrition.opening', { date: text.date(tile.openingAsOf) })), key: 'opening' },
    { ...count(tile.closing, tile.closingDrill, t('hrDash.attrition.closing', { date: text.date(tile.closingAsOf) })), key: 'closing' },
    { ...count(tile.leavers, tile.leaversDrill, t('hrDash.attrition.leavers')), key: 'leavers' },
  ];
  return (
    <Tile title={t('hrDash.attrition.title')}>
      {(table) => (
        <>
          <div className="erp-stack">
            <span className="erp-muted">{t('hrDash.attrition.rate')}</span>
            {rate ? <span className="erp-hrd-big">{rate}</span> : <p className="erp-muted">{t('hrDash.attrition.rateNone')}</p>}
            <p className="erp-small erp-muted">{t('hrDash.attrition.explain')} {t('hrDash.attrition.formula')}: <code className="erp-code">{tile.formula}</code></p>
          </div>
          {table ? (
            <TableView caption={t('hrDash.attrition.parts')} headers={[t('hrDash.col.part'), t('hrDash.col.count')]} numeric={[1]}
              rows={[...items.map((i) => ({ key: i.key, cells: [i.label, <Count key="c" item={i} />] })), { key: 'average', cells: [t('hrDash.attrition.average'), formatDecimal(tile.average, numbers)] }]} />
          ) : (
            <>
              <BarList items={items} label={t('hrDash.attrition.parts')} />
              <p className="erp-small">{t('hrDash.attrition.average')}: <strong>{formatDecimal(tile.average, numbers)}</strong></p>
            </>
          )}
        </>
      )}
    </Tile>
  );
}

export function LeaveTile({ tile }: { tile: Tiles['leaveLiability'] }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const text = useNumberText();
  if (!tile.available) {
    return <Tile title={t('hrDash.leave.title')} withTable={false}>{() => <EmptyState title={t('hrDash.leave.denied')} />}</Tile>;
  }
  const unit = (u: string) => t(`hrDash.leave.unit.${u}` as MessageKey);
  const items: BarItem[] = tile.byType.map((b) => ({
    key: `${b.code}-${b.unit}`, label: b.code, value: Number(b.balance) > 0 ? Number(b.balance) : 0, // the bar's length only; the figure shown is the server's exact decimal
    display: t('hrDash.leave.balanceOf', { value: formatDecimal(b.balance, numbers), unit: unit(b.unit) }), href: null,
  }));
  return (
    <Tile title={t('hrDash.leave.title')}>
      {(table) => (
        <>
          <span className="erp-muted">{t('hrDash.leave.year', { year: String(tile.leaveYear) })}</span>
          {items.length === 0 ? <p className="erp-muted">{t('hrDash.leave.none')}</p> : table ? (
            <TableView caption={t('hrDash.leave.chart')} headers={[t('hrDash.leave.type'), t('hrDash.leave.people'), t('hrDash.leave.balance')]} numeric={[1, 2]}
              rows={tile.byType.map((b, i) => ({ key: items[i]?.key ?? b.code, cells: [b.code, text.count(b.people), items[i]?.display ?? ''] }))} />
          ) : <BarList items={items} label={t('hrDash.leave.chart')} />}
          <p className="erp-small erp-muted">{t('hrDash.leave.reportNote')}</p>
          <LeaveValue valuation={tile.valuation} />
        </>
      )}
    </Tile>
  );
}

function LeaveValue({ valuation }: { valuation: LeaveValuation | null }) {
  const { t } = useText();
  const { numbers, locale } = useLocaleSettings();
  const text = useNumberText();
  if (valuation === null) return null;
  if (valuation.tooLarge) return <p className="erp-small erp-muted" role="note">{t('hrDash.leave.value.tooLarge')}</p>;
  return (
    <div className="erp-stack" aria-label={t('hrDash.leave.value.title')} role="group">
      <strong>{t('hrDash.leave.value.title')}</strong>
      {valuation.amountsShown
        ? (valuation.totals ?? []).map((tot) => <span key={tot.currencyCode} className="erp-hrd-big"><bdi>{formatMoney(tot.amount, tot.currencyCode, locale === 'ur' ? 'ur' : 'en', numbers)}</bdi></span>)
        : <p className="erp-small erp-muted" role="note">{t('hrDash.leave.value.noAmounts')}</p>}
      <span className="erp-small">{t('hrDash.leave.value.counts', { valued: text.count(valuation.valued ?? 0), notPayable: text.count(valuation.notPayable ?? 0), cannotValue: text.count(valuation.cannotValue ?? 0) })}</span>
      {(valuation.cannotValue ?? 0) > 0 && <p className="erp-small erp-muted" role="note">{t('hrDash.leave.value.cannot')}</p>}
      <Link href="/time/leave-admin/reports">{t('hrDash.leave.value.link')}</Link>
    </div>
  );
}

export function ExpiriesTile({ tile }: { tile: Tiles['expiries'] }) {
  const { t } = useText();
  const text = useNumberText();
  const count = useCounts();
  const items: BarItem[] = [
    { ...count(tile.contractEnd, tile.contractDrill, t('hrDash.expiries.contract')), key: 'contract' },
    { ...count(tile.probationEnd, tile.probationDrill, t('hrDash.expiries.probation')), key: 'probation' },
  ];
  const kind = (k: string) => t(`hrDash.expiries.kind.${k}` as MessageKey);
  return (
    <Tile title={t('hrDash.expiries.title')}>
      {(table) => (
        <>
          <div className="erp-stack">
            <span className="erp-muted">{t('hrDash.expiries.total', { days: text.count(tile.days) })}</span>
            <span className="erp-hrd-big"><Count item={{ display: text.count(tile.total), href: drillHref(tile.drill), label: t('hrDash.expiries.total.label') }} /></span>
          </div>
          {table ? (
            <TableView caption={t('hrDash.expiries.chart')} headers={[t('hrDash.col.part'), t('hrDash.col.count')]} numeric={[1]}
              rows={items.map((i) => ({ key: i.key, cells: [i.label, <Count key="c" item={i} />] }))} />
          ) : <BarList items={items} label={t('hrDash.expiries.chart')} />}
          {tile.next.length === 0 ? <p className="erp-muted">{t('hrDash.expiries.none', { days: text.count(tile.days) })}</p> : (
            <TableView caption={t('hrDash.expiries.next')} headers={[t('hrDash.expiries.no'), t('hrDash.expiries.person'), t('hrDash.expiries.kind'), t('hrDash.expiries.end'), t('hrDash.expiries.left'), t('hrDash.expiries.unit')]} numeric={[4]}
              rows={tile.next.map((n) => ({
                key: `${n.employmentId}-${n.kind}`,
                cells: [n.employeeNo, `${n.firstName} ${n.lastName ?? ''}`.trim(), kind(n.kind), text.date(n.endDate), text.count(n.daysToEnd), n.unitName ?? t('hrDash.unassigned')],
              }))} />
          )}
        </>
      )}
    </Tile>
  );
}
