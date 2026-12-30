// The own fields of an employment, shown and filled on the employee's page (gap part G16, B84; R-3853): an import or a transfer cannot send them, so HR fills them here. The server
// checks the right, the fields' security and that nobody changes their own.
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { customOf, type FormValues } from '@erp/engine';
import { Button, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { employeesApi } from '../../api/employees';
import { ApiProblem } from '../../api/client';
import { useOwnFields } from '../organization/own-fields';
import { useShell } from '../../shell/context';
import './employees-messages';

export default function EmploymentOwnFields({ employmentId, companyId }: { employmentId: string; companyId: string }) {
  const employment = useQuery({ queryKey: ['hrm', 'employment', employmentId], queryFn: () => employeesApi.employment(employmentId), retry: false });
  if (!employment.data) return null;
  // A new row version starts the form again from what is stored.
  return <Form key={employment.data.rowVersion} employmentId={employmentId} companyId={companyId} rowVersion={employment.data.rowVersion} stored={customOf(employment.data as unknown as FormValues)} />;
}

function Form({ employmentId, companyId, rowVersion, stored }: { employmentId: string; companyId: string; rowVersion: number; stored: Record<string, unknown> }) {
  const { t, server } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const client = useQueryClient();
  const own = useOwnFields('hrm.employments', companyId, { stored });
  const mayChange = can('hrm.employments.create', companyId);
  const save = useMutation({
    mutationFn: () => employeesApi.changeEmploymentCustom(employmentId, own.body ?? {}, rowVersion),
    onSuccess: async () => { toast.success(t('emp.section.saved')); await client.invalidateQueries({ queryKey: ['hrm', 'employment', employmentId] }); },
    onError: (e) => {
      own.refused(e);
      if (!(e instanceof ApiProblem) || Object.keys(e.fieldErrors).length === 0) toast.error((e instanceof ApiProblem ? server(e.key) : null) ?? t('emp.error.generic'));
    },
  });
  if (own.defined.length === 0) return null;
  return (
    <div className="erp-stack">
      {own.section(mayChange && writable)}
      {mayChange && <div className="erp-row"><Button variant="secondary" isPending={save.isPending} isDisabled={!writable} onPress={() => { if (own.check()) save.mutate(); }}>{t('emp.section.save')}</Button></div>}
    </div>
  );
}
