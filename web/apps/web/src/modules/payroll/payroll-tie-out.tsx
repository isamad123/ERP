// The monthly tie-out page for payroll and finance (slice S1.83f, FR-KRN-QAS-02, R-2382 to R-2388): for a company and a month what the payslips, the payments, the journal and the ledgers say about
// the same money, the word of each line and where to look when they differ. Read only; every figure and word is the server's.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { getLocalTimeZone, startOfMonth, today } from '@internationalized/date';
import { EngineProvider, ExportButton, nameIn, useDocumentTitle, type EngineApi } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, type Status } from '@erp/ui';
import { formatDecimal, formatInteger, formatMoney, intlLocale, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, sendText } from '../../api/client';
import { tieOutApi, type TieOutAnswer, type TieOutLine, type TieOutWord } from '../../api/payroll-tie-out';
import { companyName, useShell } from '../../shell/context';
import './payroll-tie-out-messages';

const exportApi: EngineApi = { send: sendText };
const EXPORT_COLUMNS = ['line', 'key', 'currencyCode', 'unit', 'source', 'amount', 'heldBack', 'difference', 'status', 'places'];
const CHIP: Record<TieOutWord, Status> = { agrees: 'approved', not_finished: 'on_hold', differs: 'rejected' };
const TONE = { agrees: 'success', not_finished: 'warning', differs: 'danger' } as const;
const MONTHS_BACK = 24;

export default function PayrollTieOutPage() {
  const { t } = useText();
  const { me, can } = useShell();
  const { locale, numbers } = useLocaleSettings();
  const written = new Intl.DateTimeFormat(intlLocale(locale === 'ur' ? 'ur' : 'en', numbers), { month: 'long', year: 'numeric', timeZone: 'UTC' });
  const thisMonth = startOfMonth(today(getLocalTimeZone()));
  const months = Array.from({ length: MONTHS_BACK }, (_, i) => thisMonth.subtract({ months: i })).map((d) => ({ id: d.toString().slice(0, 7), label: written.format(d.toDate('UTC')) }));
  const [company, setCompany] = useState(me.companies[0]?.id ?? '');
  const [month, setMonth] = useState(months[1]?.id ?? ''); // the month whose payroll was run last
  useDocumentTitle(t('tie.title'));
  const answer = useQuery({ queryKey: ['hrm', 'payroll-tie-out', company, month], enabled: company !== '', queryFn: ({ signal }) => tieOutApi.month(company, month, signal), retry: false, refetchOnMount: 'always' });
  const problem = answer.error instanceof ApiProblem ? answer.error : null;
  return (
    <div className="erp-page">
      <PageHeader title={t('tie.title')} description={t('tie.description')} />
      <div className="erp-stack">
        <form className="erp-row erp-wrap" role="search" aria-label={t('tie.title')} onSubmit={(e) => e.preventDefault()}>
          {me.companies.length > 1 && <SelectField label={t('tie.company')} options={me.companies.map((c) => ({ id: c.id, label: companyName(c, locale) }))} value={company} onChange={setCompany} />}
          <SelectField label={t('tie.month')} options={months} value={month} onChange={setMonth} />
          {can('itg.exports.run') && answer.data && answer.data.lines.length > 0 && (
            <EngineProvider api={exportApi}>
              <ExportButton source="hrm.rpt_pay_tie_out" title={t('tie.title')} companyId={company} columns={EXPORT_COLUMNS.map((c) => ({ field: c, label: t(`tie.exp.${c}` as MessageKey) }))}
                query={{ companyId: company, month }} search={null} />
            </EngineProvider>
          )}
        </form>
        {answer.isPending && company !== '' && <><Skeleton lines={6} /><span className="erp-visually-hidden" role="status">{t('tie.loading')}</span></>}
        {answer.isError && <ErrorPanel message={problem?.status === 403 ? t('tie.denied') : t('tie.error')} reference={problem?.reference ?? null}
          action={problem?.status === 403 ? null : <Button variant="primary" onPress={() => { void answer.refetch(); }}>{t('common.retry')}</Button>} />}
        {answer.data && <Month data={answer.data} />}
      </div>
    </div>
  );
}

function Month({ data }: { data: TieOutAnswer }) {
  const { t } = useText();
  if (data.hidden) return <EmptyState title={t('tie.hidden')}>{t('tie.hidden.help')}</EmptyState>;
  const word = data.status === 'nothing' ? null : data.status;
  return (
    <>
      {word && <Banner tone={TONE[word]}>{t(`tie.month.${word}`)}</Banner>}
      {data.openRuns.length > 0 && <Banner tone="info">{t('tie.open', { runs: data.openRuns.map((r) => r.runNo).join(', ') })}</Banner>}
      {data.lines.length === 0 ? <EmptyState title={t('tie.nothing')}>{t('tie.nothing.help')}</EmptyState> : (
        <ScrollRegion label={t('tie.table')}>
          <table className="erp-table">
            <caption className="erp-visually-hidden">{t('tie.table')}</caption>
            <thead><tr><th scope="col">{t('tie.col.line')}</th><th scope="col">{t('tie.col.books')}</th><th scope="col">{t('tie.col.difference')}</th><th scope="col">{t('tie.col.status')}</th></tr></thead>
            <tbody>{data.lines.map((l) => <Line key={`${l.code}:${l.key ?? ''}:${l.currencyCode ?? ''}`} line={l} />)}</tbody>
          </table>
        </ScrollRegion>
      )}
    </>
  );
}

function Line({ line }: { line: TieOutLine }) {
  const { t } = useText();
  const { locale, numbers } = useLocaleSettings();
  const amount = (value: string) => line.unit === 'money' ? formatMoney(value, line.currencyCode ?? '', locale === 'ur' ? 'ur' : 'en', numbers) : t(`tie.unit.${line.unit}`, { amount: formatDecimal(value, numbers) });
  const name = line.nameI18n ? nameIn(line.nameI18n, locale) : line.key ?? '';
  const title = line.code === 'set_aside' ? t(`tie.line.set_aside.${line.key ?? ''}` as MessageKey) : t(`tie.line.${line.code}` as MessageKey, { name });
  const more = line.placeCount - line.places.length;
  return (
    <tr>
      <th scope="row"><bdi>{title}</bdi>{line.code === 'component' && line.key && <> <span className="erp-code erp-small erp-muted">{line.key}</span></>}</th>
      <td>
        <dl className="erp-run-facts">
          {line.figures.map((f) => <div key={f.source}><dt>{t(`tie.source.${f.source}` as MessageKey)}</dt><dd><bdi>{amount(f.amount)}</bdi></dd></div>)}
          {line.heldBack && <div><dt>{t('tie.held')}</dt><dd><bdi>{amount(line.heldBack)}</bdi></dd></div>}
        </dl>
      </td>
      <td>
        {line.status === 'agrees' ? '' : (
          <div className="erp-stack">
            <strong><bdi>{amount(line.difference)}</bdi></strong>
            {line.placeKind !== 'total' && line.places.length > 0 && (
              <ul aria-label={t(`tie.places.${line.placeKind}`)}>
                {line.places.map((p, i) => <li key={i}><bdi>{p.label}</bdi>: <bdi>{amount(p.difference)}</bdi>{p.unfinished && line.status === 'differs' ? ` (${t('tie.place.unfinished')})` : ''}</li>)}
                {more > 0 && <li>{t('tie.places.more', { count: formatInteger(more, numbers) })}</li>}
              </ul>
            )}
          </div>
        )}
      </td>
      <td><StatusChip status={CHIP[line.status]} label={t(`tie.status.${line.status}`)} /></td>
    </tr>
  );
}
