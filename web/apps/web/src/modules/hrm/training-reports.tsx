// The "Reports" tab (slice S1.50b; FR-HRM-LND-07): three small tables, hours and cost by unit for a date range, compliance by unit, and expiring certifications by unit. Cost is a list of
// currency and exact decimal amount per row; it is shown through the money formatter with its currency, never added across currencies and never as a floating-point number.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { Banner, Button, DateField, EmptyState, ErrorPanel, ScrollRegion, Skeleton } from '@erp/ui';
import { formatDecimal, formatInteger, formatMoney, useLocaleSettings, useText } from '@erp/i18n';
import { trainingApi, type Money } from '../../api/training';
import { isForbidden, useLearningRefusal } from './learning-parts';
import { trimZeros } from './learning-model';
import { pctText } from './training-model';
import './learning.css';
import './training-messages';

const iso = (d: Date) => d.toISOString().slice(0, 10);
/** The calendar year to date, as the default range. */
function defaultRange(): { from: string; to: string } {
  const now = new Date();
  return { from: `${now.getUTCFullYear()}-01-01`, to: iso(now) };
}

function useFormat() {
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    int: (n: number) => formatInteger(n, numbers),
    dec: (v: string) => formatDecimal(trimZeros(v), numbers),
    money: (m: Money) => formatMoney(m.amount, m.currency, lang, numbers),
  };
}

function CostCell({ cost }: { cost: Money[] }) {
  const { t } = useText();
  const f = useFormat();
  if (cost.length === 0) return <span className="erp-muted">{t('trn.none')}</span>;
  return <>{cost.map((m) => <div key={m.currency}><bdi>{f.money(m)}</bdi></div>)}</>;
}

function Section({ title, children }: { title: string; children: React.ReactNode }) {
  return <section className="erp-stack" aria-label={title}><h2>{title}</h2>{children}</section>;
}

function useFailure() {
  const { t } = useText();
  const refusal = useLearningRefusal();
  return (error: unknown) => (isForbidden(error) ? t('trn.denied.body') : refusal(error));
}

function HoursCost() {
  const { t } = useText();
  const f = useFormat();
  const failure = useFailure();
  const [range, setRange] = useState(defaultRange);
  const invalid = range.to < range.from;
  const data = useQuery({ queryKey: ['hrm', 'training', 'report', 'hours', range.from, range.to], queryFn: ({ signal }) => trainingApi.hoursCost(range.from, range.to, signal), enabled: !invalid });
  const title = t('trn.reports.hours');
  return (
    <Section title={title}>
      <div className="erp-lrn-fields" role="group" aria-label={t('trn.reports.range')}>
        <DateField label={t('trn.reports.from')} value={range.from ? parseDate(range.from) : null} onChange={(v) => setRange((r) => ({ ...r, from: v ? v.toString() : '' }))} />
        <DateField label={t('trn.reports.to')} value={range.to ? parseDate(range.to) : null} onChange={(v) => setRange((r) => ({ ...r, to: v ? v.toString() : '' }))} />
      </div>
      {invalid && <Banner tone="danger" title={t('trn.rpt.rangeInvalid')}>{null}</Banner>}
      {!invalid && data.isPending && <Skeleton lines={4} />}
      {data.isError && <ErrorPanel title={t('trn.reports.error')} message={failure(data.error)} action={<Button onPress={() => { void data.refetch(); }}>{t('trn.retry')}</Button>} />}
      {data.data && data.data.rows.length === 0 && <EmptyState title={t('trn.reports.empty')}>{null}</EmptyState>}
      {data.data && data.data.rows.length > 0 && (
        <ScrollRegion label={title}>
          <table className="erp-table erp-lrn-table">
            <caption className="erp-visually-hidden">{title}</caption>
            <thead><tr><th scope="col">{t('trn.col.unit')}</th><th scope="col">{t('trn.rpt.people')}</th><th scope="col">{t('trn.rpt.records')}</th><th scope="col">{t('trn.rpt.hours')}</th><th scope="col">{t('trn.rpt.cost')}</th></tr></thead>
            <tbody>
              {data.data.rows.map((r) => (
                <tr key={r.unitId ?? 'none'}>
                  <th scope="row">{r.unitName ? <bdi>{r.unitName}</bdi> : <span className="erp-muted">{t('trn.reports.noUnit')}</span>}</th>
                  <td>{f.int(r.people)}</td><td>{f.int(r.records)}</td><td>{f.dec(r.hours)}</td><td><CostCell cost={r.cost} /></td>
                </tr>))}
            </tbody>
            <tfoot><tr>
              <th scope="row">{t('trn.reports.totals')}</th><td /><td>{f.int(data.data.totals.records)}</td><td>{f.dec(data.data.totals.hours)}</td><td><CostCell cost={data.data.totals.cost} /></td>
            </tr></tfoot>
          </table>
        </ScrollRegion>)}
    </Section>
  );
}

function ComplianceByUnit() {
  const { t } = useText();
  const f = useFormat();
  const failure = useFailure();
  const data = useQuery({ queryKey: ['hrm', 'training', 'report', 'compliance'], queryFn: ({ signal }) => trainingApi.compliance(signal) });
  const title = t('trn.reports.compliance');
  const pct = (v: string | null) => { const p = pctText(v); return p === null ? '' : t('trn.rpt.pctValue', { value: f.dec(p) }); };
  return (
    <Section title={title}>
      <p className="erp-small erp-muted">{t('trn.reports.compliance.help')}</p>
      {data.isPending && <Skeleton lines={4} />}
      {data.isError && <ErrorPanel title={t('trn.reports.error')} message={failure(data.error)} action={<Button onPress={() => { void data.refetch(); }}>{t('trn.retry')}</Button>} />}
      {data.data && data.data.rows.length === 0 && <EmptyState title={t('trn.reports.empty')}>{null}</EmptyState>}
      {data.data && data.data.rows.length > 0 && (
        <ScrollRegion label={title}>
          <table className="erp-table erp-lrn-table">
            <caption className="erp-visually-hidden">{title}</caption>
            <thead><tr>
              <th scope="col">{t('trn.col.unit')}</th><th scope="col">{t('trn.rpt.employees')}</th><th scope="col">{t('trn.rpt.completed')}</th><th scope="col">{t('trn.rpt.renewalAhead')}</th><th scope="col">{t('trn.rpt.due')}</th>
              <th scope="col">{t('trn.rpt.overdue')}</th><th scope="col">{t('trn.rpt.waived')}</th><th scope="col">{t('trn.rpt.pct')}</th>
            </tr></thead>
            <tbody>
              {data.data.rows.map((r) => (
                <tr key={r.unitId ?? 'none'}>
                  <th scope="row">{r.unitName ? <bdi>{r.unitName}</bdi> : <span className="erp-muted">{t('trn.reports.noUnit')}</span>}</th>
                  <td>{f.int(r.employees)}</td><td>{f.int(r.completed)}</td><td>{f.int(r.renewalAhead)}</td><td>{f.int(r.due)}</td><td>{f.int(r.overdue)}</td><td>{f.int(r.waived)}</td><td>{pct(r.compliancePct)}</td>
                </tr>))}
            </tbody>
            <tfoot><tr>
              <th scope="row">{t('trn.reports.totals')}</th><td>{f.int(data.data.totals.employees)}</td><td>{f.int(data.data.totals.completed)}</td><td>{f.int(data.data.totals.renewalAhead)}</td><td>{f.int(data.data.totals.due)}</td>
              <td>{f.int(data.data.totals.overdue)}</td><td>{f.int(data.data.totals.waived)}</td><td>{pct(data.data.totals.compliancePct)}</td>
            </tr></tfoot>
          </table>
        </ScrollRegion>)}
    </Section>
  );
}

function ExpiringByUnit() {
  const { t } = useText();
  const f = useFormat();
  const failure = useFailure();
  const data = useQuery({ queryKey: ['hrm', 'training', 'report', 'expiring'], queryFn: ({ signal }) => trainingApi.expiring(signal) });
  const title = t('trn.reports.expiring');
  return (
    <Section title={title}>
      {data.isPending && <Skeleton lines={4} />}
      {data.isError && <ErrorPanel title={t('trn.reports.error')} message={failure(data.error)} action={<Button onPress={() => { void data.refetch(); }}>{t('trn.retry')}</Button>} />}
      {data.data && data.data.byUnit.length === 0 && <EmptyState title={t('trn.reports.empty')}>{null}</EmptyState>}
      {data.data && data.data.byUnit.length > 0 && (
        <ScrollRegion label={title}>
          <table className="erp-table erp-lrn-table">
            <caption className="erp-visually-hidden">{title}</caption>
            <thead><tr><th scope="col">{t('trn.col.unit')}</th><th scope="col">{t('trn.rpt.expiring')}</th><th scope="col">{t('trn.rpt.expired')}</th><th scope="col">{t('trn.rpt.valid')}</th></tr></thead>
            <tbody>
              {data.data.byUnit.map((r) => (
                <tr key={r.unitId ?? 'none'}>
                  <th scope="row">{r.unitName ? <bdi>{r.unitName}</bdi> : <span className="erp-muted">{t('trn.reports.noUnit')}</span>}</th>
                  <td>{f.int(r.expiring)}</td><td>{f.int(r.expired)}</td><td>{f.int(r.valid)}</td>
                </tr>))}
            </tbody>
          </table>
        </ScrollRegion>)}
    </Section>
  );
}

export function ReportsTab() {
  return <div className="erp-stack"><HoursCost /><ComplianceByUnit /><ExpiringByUnit /></div>;
}
