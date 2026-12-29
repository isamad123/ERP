// The executive workspace (slice S1.69c items 12 to 17; FR-HRM-WSP-27 to -33, RPT-08, FR-UX-A11Y-09): the indicator tiles of the people the role covers, each with its explanation from the one
// definition the server calculated it from, drill-downs to departments, locations and regions inside the scope (and to the list of people only where the role may open it), the location
// summary behind its switches, and the definitions page. Every number is the server's (a group under the small-group floor arrives without one and says so); counts, amounts and rates are
// decimal text through the formatter. Nothing is calculated here.
import { useId, useState } from 'react';
import { useQueries, useQuery } from '@tanstack/react-query';
import { Route, Routes } from 'react-router';
import { RefreshCw } from 'lucide-react';
import { useDocumentTitle } from '@erp/engine';
import { Button, DateField, EmptyState, ErrorPanel, Link, PageHeader, SelectField, Skeleton, TextField } from '@erp/ui';
import { formatDecimal, formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { executiveApi, type ExecDefinition, type ExecFilter, type ExecGroup, type ExecIndividual, type ExecRest, type ExecTile } from '../../api/executive';
import { nameOf } from '../../api/workflow';
import { hrQuery } from '../../api/hr-reports';
import { ApiProblem } from '../../api/client';
import { companyName, useShell } from '../../shell/context';
import { useRefusal } from './requests-forms';
import { isDenied, useCompanyChoice, useNumberText } from './live-parts';
import { dayOf } from './hr-dashboard-model';
import { TableView } from './hr-charts';
import './executive-messages';
import './hr-dashboard.css';

const BASE = '/people/executive';
const ALL = '';

export default function ExecutiveScreen() {
  return <Routes><Route index element={<Dashboard />} /><Route path="definitions" element={<Definitions />} /></Routes>;
}

/** The screen a report of the individual level opens (the report applies its own permission, scope and field rules). */
export function individualHref(individual: ExecIndividual): string {
  const [area, code] = individual.report.split('.', 2);
  if (area === 'hr' && code) return `/people/reports/${code}${hrQuery(individual.query)}`;
  if (individual.report === 'attendance.dashboard') return '/time/dashboard';
  if (area === 'attendance') return '/time/reports';
  if (area === 'leave') return '/time/leave-admin/reports';
  if (area === 'tasks') return '/tasks/reports';
  return BASE;
}

function useDecimal() {
  const { numbers } = useLocaleSettings();
  return (value: string | number | null | undefined) => (value === null || value === undefined ? '' : formatDecimal(String(value), numbers));
}

/** A value as decimal text, or as money in the locale's own form when the figure is an amount (review L5). */
function useAmount() {
  const { locale, numbers } = useLocaleSettings();
  const decimal = useDecimal();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (value: string | null | undefined, currency?: string) => (value === null || value === undefined ? '' : currency ? formatMoney(value, currency, lang, numbers) : decimal(value));
}

/** A group's name in the reader's language (review L4), its key where it has none. */
function useGroupName() {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  return (g: { name: Record<string, string> | null; key: string | null }) => nameOf(g.name, locale) || g.key || t('exec.notAssigned');
}

/**
 * The dashboard asks for each tile on its own, in parallel (R-1398): the page shows every figure as soon as it is ready and waits only for the slowest, instead of for all of them in one answer.
 * The list of tiles is the definitions the caller is offered; a tile the server leaves out (pay without the salary class) simply does not appear.
 */
function Dashboard() {
  const { t } = useText();
  const { can } = useShell();
  const text = useNumberText();
  const refusal = useRefusal();
  useDocumentTitle(t('exec.title'));
  const allowed = can('hrm.executive_dashboard.read');
  const { company, setCompany, options } = useCompanyChoice();
  const [from, setFrom] = useState('');
  const [to, setTo] = useState('');
  const filter: ExecFilter = { companyId: company || undefined, from: from || undefined, to: to || undefined };
  const definitions = useQuery({ queryKey: ['hrm', 'executive', 'definitions'], queryFn: ({ signal }) => executiveApi.definitions(signal), enabled: allowed });
  const codes = (definitions.data?.definitions ?? []).map((d) => d.code);
  const tiles = useQueries({
    queries: codes.map((code) => ({ queryKey: ['hrm', 'executive', 'tile', code, filter], queryFn: ({ signal }: { signal: AbortSignal }) => executiveApi.dashboard({ ...filter, codes: code }, signal) })),
  });
  if (!allowed) return <div className="erp-page"><PageHeader title={t('exec.title')} /><EmptyState title={t('exec.denied')} /></div>;
  const first = tiles.find((q) => q.data)?.data;
  const failed = definitions.error ?? tiles.find((q) => q.isError)?.error;
  const loading = definitions.isPending || tiles.some((q) => q.isPending);
  const shown = tiles.flatMap((q) => q.data?.tiles ?? []);
  const pick = (set: (v: string) => void) => (v: { toString(): string } | null) => set(v ? v.toString() : '');
  const refresh = () => { void definitions.refetch(); tiles.forEach((q) => { void q.refetch(); }); };
  return (
    <div className="erp-page">
      <PageHeader title={t('exec.title')} description={t('exec.description')} />
      <div className="erp-stack">
        <form className="erp-row erp-hrd-filters" role="search" aria-label={t('exec.filters')} onSubmit={(e) => e.preventDefault()}>
          {options.length > 1 && <SelectField label={t('exec.company')} options={[{ id: ALL, label: t('exec.allCompanies') }, ...options]} value={company} onChange={setCompany} />}
          <DateField label={t('exec.from')} value={dayOf(from)} onChange={pick(setFrom)} />
          <DateField label={t('exec.to')} value={dayOf(to)} onChange={pick(setTo)} />
          <Button variant="secondary" icon={<RefreshCw size={16} aria-hidden="true" />} isPending={tiles.some((q) => q.isFetching && !q.isPending)} onPress={refresh}>{t('exec.refresh')}</Button>
        </form>
        {first && <p className="erp-muted" role="status">{t('exec.asOfNote', { time: text.dateTime(first.generatedAt), floor: text.count(first.floor) })}</p>}
        <Link href={`${BASE}/definitions`}>{t('exec.definitionsLink')}</Link>
        {loading && !failed && shown.length === 0 && <Skeleton lines={4} />}
        {failed && (isDenied(failed)
          ? <EmptyState title={t('exec.denied')} />
          : <ErrorPanel title={t('exec.title')} message={failed instanceof ApiProblem && failed.status === 404 ? t('exec.notFound') : refusal(failed)} />)}
        {!loading && !failed && shown.length === 0 && <EmptyState title={t('exec.empty')} />}
        {first && shown.length > 0 && (
          <div className="erp-hrd-grid" aria-busy={loading}>
            {shown.map((tile) => <TileView key={tile.code} tile={tile} floor={first.floor} filter={filter} />)}
            {first.map.offered && <MapTile companies={first.map.companies ?? []} eventLevel={first.map.eventLevelCompanies ?? []} preferred={company} />}
          </div>
        )}
      </div>
    </div>
  );
}

function ValueList({ entry, values, rates, currency }: { entry: { values: string[]; rates: Record<string, unknown> }; values: Record<string, string>; rates: Record<string, string | null> | null | undefined; currency?: string | undefined }) {
  const { t } = useText();
  const decimal = useDecimal();
  const amount = useAmount();
  return (
    <dl className="erp-hrd-figures">
      {entry.values.map((name) => (
        <div key={name} className="erp-row">
          <dt>{t(`exec.value.${name}` as MessageKey)}</dt>
          <dd className="erp-hrd-num"><bdi>{amount(values[name], currency)}</bdi></dd>
        </div>
      ))}
      {Object.keys(entry.rates).map((name) => (rates?.[name] === null || rates?.[name] === undefined ? null : (
        <div key={name} className="erp-row">
          <dt>{t(`exec.rate.${name}` as MessageKey)}</dt>
          <dd className="erp-hrd-num"><bdi>{t('exec.percent', { value: decimal(rates[name]) })}</bdi></dd>
        </div>
      )))}
    </dl>
  );
}

function TileView({ tile, floor, filter }: { tile: ExecTile; floor: number; filter: ExecFilter }) {
  const { t, server } = useText();
  const text = useNumberText();
  const decimal = useDecimal();
  const id = useId();
  const [how, setHow] = useState(false);
  const [level, setLevel] = useState<string | null>(null);
  const name = server(tile.nameKey) ?? tile.code;
  const levelName = (l: string) => t(`exec.level.${l}` as MessageKey);
  const suppressedText = t('exec.suppressedShort', { floor: text.count(floor) });
  const groupName = useGroupName();
  const restName = useRestName();
  return (
    <section className="erp-card erp-hrd-tile" aria-labelledby={id}>
      <div className="erp-hrd-tile-head"><h2 className="erp-hrd-tile-title" id={id}>{name}</h2></div>
      {tile.from && tile.to && <span className="erp-muted">{t('exec.period', { from: text.date(tile.from), to: text.date(tile.to) })}</span>}
      {!tile.available && <p className="erp-muted">{t(`exec.reason.${tile.reason ?? 'unavailable'}` as MessageKey)}</p>}
      {tile.available && tile.suppressed && <p className="erp-muted" role="note">{t('exec.suppressed', { floor: text.count(floor) })}</p>}
      {tile.available && !tile.suppressed && tile.partial && <p className="erp-muted" role="note">{t('exec.partial', { floor: text.count(floor) })}</p>}
      {tile.available && !tile.suppressed && tile.values && (
        <>
          <span className="erp-hrd-big"><bdi>{text.count(tile.people ?? 0)}</bdi> <span className="erp-muted">{t('exec.people')}</span></span>
          <ValueList entry={tile.definition} values={tile.values} rates={tile.rates} currency={tile.about?.currency ?? undefined} />
        </>
      )}
      {tile.byCurrency?.map((c) => (
        <div key={c.currency} role="group" aria-label={c.currency}>
          <p><strong><bdi>{c.currency}</bdi></strong>: <bdi>{text.count(c.people)}</bdi> <span className="erp-muted">{t('exec.people')}</span></p>
          <ValueList entry={tile.definition} values={c.values} rates={null} currency={c.currency} />
        </div>
      ))}
      {tile.byCurrency && tile.partial && <p className="erp-muted" role="note">{t('exec.partial', { floor: text.count(floor) })}</p>}
      {tile.about && <PayAbout about={tile.about} companies={!filter.companyId} />}
      {tile.breakdown && (
        <TableView caption={t('exec.drillCaption', { name, level: levelName(tile.breakdown.level) })} headers={[levelName(tile.breakdown.level), t('exec.people')]} numeric={[1]}
          rows={[...tile.breakdown.groups.map((g, i) => ({ key: g.key ?? `n${i}`, cells: [groupName(g), g.suppressed ? suppressedText : text.count(g.people ?? 0)] })),
            ...restRows(tile.breakdown.rest, () => [restName(tile.breakdown?.rest), tile.breakdown?.rest?.suppressed ? suppressedText : text.count(tile.breakdown?.rest?.people ?? 0)])]} />
      )}
      {tile.categories?.byGrade && (
        <TableView caption={t('exec.byGrade')} headers={[t('exec.group'), t('exec.people')]} numeric={[1]}
          rows={tile.categories.byGrade.map((g, i) => ({ key: g.key ?? `g${i}`, cells: [g.key ?? t('exec.notAssigned'), g.suppressed ? suppressedText : text.count(g.people ?? 0)] }))} />
      )}
      {tile.categories?.byEmployeeType && (
        <TableView caption={t('exec.byType')} headers={[t('exec.group'), t('exec.people')]} numeric={[1]}
          rows={tile.categories.byEmployeeType.map((g, i) => ({ key: g.key ?? `t${i}`, cells: [g.key ?? t('exec.notAssigned'), g.suppressed ? suppressedText : text.count(g.people ?? 0)] }))} />
      )}
      {tile.categories?.byLeaveType && (
        <TableView caption={t('exec.byLeaveType')} headers={[t('exec.leaveType'), t('exec.value.added'), t('exec.value.used'), t('exec.rate.utilisation')]} numeric={[1, 2, 3]}
          rows={tile.categories.byLeaveType.map((g) => ({
            key: `${g.leaveTypeCode}|${g.unit}`,
            cells: [`${g.leaveTypeCode} (${t(g.unit === 'hour' ? 'exec.unitHours' : 'exec.unitDays')})`,
              g.suppressed ? suppressedText : decimal(g.added), g.suppressed ? suppressedText : decimal(g.used), g.suppressed || g.utilisation === null ? '' : t('exec.percent', { value: decimal(g.utilisation) })],
          }))} />
      )}
      {tile.series && (
        <TableView caption={t('exec.trend')} headers={[t('exec.month'), t('exec.value.people'), t('exec.value.joiners'), t('exec.value.leavers')]} numeric={[1, 2, 3]}
          rows={tile.series.map((m) => ({ key: m.month, cells: [m.month, m.suppressed ? suppressedText : text.count(m.people ?? 0), m.suppressed ? '' : text.count(m.joiners ?? 0), m.suppressed ? '' : text.count(m.leavers ?? 0)] }))} />
      )}
      <div className="erp-row">
        <Button variant="secondary" aria-expanded={how} onPress={() => setHow((v) => !v)}>{how ? t('exec.hideHow') : t('exec.howCalculated')}</Button>
        {tile.individual && <Link href={individualHref(tile.individual)}>{t('exec.individuals')}</Link>}
      </div>
      {how && <Explanation definition={tile.definition} />}
      {tile.available && tile.levels.some((l) => l !== 'individual') && (
        <div className="erp-row" role="group" aria-label={t('exec.drillTo')}>
          {tile.levels.filter((l) => l !== 'individual').map((l) => (
            <Button key={l} variant={level === l ? 'primary' : 'secondary'} aria-pressed={level === l} onPress={() => setLevel(level === l ? null : l)}>{levelName(l)}</Button>
          ))}
        </div>
      )}
      {level && <Drill code={tile.code} name={name} level={level} filter={filter} floor={floor} entry={tile.definition} currency={tile.about?.currency ?? undefined} />}
      <p className="erp-muted">{t(tile.cacheable ? 'exec.offline' : 'exec.online')}</p>
    </section>
  );
}

/** What a pay figure adds up and what is not in it: the pay periods, several of them said as such, and the pay groups without a finished payroll. */
function PayAbout({ about, companies }: { about: NonNullable<ExecTile['about']>; companies: boolean }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { me } = useShell();
  const text = useNumberText();
  const company = (id: string) => { const c = companies && me.companies.length > 1 ? me.companies.find((x) => x.id === id) : undefined; return c ? ` (${companyName(c, locale)})` : ''; };
  const groups = about.notYetPaid.map((g) => `${g.name[locale === 'ur' ? 'ur' : 'en'] || g.name.en || g.code}${company(g.companyId)}`);
  return (
    <>
      {about.currency && <p className="erp-muted">{t('exec.currency', { currency: about.currency })}</p>}
      {about.periods.length > 0 && <p className="erp-muted">{t('exec.pay.periods', { n: about.periods.length, periods: about.periods.map((p) => t('exec.pay.range', { from: text.date(p.from), to: text.date(p.to) })).join('; ') })}</p>}
      {groups.length > 0 && <p role="note">{t('exec.pay.missing', { groups: groups.join(', ') })}</p>}
      {about.smallNotYetPaid > 0 && <p role="note">{t('exec.pay.missingSmall', { n: about.smallNotYetPaid, count: text.count(about.smallNotYetPaid) })}</p>}
    </>
  );
}

/** The one row of the small groups taken together, when there is one. */
function restRows(rest: ExecRest | null | undefined, cells: () => string[]) {
  return rest ? [{ key: 'rest', cells: cells() }] : [];
}

function useRestName() {
  const { t } = useText();
  const text = useNumberText();
  return (rest: ExecRest | null | undefined) => (rest && rest.truncated > 0 ? t('exec.restTruncated', { count: text.count(rest.truncated) }) : t('exec.rest'));
}

function Explanation({ definition }: { definition: ExecDefinition }) {
  const { t, server } = useText();
  const names = [...definition.values.map((v) => t(`exec.value.${v}` as MessageKey)), ...Object.keys(definition.rates).map((r) => t(`exec.rate.${r}` as MessageKey))];
  return (
    <div className="erp-stack" role="note">
      <p>{server(definition.definitionKey) ?? definition.definitionKey}</p>
      <p className="erp-muted">{t('exec.uses', { names: names.join(', ') })}</p>
    </div>
  );
}

function Drill({ code, name, level, filter, floor, entry, currency }: { code: string; name: string; level: string; filter: ExecFilter; floor: number; entry: ExecDefinition; currency?: string | undefined }) {
  const { t } = useText();
  const text = useNumberText();
  const amount = useAmount();
  const groupName = useGroupName();
  const restName = useRestName();
  const refusal = useRefusal();
  const drill = useQuery({ queryKey: ['hrm', 'executive', code, level, filter], queryFn: ({ signal }) => executiveApi.indicator(code, level, filter, signal) });
  const levelName = t(`exec.level.${level}` as MessageKey);
  if (drill.isPending) return <p className="erp-muted" role="status">{t('exec.drillLoading')}</p>;
  if (drill.isError) return <p className="erp-muted" role="alert">{drill.error instanceof ApiProblem && drill.error.status === 404 ? t('exec.notFound') : refusal(drill.error)}</p>;
  const groups: ExecGroup[] = drill.data.groups ?? [];
  if (drill.data.available === false) return <p className="erp-muted">{t(`exec.reason.${drill.data.reason ?? 'unavailable'}` as MessageKey)}</p>;
  if (drill.data.suppressed) return <p className="erp-muted" role="note">{t('exec.suppressed', { floor: text.count(floor) })}</p>;
  const columns = entry.values;
  const hidden = t('exec.suppressedShort', { floor: text.count(floor) });
  const rest = drill.data.rest;
  return (
    <>
      {drill.data.partial && <p className="erp-muted" role="note">{t('exec.partial', { floor: text.count(floor) })}</p>}
      <TableView caption={t('exec.drillCaption', { name, level: levelName })} headers={[levelName, t('exec.people'), ...columns.map((c) => t(`exec.value.${c}` as MessageKey))]} numeric={columns.map((_, i) => i + 1).concat(columns.length + 1)}
        rows={[...groups.map((g, i) => ({
          key: g.key ?? `n${i}`,
          cells: [groupName(g), g.suppressed ? hidden : text.count(g.people ?? 0), ...columns.map((c) => (g.values ? amount(g.values[c], currency) : ''))],
        })), ...restRows(rest, () => [restName(rest), rest?.suppressed ? hidden : text.count(rest?.people ?? 0), ...columns.map((c) => (rest?.values ? amount(rest.values[c], currency) : ''))])]} />
    </>
  );
}

function MapTile({ companies, eventLevel, preferred }: { companies: string[]; eventLevel: string[]; preferred: string }) {
  const { t } = useText();
  const { me } = useShell();
  const text = useNumberText();
  const refusal = useRefusal();
  const id = useId();
  const [company, setCompany] = useState(companies.includes(preferred) ? preferred : companies[0] ?? '');
  const [purpose, setPurpose] = useState('');
  const [asked, setAsked] = useState<{ company: string; purpose: string } | null>(null);
  const summary = useQuery({
    queryKey: ['hrm', 'executive', 'map', asked],
    queryFn: ({ signal }) => executiveApi.map(asked?.company ?? '', asked?.purpose || undefined, signal),
    enabled: asked !== null,
  });
  const { locale } = useLocaleSettings();
  const names = new Map((summary.data?.summary.sites ?? []).map((s) => [s.siteId, nameOf(s.name, locale) || s.code || s.siteId]));
  const companyName = (cid: string) => nameOf(me.companies.find((c) => c.id === cid)?.name, locale) || cid;
  return (
    <section className="erp-card erp-hrd-tile" aria-labelledby={id}>
      <div className="erp-hrd-tile-head"><h2 className="erp-hrd-tile-title" id={id}>{t('exec.map.title')}</h2></div>
      <p className="erp-muted">{t('exec.map.description')}</p>
      <form className="erp-stack" onSubmit={(e) => { e.preventDefault(); setAsked({ company, purpose }); }}>
        {companies.length > 1 && <SelectField label={t('exec.company')} options={companies.map((c) => ({ id: c, label: companyName(c) }))} value={company} onChange={setCompany} />}
        <TextField label={t('exec.map.purpose')} value={purpose} onChange={setPurpose} maxLength={500} />
        <Button type="submit" variant="secondary">{t('exec.map.show')}</Button>
      </form>
      {summary.isError && <p role="alert" className="erp-muted">{refusal(summary.error)}</p>}
      {summary.data && summary.data.summary.bySite.length === 0 && <p className="erp-muted">{t('exec.map.none')}</p>}
      {summary.data && summary.data.summary.bySite.length > 0 && (
        <TableView caption={t('exec.map.title')} headers={[t('exec.map.site'), t('exec.map.punches'), t('exec.people'), t('exec.map.inside'), t('exec.map.outside'), t('exec.map.atFieldDuty'), t('exec.map.exceptions'), t('exec.map.sentLater')]} numeric={[1, 2, 3, 4, 5, 6, 7]}
          rows={summary.data.summary.bySite.map((s, i) => ({
            key: s.siteId ?? `s${i}`,
            cells: [s.siteId ? names.get(s.siteId) ?? s.siteId : t('exec.notAssigned'), ...(s.suppressed
              ? [t('exec.suppressedShort', { floor: text.count(summary.data.floor) }), '', '', '', '', '', '']
              : [text.count(s.punches ?? 0), text.count(s.people ?? 0), text.count(s.inside ?? 0), text.count(s.outside ?? 0), text.count(s.atFieldDuty ?? 0), text.count(s.exceptions ?? 0), text.count(s.sentLater ?? 0)])],
          }))} />
      )}
      {eventLevel.includes(company) && <Link href="/time/map">{t('exec.map.eventLevel')}</Link>}
    </section>
  );
}

function Definitions() {
  const { t, server } = useText();
  const { can } = useShell();
  const refusal = useRefusal();
  useDocumentTitle(t('exec.definitions.title'));
  const allowed = can('hrm.executive_dashboard.read');
  const list = useQuery({ queryKey: ['hrm', 'executive', 'definitions'], queryFn: ({ signal }) => executiveApi.definitions(signal), enabled: allowed });
  const back = <Link href={BASE}>{t('exec.definitions.back')}</Link>;
  if (!allowed) return <div className="erp-page"><PageHeader title={t('exec.definitions.title')} /><EmptyState title={t('exec.denied')} /></div>;
  return (
    <div className="erp-page">
      <PageHeader title={t('exec.definitions.title')} description={t('exec.definitions.description')} />
      <div className="erp-stack">
        {back}
        {list.isPending && <Skeleton lines={4} />}
        {list.isError && (isDenied(list.error) ? <EmptyState title={t('exec.denied')} /> : <ErrorPanel title={t('exec.definitions.title')} message={refusal(list.error)} />)}
        {list.data && list.data.definitions.length === 0 && <EmptyState title={t('exec.definitions.none')} />}
        {list.data?.definitions.map((d) => (
          <section key={d.code} className="erp-card erp-hrd-tile" aria-labelledby={`def-${d.code}`}>
            <h2 className="erp-hrd-tile-title" id={`def-${d.code}`}>{server(d.nameKey) ?? d.code}</h2>
            <p>{server(d.definitionKey) ?? d.definitionKey}</p>
            <dl className="erp-hrd-figures">
              <div className="erp-row"><dt>{t('exec.definitions.values')}</dt><dd>{d.values.map((v) => t(`exec.value.${v}` as MessageKey)).join(', ')}</dd></div>
              {Object.keys(d.rates).length > 0 && <div className="erp-row"><dt>{t('exec.definitions.rates')}</dt><dd>{Object.keys(d.rates).map((r) => t(`exec.rate.${r}` as MessageKey)).join(', ')}</dd></div>}
              {d.levels.length > 0 && <div className="erp-row"><dt>{t('exec.definitions.levels')}</dt><dd>{d.levels.map((l) => t(`exec.level.${l}` as MessageKey)).join(', ')}</dd></div>}
            </dl>
            {d.fieldClass === 'salary' && <p className="erp-muted">{t('exec.definitions.payClass')}</p>}
            <p className="erp-muted">{t('exec.definitions.requirement', { code: d.requirement })}</p>
          </section>
        ))}
      </div>
    </div>
  );
}
