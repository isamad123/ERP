// The Salary tab of the employee's page and the salary step after a hire (slice S1.86 items 3 and 4; FR-HRM-PAY-04, -06, GHR-06, FR-XM-32): the salary in force, every earlier and later one with its day,
// reason and values, a change that waits for a second person, and the action to give or change it. Amounts show only when the server sends them and the action only when the server says this person may
// change this employee's salary. Every read is written to the access log by the server, so the page never reads again by itself.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, EmptyState, PageHeader, ScrollRegion, StatusChip } from '@erp/ui';
import { useText } from '@erp/i18n';
import { salaryApi, type SalaryLine, type SalaryRow } from '../../api/salary';
import { useShell } from '../../shell/context';
import { SalaryDialog } from './salary-form';
import { CONFIDENTIAL, LoadProblem, Loading, SALARY_KEY, useCode, useShown } from './salary-parts';
import './salary-tab.css';

export default function SalaryPanel({ employmentId, companyId, startOn, onSaved }: { employmentId: string; companyId: string; startOn?: string; onSaved?: () => void }) {
  const { t, server } = useText();
  const { can, writable } = useShell();
  const shown = useShown();
  const [giving, setGiving] = useState(false);
  const answer = useQuery({ queryKey: [...SALARY_KEY, 'employee', employmentId], queryFn: ({ signal }) => salaryApi.salary(employmentId, signal), ...CONFIDENTIAL });
  const structures = useQuery({ queryKey: [...SALARY_KEY, 'structures', companyId], queryFn: ({ signal }) => salaryApi.structures(companyId, signal), enabled: can('hrm.salary_structures.read', companyId) });
  if (answer.isPending) return <Loading />;
  if (answer.isError) return <LoadProblem error={answer.error} retry={() => { void answer.refetch(); }} />;
  const a = answer.data;
  const structure = (id: string) => { const s = structures.data?.find((x) => x.id === id); return s ? `${s.code} ${shown.name(s.nameI18n)}`.trim() : ''; };
  const why = (r: SalaryRow) => (r.reasonCode ? server(`hrm.pay.reason.${r.reasonCode}`) ?? r.reasonCode : '');
  // The newest arrangement, not only the one in force: a change always follows the last one recorded.
  const latest = a.history.at(-1) ?? null;
  return (
    <div className="erp-stack">
      <h2 className="erp-emp-h3">{t('sal.tab')}</h2>
      {a.pending > 0 && <Banner tone="info" title={t('sal.waiting')}>{t('sal.waiting.salary')}</Banner>}
      {a.mayChange && writable && can('hrm.salary_structures.read', companyId) && <div><Button variant="primary" onPress={() => setGiving(true)}>{t(latest ? 'sal.give.change' : 'sal.give.first')}</Button></div>}
      {a.history.length === 0 ? <EmptyState title={t('sal.none')} /> : a.current === null && <Banner tone="info">{t('sal.none.now')}</Banner>}
      {[...a.history].reverse().map((r) => (
        <section key={r.id} className="erp-card erp-stack erp-sal-card" aria-labelledby={`erp-sal-${r.id}`}>
          <h3 id={`erp-sal-${r.id}`} className="erp-h4">
            {t(r.validTo ? 'sal.fromTo' : 'sal.fromOn', { from: shown.day(r.validFrom), to: shown.day(r.validTo) })}{r.current && <> <StatusChip status="active" label={t('sal.now')} /></>}
          </h3>
          <dl className="erp-run-facts">
            <dt>{t('sal.structure')}</dt><dd>{structure(r.structureId)}</dd>
            <dt>{t('sal.why')}</dt><dd>{why(r)}</dd>
            <dt>{t('sal.gross')}</dt><dd>{r.grossAmount === undefined ? t('sal.hidden') : r.grossAmount === null ? '' : shown.money(r.grossAmount, r.currencyCode)}</dd>
          </dl>
          <Values row={r} label={t('sal.values', { day: shown.day(r.validFrom) })} />
        </section>
      ))}
      {giving && <SalaryDialog employmentId={employmentId} companyId={companyId} inForce={latest} {...(startOn && !latest ? { startOn } : {})} onClose={() => setGiving(false)} onSaved={() => { setGiving(false); onSaved?.(); }} />}
    </div>
  );
}

function Values({ row, label }: { row: SalaryRow; label: string }) {
  const { t } = useText();
  const shown = useShown();
  const code = useCode();
  const value = (l: SalaryLine) => (l.amount === undefined && l.percent === undefined ? t('sal.hidden')
    : [l.amount && shown.money(l.amount, row.currencyCode), l.percent && t('sal.percent', { value: shown.decimal(l.percent) }), l.units && shown.decimal(l.units)].filter(Boolean).join(' · '));
  return (
    <ScrollRegion label={label}>
      <table className="erp-table erp-run-table" aria-label={label}>
        <thead><tr><th scope="col">{t('sal.col.component')}</th><th scope="col">{t('sal.col.kind')}</th><th scope="col" className="erp-run-num">{t('sal.col.value')}</th></tr></thead>
        <tbody>{row.lines.map((l) => <tr key={l.id}><th scope="row"><bdi className="erp-code">{l.componentCode}</bdi></th><td>{code('kind', l.kind)}</td><td className="erp-run-num">{value(l)}</td></tr>)}</tbody>
      </table>
    </ScrollRegion>
  );
}

/** After a hire (item 4): the employee is saved already; the salary is a call of its own and may be left for later. */
export function SalaryAfterHire({ employmentId, companyId, joiningDate, onDone }: { employmentId: string; companyId: string; joiningDate: string; onDone: () => void }) {
  const { t } = useText();
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('sal.hire.title')} description={t('sal.hire.help')} actions={<Button variant="secondary" onPress={onDone}>{t('sal.hire.later')}</Button>} />
      <SalaryPanel employmentId={employmentId} companyId={companyId} startOn={joiningDate} onSaved={onDone} />
    </div>
  );
}
