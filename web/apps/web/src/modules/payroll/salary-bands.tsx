// Salary bands (slice S1.97 item 1; FR-HRM-CMP-01, POS-06, GHR-06): the pay range of each grade and currency on a day, the grades without one, the ranges that start later, a new range from a date, and
// who is paid outside the range. A range is never edited: a later one ends it (R-2943). The report is asked for by a press, because every look at it is logged (R-2942). Every rule and figure is the server's.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { lost } from '../../api/client';
import { StaleNote } from '../../app/answer';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, PageHeader, ScrollRegion, SelectField, StatusChip, Tabs, TextField, useToast, type Status } from '@erp/ui';
import { useText } from '@erp/i18n';
import { salaryApi, type Band, type BandReportRow, type BandStatus, type GradeOf } from '../../api/salary';
import { useShell } from '../../shell/context';
import { decimalText, isDay } from './salary-model';
import { ChangeDialog, CompanySelect, CONFIDENTIAL, DayField, LoadProblem, Loading, SALARY_KEY, useCompanies, useShown, useTodayIso } from './salary-parts';
import './salary-bands-messages';

const KEY = [...SALARY_KEY, 'bands'];
const CHIP: Record<BandStatus, Status> = { below: 'rejected', above: 'on_hold', no_band: 'info', no_salary: 'info', inside: 'approved' };
/** What the report shows: the people outside their range first (R-2942). */
const VIEWS = ['outside', 'below', 'above', 'no_band', 'no_salary', 'inside', 'all'] as const;
type View = (typeof VIEWS)[number];
const PAGE = 100;

export default function SalaryBandsScreen() {
  const { t } = useText();
  const { can } = useShell();
  const companies = useCompanies('hrm.comp.bands.read');
  const [picked, setPicked] = useState<string | null>(null);
  const companyId = picked ?? companies.inHand;
  useDocumentTitle(t('band.title'));
  const tabs = companyId === null ? [] : [
    { id: 'bands', title: t('band.tab.bands'), content: <Bands key={companyId} companyId={companyId} /> },
    ...(can('hrm.pay.compensation.read', companyId) && can('hrm.pay_components.read', companyId) ? [{ id: 'report', title: t('band.tab.report'), content: <Report key={companyId} companyId={companyId} /> }] : []),
  ];
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('band.title')} description={t('band.description')} />
      <CompanySelect options={companies.options} value={companyId} onChange={setPicked} />
      {companyId === null ? <EmptyState title={t('band.denied')} /> : <Tabs label={t('band.title')} tabs={tabs} />}
    </div>
  );
}

const useGradeName = () => {
  const shown = useShown();
  return (g: { code?: string | undefined; name?: Record<string, string> | undefined }) => [g.code, g.name ? shown.name(g.name) : ''].filter(Boolean).join(' ');
};

/** The day is typed above what it asks for and read by a press, as in the report: each reading shows amounts and is logged, and a field that goes while the page reads cannot be typed in (R-3084). */
function Bands({ companyId }: { companyId: string }) {
  const { t } = useText();
  const [day, setDay] = useState(useTodayIso());
  const [asOf, setAsOf] = useState('');
  return (
    <div className="erp-stack">
      <form className="erp-row erp-wrap" onSubmit={(e) => { e.preventDefault(); if (isDay(day)) setAsOf(day); }}>
        <DayField label={t('band.asOf')} value={day} onChange={setDay} />
        <Button type="submit" variant="secondary" isDisabled={!isDay(day)}>{t('band.report.show')}</Button>
      </form>
      <BandsOf key={asOf} companyId={companyId} asOf={asOf} />
    </div>
  );
}

function BandsOf({ companyId, asOf }: { companyId: string; asOf: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const shown = useShown();
  const gradeName = useGradeName();
  const [adding, setAdding] = useState(false);
  const list = useQuery({ queryKey: [...KEY, companyId, asOf], ...CONFIDENTIAL, queryFn: ({ signal }) => salaryApi.bands(companyId, asOf, signal) });
  // What starts after the day on show; the ranges' own read has the grade's id only, the name comes from the answer above.
  const mayList = can('hrm.salary_bands.read', companyId);
  const later = useQuery({ queryKey: [...KEY, 'later', companyId], ...CONFIDENTIAL, enabled: mayList, queryFn: ({ signal }) => salaryApi.allBands(companyId, signal) });
  if (list.isPending) return <Loading />;
  if (list.data === undefined || lost(list)) return <LoadProblem error={list.error} retry={() => { void list.refetch(); }} />;
  const { bands, gradesWithoutBand } = list.data;
  const grades = new Map<string, GradeOf>([...gradesWithoutBand, ...bands.map((b) => ({ id: b.gradeId, code: b.gradeCode ?? '', name: b.gradeName ?? {} }))].map((g) => [g.id, g]));
  const coming = (later.data ?? []).filter((b) => b.validFrom > list.data.asOf).sort((a, b) => a.validFrom.localeCompare(b.validFrom));
  const nameOf = (b: Band) => gradeName(grades.get(b.gradeId) ?? {});
  return (
    <div className="erp-stack">
      {writable && can('hrm.salary_bands.create', companyId) && grades.size > 0 && <div><Button variant="primary" onPress={() => setAdding(true)}>{t('band.new')}</Button></div>}
      <StaleNote query={list} />
      {bands.length === 0 ? <EmptyState title={t('band.none', { day: shown.day(list.data.asOf) })} /> : <BandTable label={t('band.table', { day: shown.day(list.data.asOf) })} rows={bands} nameOf={nameOf} />}
      {gradesWithoutBand.length > 0 && <Banner tone="info" title={t('band.without')}>{gradesWithoutBand.map((g) => gradeName(g)).join(', ')}</Banner>}
      {later.isError && <Banner tone="info">{t('band.coming.unread')}</Banner>}
      {coming.length > 0 && <><h2 className="erp-h2">{t('band.coming')}</h2><BandTable label={t('band.coming')} rows={coming} nameOf={nameOf} /></>}
      {adding && <NewBand companyId={companyId} grades={[...grades.values()]} onClose={() => setAdding(false)} />}
    </div>
  );
}

function BandTable({ label, rows, nameOf }: { label: string; rows: Band[]; nameOf: (b: Band) => string }) {
  const { t } = useText();
  const shown = useShown();
  const money = (value: string | undefined, b: Band) => (value === undefined ? t('sal.hidden') : shown.money(value, b.currencyCode));
  return (
    <ScrollRegion label={label}>
      <table className="erp-table erp-run-table" aria-label={label}>
        <thead><tr>
          <th scope="col">{t('band.grade')}</th><th scope="col" className="erp-run-num">{t('band.minimum')}</th><th scope="col" className="erp-run-num">{t('band.midpoint')}</th>
          <th scope="col" className="erp-run-num">{t('band.maximum')}</th><th scope="col">{t('band.from')}</th><th scope="col">{t('band.until')}</th>
        </tr></thead>
        <tbody>{rows.map((b) => (
          <tr key={b.id}>
            <th scope="row"><bdi>{nameOf(b)}</bdi></th>
            <td className="erp-run-num">{money(b.minimum, b)}</td><td className="erp-run-num">{money(b.midpoint, b)}</td><td className="erp-run-num">{money(b.maximum, b)}</td>
            <td>{shown.day(b.validFrom)}</td><td>{b.validTo ? shown.day(b.validTo) : t('band.open')}</td>
          </tr>
        ))}</tbody>
      </table>
    </ScrollRegion>
  );
}

const RANGE = ['minimum', 'midpoint', 'maximum'] as const;

function NewBand({ companyId, grades, onClose }: { companyId: string; grades: GradeOf[]; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const shown = useShown();
  const gradeName = useGradeName();
  const queryClient = useQueryClient();
  const [gradeId, setGrade] = useState<string | null>(null);
  const [currency, setCurrency] = useState('');
  const [range, setRange] = useState({ minimum: '', midpoint: '', maximum: '' });
  const [from, setFrom] = useState('');
  const [tried, setTried] = useState(false);
  const digits = RANGE.map((k) => decimalText(range[k]));
  return (
    <ChangeDialog title={t('band.new')} action={t('sal.save')} help={t('band.new.help')} onClose={onClose}
      ready={() => { setTried(true); return gradeId !== null && isDay(from) && !digits.includes(null); }}
      send={() => salaryApi.setBand({ companyId, gradeId: gradeId ?? '', currencyCode: currency.trim().toUpperCase(), minimum: digits[0] ?? '', midpoint: digits[1] ?? '', maximum: digits[2] ?? '', validFrom: from })}
      onDone={async () => { toast.success(t('band.saved', { day: shown.day(from) })); onClose(); await queryClient.invalidateQueries({ queryKey: KEY }); }}>
      <SelectField label={t('band.grade')} isRequired options={grades.map((g) => ({ id: g.id, label: gradeName(g) }))} value={gradeId} onChange={setGrade} error={tried && gradeId === null ? t('sal.need.choice') : null} />
      <TextField label={t('band.currency')} help={t('band.currency.help')} isCode maxLength={3} value={currency} onChange={setCurrency} />
      {RANGE.map((k) => (
        <TextField key={k} label={t(`band.${k}`)} isRequired autoComplete="off" maxLength={24} value={range[k]} onChange={(v) => setRange({ ...range, [k]: v })} error={tried && decimalText(range[k]) === null ? t('sal.need.number') : null} />
      ))}
      <DayField label={t('band.from')} value={from} onChange={setFrom} error={tried && !isDay(from) ? t('sal.need.choice') : null} />
    </ChangeDialog>
  );
}

function Report({ companyId }: { companyId: string }) {
  const { t } = useText();
  const [componentId, setComponent] = useState<string | null>(null);
  const [day, setDay] = useState('');
  const [asked, setAsked] = useState<{ componentId: string; day: string; at: number } | null>(null);
  const components = useQuery({ queryKey: [...SALARY_KEY, 'components', companyId], queryFn: ({ signal }) => salaryApi.components(companyId, signal) });
  if (components.isPending) return <Loading />;
  if (components.data === undefined || lost(components)) return <LoadProblem error={components.error} retry={() => { void components.refetch(); }} />;
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('band.report.help')}</p>
      <div className="erp-row erp-wrap">
        <SelectField label={t('band.report.component')} options={components.data.filter((c) => c.isActive && c.kind === 'earning').map((c) => ({ id: c.id, label: c.code }))} value={componentId} onChange={(id) => { setComponent(id); setAsked(null); }} />
        <DayField label={t('band.report.day')} isRequired={false} value={day} onChange={(d) => { setDay(d); setAsked(null); }} />
        <Button variant="primary" isDisabled={componentId === null || (day !== '' && !isDay(day))} onPress={() => { if (componentId) setAsked({ componentId, day, at: (asked?.at ?? 0) + 1 }); }}>{t('band.report.show')}</Button>
      </div>
      {asked && <People key={asked.at} companyId={companyId} {...asked} />}
    </div>
  );
}

function People({ companyId, componentId, day, at }: { companyId: string; componentId: string; day: string; at: number }) {
  const { t } = useText();
  const shown = useShown();
  const { can } = useShell();
  const gradeName = useGradeName();
  const [view, setView] = useState<View>('outside');
  const [limit, setLimit] = useState(PAGE);
  const report = useQuery({ queryKey: [...KEY, 'report', companyId, componentId, day, at], ...CONFIDENTIAL, queryFn: ({ signal }) => salaryApi.bandReport(companyId, componentId, day, signal) });
  const bands = useQuery({ queryKey: [...KEY, companyId, report.data?.asOf ?? ''], ...CONFIDENTIAL, enabled: report.isSuccess, queryFn: ({ signal }) => salaryApi.bands(companyId, report.data?.asOf ?? '', signal) });
  const fits = (r: BandReportRow) => view === 'all' || r.status === view || (view === 'outside' && (r.status === 'below' || r.status === 'above'));
  const matching = (report.data?.rows ?? []).filter(fits);
  const rows = matching.slice(0, limit);
  // The names of the people on show, a hundred at a time, with the reader's own rights.
  const from = Math.floor((Math.max(rows.length, 1) - 1) / PAGE) * PAGE;
  const ids = rows.slice(from).map((r) => r.employmentId);
  const [names, setNames] = useState<Record<string, string>>({});
  const people = useQuery({
    queryKey: [...KEY, 'people', ids], ...CONFIDENTIAL, enabled: ids.length > 0 && can('hrm.employments.read'),
    queryFn: async ({ signal }) => {
      const found = Object.fromEntries((await salaryApi.people(ids, signal)).items.map((p) => [p.id, [p.person?.firstName, p.person?.middleName, p.person?.lastName].filter(Boolean).join(' ')]));
      setNames((now) => ({ ...now, ...found }));
      return found;
    },
  });
  if (report.isPending) return <Loading />;
  if (report.isError) return <LoadProblem error={report.error} retry={() => { void report.refetch(); }} />;
  const s = report.data.summary;
  const counts: Record<View, number> = { outside: s.below + s.above, below: s.below, above: s.above, no_band: s.noBand, no_salary: s.noSalary, inside: s.inside, all: s.total };
  const grades = new Map([...(bands.data?.gradesWithoutBand ?? []), ...(bands.data?.bands ?? []).map((b) => ({ id: b.gradeId, code: b.gradeCode ?? '', name: b.gradeName ?? {} }))].map((g) => [g.id, g]));
  const money = (value: string | undefined, r: BandReportRow) => (value === undefined ? '' : shown.money(value, r.currencyCode ?? ''));
  // A range the reader's rules hide takes both ratios with it (R-3093).
  const hidden = (r: BandReportRow) => ['below', 'inside', 'above'].includes(r.status) && r.minimum === undefined;
  const range = (value: string | null | undefined, r: BandReportRow, text: (v: string) => string) => (hidden(r) ? t('sal.hidden') : value ? text(value) : '');
  const label = t('band.report.table', { component: report.data.basisComponentCode, day: shown.day(report.data.asOf) });
  return (
    <div className="erp-stack">
      <SelectField label={t('band.report.view')} options={VIEWS.map((v) => ({ id: v, label: t('band.report.viewOf', { view: t(`band.view.${v}`), count: counts[v] }) }))} value={view} onChange={(v) => { setView(v as View); setLimit(PAGE); }} />
      {people.isError && <Banner tone="info">{t('band.report.noNames')}</Banner>}
      {rows.length === 0 ? <EmptyState title={t('band.report.nobody')} /> : (
        <ScrollRegion label={label}>
          <table className="erp-table erp-run-table" aria-label={label}>
            <thead><tr>
              <th scope="col">{t('sal.col.employee')}</th><th scope="col">{t('band.grade')}</th><th scope="col">{t('band.report.place')}</th><th scope="col" className="erp-run-num">{t('band.report.pay')}</th>
              <th scope="col" className="erp-run-num">{t('band.minimum')}</th><th scope="col" className="erp-run-num">{t('band.maximum')}</th><th scope="col" className="erp-run-num">{t('band.report.compa')}</th><th scope="col" className="erp-run-num">{t('band.report.penetration')}</th>
            </tr></thead>
            <tbody>{rows.map((r) => (
              <tr key={r.employmentId}>
                <th scope="row"><bdi>{[r.employeeNo, names[r.employmentId]].filter(Boolean).join(' ')}</bdi></th>
                <td><bdi>{r.gradeId ? gradeName(grades.get(r.gradeId) ?? {}) : t('band.report.noGrade')}</bdi></td>
                <td><StatusChip status={CHIP[r.status] ?? 'info'} label={t(`band.view.${r.status}`)} /></td>
                <td className="erp-run-num">{money(r.salary, r)}</td><td className="erp-run-num">{range(r.minimum, r, (v) => money(v, r))}</td><td className="erp-run-num">{range(r.maximum, r, (v) => money(v, r))}</td>
                <td className="erp-run-num">{range(r.compaRatio, r, shown.decimal)}</td><td className="erp-run-num">{range(r.rangePenetration, r, shown.decimal)}</td>
              </tr>
            ))}</tbody>
          </table>
        </ScrollRegion>
      )}
      {matching.length > rows.length && <div><Button variant="secondary" onPress={() => setLimit(limit + PAGE)}>{t('band.report.more', { left: matching.length - rows.length })}</Button></div>}
    </div>
  );
}
