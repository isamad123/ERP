// The leave ledger of an employee, for HR (slice S1.33b Build item 7; FR-HRM-LVE-10, -14, FR-XM-05, -06): pick a company and an employee (by name or number; the server applies the data
// scope), then read every leave entry with its reason, source and running balance, reverse one, post an opening balance, grant or adjustment, and check the balances against the policies.
// Deep link: `?employment=<id>`. Entries are never edited: a correction is a reversal.
import { useEffect, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useSearchParams } from 'react-router';
import { employments } from '@erp/generated/api/hrm';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, type Option } from '@erp/ui';
import { useShell } from '../../shell/context';
import { useCompanyChoice } from './live-parts';
import { useLeaveRefusal } from './leave-parts';
import { useLeaveRun } from './leave-run';
import { PersonPicker } from './talent-parts';
import { LedgerView } from './leave-ledger-view';
import { useLedgerText } from './leave-ledger-messages';

export default function LeaveLedgerScreen() {
  const { t } = useLedgerText();
  const { can, writable } = useShell();
  const refusal = useLeaveRefusal();
  useDocumentTitle(t('lled.title'));
  const [params, setParams] = useSearchParams();
  const linked = params.get('employment') ?? '';
  const { company, setCompany, options } = useCompanyChoice();
  const [picked, setPicked] = useState<{ id: string; employeeNo: string; companyId: string; name?: string } | null>(null);
  const run = useLeaveRun(company);

  const link = useQuery({ queryKey: ['hrm', 'leave', 'ledger-link', linked], queryFn: () => employments.get(linked), enabled: !!linked && can('hrm.leave_ledger.read'), retry: false });
  useEffect(() => {
    if (link.data && picked?.id !== link.data.id) { setPicked({ id: link.data.id, employeeNo: link.data.employeeNo, companyId: link.data.companyId }); setCompany(link.data.companyId); }
  }, [link.data, picked?.id, setCompany]);

  if (!can('hrm.leave_ledger.read')) return <div className="erp-page"><PageHeader title={t('lled.title')} /><ErrorPanel title={t('lled.denied')} message={t('lled.denied.body')} /></div>;
  const choose = (option: Option | null) => {
    const next = new URLSearchParams(params);
    if (option) { setPicked({ id: option.id, employeeNo: option.detail ?? option.label, companyId: company, name: option.label }); next.set('employment', option.id); } else { setPicked(null); next.delete('employment'); }
    setParams(next, { replace: true });
  };
  return (
    <div className="erp-page">
      <PageHeader title={t('lled.title')} description={t('lled.description')} />
      <div className="erp-stack">
        <div className="erp-row erp-wrap">
          {options.length > 1 && <SelectField label={t('lled.company')} options={options} value={company} onChange={(id) => { setCompany(id); setPicked(null); }} />}
          <PersonPicker label={t('lled.employee')} help={t('lled.employee.help')} from="employees" companyId={company} value={picked ? { id: picked.id, label: picked.name ?? picked.employeeNo } : null} onChange={choose} />
        </div>
        {can('hrm.leave_ledger.post') && !picked && company && (
          <section aria-labelledby="erp-lled-due" className="erp-stack">
            <h2 id="erp-lled-due">{t('lled.due')}</h2>
            <p className="erp-muted">{t('lled.due.body')}</p>
            <div className="erp-row erp-wrap">
              <Button isDisabled={!writable || run.busy} onPress={() => { void run.start('grants'); }}>{t('lled.due.grants')}</Button>
              <Button isDisabled={!writable || run.busy} onPress={() => { void run.start('expiry'); }}>{t('lled.due.expiry')}</Button>
            </div>
            {run.view}
          </section>)}
        {linked && link.isPending && <Skeleton lines={2} />}
        {linked && link.isError && <ErrorPanel title={t('lled.loadError')} message={refusal(link.error)} />}
        {!picked && !(linked && (link.isPending || link.isError)) && <EmptyState title={t('lled.pick')}>{t('lled.pick.body')}</EmptyState>}
        {picked && <>
          <Banner tone="info">{t('lled.never')}</Banner>
          <LedgerView key={picked.id} employmentId={picked.id} companyId={picked.companyId} employeeNo={picked.employeeNo} />
        </>}
      </div>
    </div>
  );
}
