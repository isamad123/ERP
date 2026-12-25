// A total rewards statement on screen (slice S1.44b Build item 7; FR-HRM-CMP-06, GHR-06): the year's pay from the locked runs, the employer's benefit premiums, the provident fund and the liability balances,
// all the server's numbers; the document is the company's template in English or Urdu. A person without the salary class is refused by the server and sees that, not a partial statement.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, ErrorPanel, ScrollRegion, Skeleton } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { fundApi, type Line } from '../../api/fund';
import { openBlob, useRefusal, useShown } from './fund-common';
import './runs.css';

export function RewardsPanel({ employmentId, year }: { employmentId: string; year: number }) {
  const { t } = useText();
  const shown = useShown();
  const refusal = useRefusal();
  const [problem, setProblem] = useState<string | null>(null);
  const query = useQuery({ queryKey: ['hrm', 'rewards', employmentId, year], queryFn: ({ signal }) => fundApi.rewards(employmentId, year, signal) });
  const download = async (language: string) => {
    setProblem(null);
    try { openBlob(await fundApi.rewardsFile(employmentId, year, language)); } catch (e) { setProblem(refusal(e)); }
  };
  if (query.isPending) return <><Skeleton lines={5} /><span className="erp-visually-hidden" role="status">{t('fnd.loading')}</span></>;
  if (query.isError) {
    const denied = query.error instanceof ApiProblem && query.error.status === 403;
    return <ErrorPanel message={denied ? t('rew.denied') : t('rew.error')} reference={query.error instanceof ApiProblem ? query.error.reference : null}
      action={denied ? undefined : <Button variant="secondary" onPress={() => { void query.refetch(); }}>{t('fnd.retry')}</Button>} />;
  }
  const r = query.data;
  const money = (v: number) => shown.money(v, r.currencyCode);
  const lines = (title: string, rows: Line[]) => rows.length === 0 ? null : (
    <ScrollRegion label={title}>
      <table className="erp-table erp-run-table">
        <caption className="erp-visually-hidden">{title}</caption>
        <thead><tr><th scope="col">{title}</th><th scope="col">{t('fnd.col.amount')}</th></tr></thead>
        <tbody>{rows.map((l) => <tr key={l.code}><th scope="row">{(shown.lang === 'ur' ? l.name_ur : l.name) ?? l.code}</th><td>{money(l.amount)}</td></tr>)}</tbody>
      </table>
    </ScrollRegion>
  );
  const pay = r.sections.pay;
  return (
    <div className="erp-stack">
      <p>{r.employeeNo} · {r.name} · {r.year}{r.from && r.to ? ` · ${shown.day(r.from)} – ${shown.day(r.to)}` : ''}</p>
      <dl className="erp-run-facts">
        <dt>{t('rew.gross')}</dt><dd>{money(pay.gross)}</dd>
        <dt>{t('rew.deductions')}</dt><dd>{money(pay.deductions)}</dd>
        <dt>{t('rew.net')}</dt><dd>{money(pay.net)}</dd>
        <dt>{t('rew.employerCost')}</dt><dd>{money(pay.employer_cost)}</dd>
      </dl>
      {r.sections.hidden.length > 0 && <Banner tone="info">{t('rew.hidden')}: {r.sections.hidden.map((h) => t(`rew.section.${h}` as MessageKey)).join(', ')}</Banner>}
      {lines(t('rew.earnings'), pay.earnings)}
      {lines(t('rew.employerLines'), pay.employer_lines)}
      {r.sections.benefits.length > 0 && (
        <ScrollRegion label={t('rew.benefits')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('rew.benefits')}</caption>
            <thead><tr><th scope="col">{t('rew.benefits')}</th><th scope="col">{t('rew.employerPremium')}</th><th scope="col">{t('rew.employeePremium')}</th></tr></thead>
            <tbody>{r.sections.benefits.map((b) => <tr key={b.code}><th scope="row">{shown.lang === 'ur' ? b.name_ur : b.name}</th><td>{money(b.employer_premium)}</td><td>{money(b.employee_premium)}</td></tr>)}</tbody>
          </table>
        </ScrollRegion>
      )}
      {r.sections.provident_fund.length > 0 && (
        <ScrollRegion label={t('rew.fund')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('rew.fund')}</caption>
            <thead><tr><th scope="col">{t('rew.fund')}</th><th scope="col">{t('rew.fund.employee')}</th><th scope="col">{t('rew.fund.employer')}</th><th scope="col">{t('rew.fund.profit')}</th><th scope="col">{t('rew.fund.closing')}</th></tr></thead>
            <tbody>{r.sections.provident_fund.map((f) => <tr key={f.scheme}><th scope="row">{f.scheme}</th><td>{money(f.employee)}</td><td>{money(f.employer)}</td><td>{money(f.profit)}</td><td>{money(f.closing)}</td></tr>)}</tbody>
          </table>
        </ScrollRegion>
      )}
      {r.sections.liabilities.length > 0 && (
        <ScrollRegion label={t('rew.liabilities')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('rew.liabilities')}</caption>
            <thead><tr><th scope="col">{t('rew.liabilities')}</th><th scope="col">{t('rew.balance')}</th></tr></thead>
            <tbody>{r.sections.liabilities.map((l) => <tr key={l.kind}><th scope="row">{t(`liab.kind.${l.kind}` as MessageKey)}</th><td>{money(l.balance)}</td></tr>)}</tbody>
          </table>
        </ScrollRegion>
      )}
      <div className="erp-row">
        <Button variant="secondary" onPress={() => { void download('en'); }}>{t('rew.pdfEn')}</Button>
        <Button variant="secondary" onPress={() => { void download('ur'); }}>{t('rew.pdfUr')}</Button>
      </div>
      {problem && <Banner tone="danger">{problem}</Banner>}
    </div>
  );
}
