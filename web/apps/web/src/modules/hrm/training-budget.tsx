// Training budget against actual (slice S1.73e over S1.73d; FR-HRM-LND-09): a tab of `/learning/compliance`. By unit: the budget the company set, what the seats held in that year cost (never added across
// currencies) and what remains when one currency makes them comparable; the months and courses of a unit open below it.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, ScrollRegion, Skeleton, TextField } from '@erp/ui';
import { formatMoney, useLocaleSettings, useText } from '@erp/i18n';
import { trainingApi, type BudgetRow, type Money } from '../../api/training';
import { isForbidden, useLearningRefusal } from './learning-parts';
import './learning.css';
import './training-messages';

export function BudgetTab() {
  const { t } = useText();
  const { locale, numbers } = useLocaleSettings();
  const refusal = useLearningRefusal();
  const [year, setYear] = useState(String(new Date().getUTCFullYear()));
  const [open, setOpen] = useState<string | null>(null);
  const valid = /^\d{4}$/.test(year) && Number(year) >= 2000 && Number(year) <= 2200;
  const data = useQuery({ queryKey: ['hrm', 'training', 'report', 'budget', year], enabled: valid, queryFn: ({ signal }) => trainingApi.budgetActual(Number(year), signal) });
  const lang = locale === 'ur' ? 'ur' : 'en';
  const money = (list: Money[]) => list.map((m) => <div key={m.currency}><bdi>{formatMoney(m.amount, m.currency, lang, numbers)}</bdi></div>);
  const key = (r: BudgetRow) => r.unitId ?? 'none';
  const name = (r: BudgetRow) => r.unitName ?? t('trn.budget.noUnit');
  const shown = data.data?.rows.find((r) => key(r) === open);
  const amount = (value: string | null, row: BudgetRow) => (value === null || !row.actual[0] ? '' : formatMoney(value, row.actual[0].currency, lang, numbers));
  return (
    <div className="erp-stack">
      <div className="erp-lrn-fields"><TextField label={t('trn.budget.year')} value={year} onChange={setYear} inputMode="numeric" maxLength={4} isCode {...(valid ? {} : { error: t('trn.budget.yearInvalid') })} /></div>
      {valid && data.isPending && <Skeleton lines={5} />}
      {data.isError && (isForbidden(data.error) ? <EmptyState title={t('trn.denied')}>{t('trn.denied.body')}</EmptyState>
        : <ErrorPanel message={refusal(data.error)} action={<Button onPress={() => { void data.refetch(); }}>{t('lrn.retry')}</Button>} />)}
      {data.data && (data.data.rows.length === 0 ? <EmptyState title={t('trn.budget.empty')}>{t('trn.budget.empty.body')}</EmptyState> : (
        <>
          {data.data.rows.some((r) => r.budget !== null && !r.comparable) && <Banner tone="info" title={t('trn.budget.mixed')}>{null}</Banner>}
          <ScrollRegion label={t('trn.tab.budget')}>
            <table className="erp-table erp-lrn-table">
              <caption className="erp-visually-hidden">{t('trn.tab.budget')}</caption>
              <thead><tr><th scope="col">{t('trn.budget.unit')}</th><th scope="col">{t('trn.budget.budget')}</th><th scope="col">{t('trn.budget.actual')}</th><th scope="col">{t('trn.budget.remaining')}</th><th scope="col"><span className="erp-visually-hidden">{t('lrn.field.actions')}</span></th></tr></thead>
              <tbody>
                {data.data.rows.map((r) => (
                  <tr key={key(r)}>
                    <th scope="row"><bdi>{name(r)}</bdi></th>
                    <td><bdi>{amount(r.budget, r)}</bdi></td>
                    <td>{money(r.actual)}</td>
                    <td><bdi>{amount(r.remaining, r)}</bdi></td>
                    <td><Button aria-expanded={open === key(r)} aria-label={t('trn.budget.detailFor', { unit: name(r) })} onPress={() => setOpen(open === key(r) ? null : key(r))}>{t('trn.budget.detail')}</Button></td>
                  </tr>))}
              </tbody>
            </table>
          </ScrollRegion>
          {shown && (
            <section className="erp-stack" aria-label={t('trn.budget.detailFor', { unit: name(shown) })}>
              <h2><bdi>{name(shown)}</bdi></h2>
              <ScrollRegion label={t('trn.budget.byMonth')}>
                <table className="erp-table erp-lrn-table"><caption>{t('trn.budget.byMonth')}</caption>
                  <thead><tr><th scope="col">{t('trn.budget.month')}</th><th scope="col">{t('trn.budget.actual')}</th></tr></thead>
                  <tbody>{shown.byMonth.map((m) => <tr key={m.month}><th scope="row">{new Intl.DateTimeFormat(lang, { month: 'long', timeZone: 'UTC' }).format(new Date(Date.UTC(2000, Number(m.month) - 1, 1)))}</th><td>{money(m.cost)}</td></tr>)}</tbody>
                </table>
              </ScrollRegion>
              <ScrollRegion label={t('trn.budget.byCourse')}>
                <table className="erp-table erp-lrn-table"><caption>{t('trn.budget.byCourse')}</caption>
                  <thead><tr><th scope="col">{t('trn.budget.course')}</th><th scope="col">{t('trn.budget.actual')}</th></tr></thead>
                  <tbody>{shown.byCourse.map((c) => <tr key={c.courseId}><th scope="row"><bdi>{c.courseCode}</bdi></th><td>{money(c.cost)}</td></tr>)}</tbody>
                </table>
              </ScrollRegion>
            </section>)}
        </>))}
    </div>
  );
}
