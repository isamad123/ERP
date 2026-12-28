// The salary step after a hire (slice S1.86 item 4; FR-HRM-PAY-04): the employee is saved already, the salary is a call of its own and may be left for later. The step has an address of its own
// (`/people/employees/new/salary/<employment>`), so nothing of the hire form or its deleted draft is needed and a reload shows it again (review M1).
import { Navigate, useNavigate, useParams } from 'react-router';
import { useQuery } from '@tanstack/react-query';
import { Button, PageHeader } from '@erp/ui';
import { useText } from '@erp/i18n';
import { employeesApi } from '../../api/employees';
import { useShell } from '../../shell/context';
import { EMPLOYEES_PATH } from '../hr/employees-common';
import { LoadProblem, Loading } from './salary-parts';
import SalaryPanel from './salary-tab';

export default function SalaryAfterHire() {
  const { t } = useText();
  const { id = '' } = useParams();
  const { can } = useShell();
  const navigate = useNavigate();
  const profile = `${EMPLOYEES_PATH}/${id}?hired`; // the page then offers to enter the contract (S1.95)
  const employment = useQuery({ queryKey: ['hrm', 'employment', id], queryFn: () => employeesApi.employment(id), retry: false });
  if (employment.isPending) return <div className="erp-page"><Loading /></div>;
  if (employment.isError) return <div className="erp-page"><LoadProblem error={employment.error} retry={() => { void employment.refetch(); }} /></div>;
  if (!can('hrm.pay.compensation.read', employment.data.companyId)) return <Navigate to={profile} replace />;
  const done = () => { void navigate(profile, { replace: true }); };
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('sal.hire.title')} description={t('sal.hire.help')} actions={<Button variant="secondary" onPress={done}>{t('sal.hire.later')}</Button>} />
      <SalaryPanel employmentId={id} companyId={employment.data.companyId} startOn={employment.data.joiningDate} onSaved={done} otherwise={profile} />
    </div>
  );
}
