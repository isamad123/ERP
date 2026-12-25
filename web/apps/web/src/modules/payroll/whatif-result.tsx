// The answer of a what-if simulation (slice S1.75a item 1; GHR-06): the totals before and after, how it was worked out (each change in words and the notes the server states), the components
// and the people who move most, each with the lines and the steps of the calculation. Every figure is the server's exact decimal string; a person's amounts are absent when the server hid them.
import { useState } from 'react';
import { Banner, Button, EmptyState, ScrollRegion } from '@erp/ui';
import { formatInteger, formatMoney, useLocaleSettings, useText } from '@erp/i18n';
import type { ChangeDescription, LineAnswer, PersonAnswer, Totals, WhatIfAnswer } from '../../api/whatif';
import { direction } from './whatif-model';
import './contributions.css';

const MEASURES: { key: keyof Totals; label: 'wif.measure.gross' | 'wif.measure.reimbursements' | 'wif.measure.deductions' | 'wif.measure.net' | 'wif.measure.employerCost' }[] = [
  { key: 'gross', label: 'wif.measure.gross' }, { key: 'reimbursements', label: 'wif.measure.reimbursements' }, { key: 'deductions', label: 'wif.measure.deductions' },
  { key: 'net', label: 'wif.measure.net' }, { key: 'employerCost', label: 'wif.measure.employerCost' },
];

function useMoney(currency: string) {
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (value: string | null | undefined): string => (value === null || value === undefined || value === '' ? '' : formatMoney(value, currency, lang, numbers));
}

function Explain({ change }: { change: ChangeDescription }) {
  const { t } = useText();
  const none = t('wif.explain.none');
  switch (change.kind) {
    case 'raise':
      return <>{t('wif.explain.raise', { percent: change.percent ?? '', from: change.from ?? '', components: change.components?.length ? change.components.join(', ') : t('wif.explain.earnings') })}</>;
    case 'policy_version':
      return <>{t('wif.explain.policy_version', { code: change.code ?? none, kind: change.policyType ?? none })}</>;
    case 'headcount':
      return <>{t('wif.explain.headcount', { remove: formatInteger(change.remove ?? 0), add: formatInteger(change.add ?? 0), template: change.template ?? none })}</>;
    case 'compensation':
      return <>{t('wif.explain.compensation', { from: change.from ?? '', lines: formatInteger(change.lines ?? 0) })}</>;
    default:
      return <>{t('wif.explain.component_version', { component: change.component ?? none, from: change.from ?? '' })}</>;
  }
}

function PersonDetail({ person, money }: { person: PersonAnswer; money: (v: string | null | undefined) => string }) {
  const { t, server } = useText();
  return (
    <div className="erp-stack">
      {person.problems.length > 0 && <Banner tone="warning">{person.problems.map((p) => `${server(p.key) ?? p.key}${p.subject ? ` (${p.subject})` : ''}`).join('; ')}</Banner>}
      <ScrollRegion label={t('wif.person.lines', { no: person.employeeNo ?? '' })}>
        <table className="erp-table erp-contrib-table">
          <caption className="erp-visually-hidden">{t('wif.person.lines', { no: person.employeeNo ?? '' })}</caption>
          <thead><tr><th scope="col">{t('wif.col.component')}</th><th scope="col">{t('wif.col.before')}</th><th scope="col">{t('wif.col.after')}</th><th scope="col">{t('wif.col.difference')}</th></tr></thead>
          <tbody>{person.lines.map((l) => <tr key={l.componentId}><th scope="row">{l.code}{l.statutory ? ` · ${t('wif.statutory')}` : ''}</th><td className="erp-contrib-num">{money(l.before)}</td><td className="erp-contrib-num">{money(l.after)}</td><td className="erp-contrib-num">{money(l.difference)}</td></tr>)}</tbody>
        </table>
      </ScrollRegion>
      {person.steps.length > 0 && (
        <div>
          <h4>{t('wif.person.steps')}</h4>
          <ul>{person.steps.map((s, i) => <li key={`${s.component ?? ''}:${s.step}:${i}`}>{s.component ? `${s.component}: ` : ''}{s.text}</li>)}</ul>
        </div>
      )}
    </div>
  );
}

function ComponentTable({ rows, money }: { rows: LineAnswer[]; money: (v: string | null | undefined) => string }) {
  const { t } = useText();
  return (
    <ScrollRegion label={t('wif.components')}>
      <table className="erp-table erp-contrib-table">
        <caption className="erp-visually-hidden">{t('wif.components')}</caption>
        <thead><tr><th scope="col">{t('wif.col.component')}</th><th scope="col">{t('wif.col.before')}</th><th scope="col">{t('wif.col.after')}</th><th scope="col">{t('wif.col.difference')}</th></tr></thead>
        <tbody>{rows.map((l) => <tr key={l.componentId}><th scope="row">{l.code}{l.statutory ? ` · ${t('wif.statutory')}` : ''}</th><td className="erp-contrib-num">{money(l.before)}</td><td className="erp-contrib-num">{money(l.after)}</td><td className="erp-contrib-num">{money(l.difference)}</td></tr>)}</tbody>
      </table>
    </ScrollRegion>
  );
}

export function WhatIfResult({ data }: { data: WhatIfAnswer }) {
  const { t, server } = useText();
  const money = useMoney(data.currencyCode);
  const [open, setOpen] = useState<string | null>(null);
  const s = data.summary;
  const rowId = (p: PersonAnswer) => p.employmentId ?? p.employeeNo ?? '';
  return (
    <div className="erp-stack">
      <h2>{t('wif.result.heading', { run: data.runNo })}</h2>
      <p>{t('wif.result.counts', { employees: formatInteger(s.employees), changed: formatInteger(s.changed), incomplete: formatInteger(s.incomplete) })}</p>
      {s.incomplete > 0 && <Banner tone="warning">{t('wif.result.incomplete', { count: formatInteger(s.incomplete) })}</Banner>}
      <ScrollRegion label={t('wif.totals')}>
        <table className="erp-table erp-contrib-table">
          <caption className="erp-visually-hidden">{t('wif.totals')}</caption>
          <thead><tr><th scope="col">{t('wif.col.measure')}</th><th scope="col">{t('wif.col.before')}</th><th scope="col">{t('wif.col.after')}</th><th scope="col">{t('wif.col.difference')}</th></tr></thead>
          <tbody>{MEASURES.map((m) => <tr key={m.key}><th scope="row">{t(m.label)}</th><td className="erp-contrib-num">{money(s.before[m.key])}</td><td className="erp-contrib-num">{money(s.after[m.key])}</td><td className="erp-contrib-num">{money(s.difference[m.key])}</td></tr>)}</tbody>
        </table>
      </ScrollRegion>
      <section className="erp-stack" aria-label={t('wif.explain.heading')}>
        <h3>{t('wif.explain.heading')}</h3>
        <ol>{data.explanation.changes.map((c) => <li key={c.index}><Explain change={c} /></li>)}</ol>
        <ul>{data.explanation.notes.map((n) => <li key={n}>{server(n) ?? n}</li>)}</ul>
      </section>
      {data.components.length > 0 && <ComponentTable rows={data.components} money={money} />}
      {data.people.length === 0 ? <EmptyState title={t('wif.people.empty')} /> : (
        <>
          {data.truncated && <Banner tone="info">{t('wif.people.truncated', { count: formatInteger(data.people.length) })}</Banner>}
          <ScrollRegion label={t('wif.people')}>
            <table className="erp-table erp-contrib-table">
              <caption className="erp-visually-hidden">{t('wif.people')}</caption>
              <thead><tr><th scope="col">{t('wif.col.employee')}</th><th scope="col">{t('wif.col.before')}</th><th scope="col">{t('wif.col.after')}</th><th scope="col">{t('wif.col.difference')}</th><th scope="col">{t('wif.col.how')}</th></tr></thead>
              <tbody>
                {data.people.flatMap((p) => {
                  const id = rowId(p);
                  const label = p.hypothetical ? t('wif.person.hypothetical', { no: p.employeeNo ?? '' }) : p.removed ? t('wif.person.removed', { no: p.employeeNo ?? '' }) : (p.employeeNo ?? '');
                  const rows = [
                    <tr key={id}>
                      <th scope="row">{label}</th>
                      <td className="erp-contrib-num">{p.comparable ? money(p.before.net) : ''}</td>
                      <td className="erp-contrib-num">{p.comparable ? money(p.after.net) : ''}</td>
                      <td className="erp-contrib-num">{p.comparable ? `${money(p.netDifference)} (${t(`wif.direction.${direction(p.netDifference)}`)})` : t('wif.person.incomplete')}</td>
                      <td><Button variant="secondary" aria-expanded={open === id} onPress={() => setOpen(open === id ? null : id)}>{open === id ? t('wif.person.hide') : t('wif.person.show')}</Button></td>
                    </tr>,
                  ];
                  if (open === id) rows.push(<tr key={`${id}:detail`}><td colSpan={5}><PersonDetail person={p} money={money} /></td></tr>);
                  return rows;
                })}
              </tbody>
            </table>
          </ScrollRegion>
        </>
      )}
    </div>
  );
}
