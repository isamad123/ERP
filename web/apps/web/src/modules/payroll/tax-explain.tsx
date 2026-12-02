// "Tax explained" (slice S1.36b Build item 13; FR-HRM-PAY-20, GHR-06): the income tax of one pay result in plain words: what was taxable this period, what the rest of the year is expected
// to bring, the year's income and tax, what was already deducted (here and by previous employers), how the rest is spread over the periods left, and any year-end or leaver adjustment.
// Every figure is the server's, worked out again from the result's stored snapshot by the same engine; nothing is calculated here. Shown in the trace of a run's result.
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, ErrorPanel, Skeleton } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { taxApi, type TaxBreakdown } from '../../api/tax';
import { isDenied, useDates, useMoneyIn } from './tax-support';
import './tax-messages';
import './tax.css';

// The figures in the order a person reads the working; `always` figures show even when zero, the others only when they carry an amount.
const FIGURES: { key: keyof TaxBreakdown; always?: true }[] = [
  { key: 'thisPeriodRegular', always: true }, { key: 'thisPeriodInMonth' }, { key: 'thisPeriodAveraged' }, { key: 'thisPeriodSeparate' }, { key: 'thisPeriodExempt' },
  { key: 'earlierTaxable', always: true }, { key: 'earlierSeparateIncome' }, { key: 'previousIncome' }, { key: 'projected', always: true }, { key: 'exemptByCap' }, { key: 'creditsAgainstIncome' },
  { key: 'annualIncome', always: true }, { key: 'annualTax', always: true }, { key: 'creditsAgainstTax' }, { key: 'previousTax' }, { key: 'taxDeducted', always: true },
  { key: 'averagedExtraTax' }, { key: 'separateTax' }, { key: 'amount', always: true },
];
const zero = (v: string) => !/[1-9]/.test(v);

export default function TaxExplained({ resultId, currency }: { resultId: string; currency: string }) {
  const { t, server } = useText();
  const dates = useDates();
  const money = useMoneyIn(currency);
  const explained = useQuery({ queryKey: ['hrm', 'tax', 'explain', resultId], queryFn: ({ signal }) => taxApi.explanation(resultId, signal), retry: false });
  return (
    <section className="erp-stack" aria-labelledby={`erp-tax-explain-${resultId}`}>
      <h3 id={`erp-tax-explain-${resultId}`} className="erp-h4">{t('tax.explain.title')}</h3>
      {explained.isPending && <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('tax.loading')}</span></>}
      {explained.isError && (
        <ErrorPanel message={isDenied(explained.error) ? t('tax.explain.denied') : t('tax.explain.error')} reference={explained.error instanceof ApiProblem ? explained.error.reference : null}
          action={isDenied(explained.error) ? undefined : <Button variant="secondary" onPress={() => { void explained.refetch(); }}>{t('tax.retry')}</Button>} />
      )}
      {explained.data && (() => {
        const e = explained.data;
        const b = e.breakdown;
        return (
          <>
            {e.problem && <Banner tone="warning" title={t('tax.explain.problem')}>{server(e.problem) ?? e.problem}</Banner>}
            {e.rule && <p>{t('tax.explain.rule', { rule: e.rule, year: dates.year(e.taxYear) })}{e.projection ? ` ${t(e.projection === 'remaining_months_equal' || e.projection === 'annualise_current' ? `tax.explain.projection.${e.projection}` as MessageKey : 'tax.explain.projection.other', { code: e.projection })}` : ''}</p>}
            {e.tables && e.tables.length > 0 && <p className="erp-muted">{t('tax.explain.tables', { tables: e.tables.map((x) => `${x.code} (${dates.day(x.validFrom)})`).join(', ') })}</p>}
            {!b ? (!e.problem && <p className="erp-muted" role="status">{t('tax.explain.none')}</p>) : (
              <ul className="erp-tax-explain" aria-label={t('tax.explain.figures')}>
                {FIGURES.filter((f) => { const v = b[f.key]; return typeof v === 'string' && (f.always || !zero(v)); }).map((f) => (
                  <li key={f.key}>{t(`tax.explain.${f.key}` as MessageKey, { amount: money(b[f.key] as string) })}</li>
                ))}
                {b.periodsLeft !== null && <li>{t('tax.explain.periodsLeft', { count: b.periodsLeft })}</li>}
                {b.trueUp === 'year_end' && <li>{t('tax.explain.trueUp.year_end')}</li>}
                {b.trueUp === 'leaver' && <li>{t('tax.explain.trueUp.leaver')}</li>}
                {b.refund && <li>{t('tax.explain.refund')}</li>}
              </ul>
            )}
            {!b && e.amount != null && <p>{t('tax.explain.amount', { amount: money(e.amount) })}</p>}
          </>
        );
      })()}
    </section>
  );
}
