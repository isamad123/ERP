// Total rewards statements for HR and payroll (slice S1.44b Build item 7; FR-HRM-CMP-06, GHR-06): choose an employee and a year, read the statement and make the document. The server checks the
// permission, the data scope and the salary class on every call.
import { useState } from 'react';
import { PageHeader, TextField } from '@erp/ui';
import { useDocumentTitle } from '@erp/engine';
import { useText } from '@erp/i18n';
import { EmployeePicker } from '../hr/employee-pickers';
import { RewardsPanel } from './rewards-panel';
import './fund-messages';

export default function RewardsScreen() {
  const { t } = useText();
  useDocumentTitle(t('rew.title'));
  const [employee, setEmployee] = useState<{ id: string; label: string } | null>(null);
  const [year, setYear] = useState('');
  const y = Number(year);
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('rew.title')} description={t('rew.description')} />
      <div className="erp-row">
        <EmployeePicker label={t('fnd.col.employee')} mode="employment" value={employee} onChange={setEmployee} />
        <TextField label={t('rew.year')} inputMode="numeric" value={year} onChange={setYear} />
      </div>
      {employee && Number.isInteger(y) && y >= 1900 && y <= 2200 ? <RewardsPanel employmentId={employee.id} year={y} /> : <p className="erp-muted">{t('rew.pick')}</p>}
    </div>
  );
}
