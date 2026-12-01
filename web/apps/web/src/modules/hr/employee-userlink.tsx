// The link between an employment and a sign-in user, from either side (slice S1.21b Build item 10; FR-HRM-EMP-17, FR-ADM-USR-07, S1.13 ruling Q5): on the employee profile a user is picked through the people lookup; on the
// user record an employment is picked. The link decides whose own records a user sees, so the server refuses linking oneself and a user already linked to another current employment; the screen shows those words.
import { useState } from 'react';
import { Link } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, Skeleton, useToast, type Option } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { employeesApi } from '../../api/employees';
import { users } from '../../api/users';
import { useShell } from '../../shell/context';
import { PersonPicker } from '../admin/users-parts';
import { EmployeePicker, personName } from './employee-pickers';
import { EMPLOYEES_PATH, useRefusal } from './employees-common';
import './employee-changes-messages';

/** On the employee profile: who signs in as this employee. */
export function EmployeeUserLink({ employmentId, companyId }: { employmentId: string; companyId: string }) {
  const { t, server } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [picking, setPicking] = useState(false);
  const [choice, setChoice] = useState<Option | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const employment = useQuery({ queryKey: ['hrm', 'employment', employmentId], queryFn: () => employeesApi.employment(employmentId), retry: false });
  const linked = employment.data?.userRef ?? null;
  const user = useQuery({ queryKey: ['iam', 'user', linked], enabled: linked !== null && can('iam.users.read'), retry: false, queryFn: () => users.get(linked ?? '') });
  const refresh = () => queryClient.invalidateQueries({ queryKey: ['hrm', 'employment', employmentId] });
  const link = useMutation({
    mutationFn: (userId: string) => employeesApi.linkUser(employmentId, userId, employment.data?.rowVersion ?? 0),
    onSuccess: async () => { toast.success(t('chg.user.linked.done')); setPicking(false); setChoice(null); await refresh(); },
    onError: (e) => setProblem(e instanceof ApiProblem ? server(e.fieldErrors.userId?.[0] ?? e.key) ?? refusal(e) : refusal(e)),
  });
  const unlink = useMutation({
    mutationFn: () => employeesApi.unlinkUser(employmentId, employment.data?.rowVersion ?? 0),
    onSuccess: async () => { toast.success(t('chg.user.unlinked.done')); await refresh(); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (employment.isPending) return <Skeleton lines={2} />;
  if (employment.isError) return null;
  const mayLink = can('hrm.employments.link_user', companyId) && writable;
  return (
    <section className="erp-stack" aria-label={t('chg.user.title')}>
      <h3 className="erp-emp-h3">{t('chg.user.title')}</h3>
      {linked === null ? <p className="erp-muted">{t('chg.user.none')}</p> : <p>{user.data ? <bdi>{user.data.displayName}</bdi> : t('chg.user.linked')}{user.data ? <span className="erp-muted"> · <bdi>{user.data.username}</bdi></span> : null}</p>}
      {mayLink && (
        <div className="erp-row">
          <Button variant="secondary" onPress={() => { setProblem(null); setPicking(true); }}>{linked === null ? t('chg.user.link') : t('chg.user.change')}</Button>
          {linked !== null && <Button variant="quiet" isPending={unlink.isPending} onPress={() => unlink.mutate()}>{t('chg.user.unlink')}</Button>}
        </div>
      )}
      {picking && (
        <Dialog title={t('chg.user.link.title')} isOpen onOpenChange={(o) => { if (!o) setPicking(false); }}
          actions={(close) => (<><Button variant="quiet" onPress={close}>{t('emp.dialog.cancel')}</Button><Button variant="primary" isPending={link.isPending} isDisabled={!choice} onPress={() => choice && link.mutate(choice.id)}>{t('chg.user.link')}</Button></>)}>
          <div className="erp-stack">
            <p>{t('chg.user.link.body')}</p>
            {problem && <Banner tone="danger" title={problem}>{null}</Banner>}
            <PersonPicker label={t('chg.user.pick')} value={choice} onChange={setChoice} isRequired />
          </div>
        </Dialog>
      )}
    </section>
  );
}

/** On the user record: the employee this user signs in as. */
export function UserEmployeeLink({ userId }: { userId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [choice, setChoice] = useState<Option | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const { server } = useText();
  const mine = useQuery({ queryKey: ['hrm', 'employment-of-user', userId], queryFn: ({ signal }) => employeesApi.list({ userId, limit: 5 }, signal), retry: false });
  const link = useMutation({
    mutationFn: async (employmentId: string) => { const e = await employeesApi.employment(employmentId); return employeesApi.linkUser(employmentId, userId, e.rowVersion); },
    onSuccess: async () => { toast.success(t('chg.user.linked.done')); setChoice(null); await queryClient.invalidateQueries({ queryKey: ['hrm'] }); },
    onError: (e) => setProblem(e instanceof ApiProblem ? server(e.fieldErrors.userId?.[0] ?? e.key) ?? refusal(e) : refusal(e)),
  });
  if (!can('hrm.employments.read')) return <EmptyState title={t('chg.user.denied')} />;
  if (mine.isPending) return <Skeleton lines={2} />;
  const rows = mine.data?.items ?? [];
  return (
    <section className="erp-stack" aria-label={t('chg.user.employee')}>
      <h3 className="erp-emp-h3">{t('chg.user.employee')}</h3>
      {rows.length === 0 ? <p className="erp-muted">{t('chg.user.noEmployee')}</p> : (
        <ul className="erp-emp-matches">{rows.map((r) => <li key={r.id}><Link to={`${EMPLOYEES_PATH}/${r.id}`}>{personName(r) || r.employeeNo}</Link> <bdi className="erp-muted">{r.employeeNo}</bdi></li>)}</ul>
      )}
      {can('hrm.employments.link_user') && writable && (
        <div className="erp-stack">
          {problem && <Banner tone="danger" title={problem}>{null}</Banner>}
          <EmployeePicker label={t('chg.user.pickEmployee')} mode="employment" value={choice} onChange={setChoice} help={t('chg.user.pickEmployee.help')} />
          <div className="erp-row"><Button variant="secondary" isDisabled={!choice} isPending={link.isPending} onPress={() => { setProblem(null); if (choice) link.mutate(choice.id); }}>{t('chg.user.link')}</Button></div>
        </div>
      )}
    </section>
  );
}
