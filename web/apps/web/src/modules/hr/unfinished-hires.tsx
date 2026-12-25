// Unfinished hires (slice S1.21a Build item 3; FR-ADM-UXA-05): the drafts of the hire form that the signed-in person started and did not finish, each opened again at the step where they stopped, or deleted.
// A draft is the owner's alone (the server lists no one else's), is encrypted with the customer's key, and is deleted when the hire is made or after the days the setting `cfg.drafts.keep_days` allows.
import { useState } from 'react';
import { useNavigate } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, Skeleton, useToast } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { employeesApi, type DraftItem } from '../../api/employees';
import { useShell } from '../../shell/context';
import { fromDraft, STEPS } from './employee-hire-model';
import { DRAFTS_KEY, EMPLOYEES_PATH, useRefusal } from './employees-common';
import './employees-messages';

export default function UnfinishedHiresScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const navigate = useNavigate();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [removing, setRemoving] = useState<DraftItem | null>(null);
  useDocumentTitle(t('emp.drafts.title'));
  const drafts = useQuery({ queryKey: DRAFTS_KEY, queryFn: ({ signal }) => employeesApi.drafts(signal), enabled: can('hrm.employments.create') });
  const remove = useMutation({
    mutationFn: (d: DraftItem) => employeesApi.deleteDraft(d.id),
    onSuccess: async () => { toast.success(t('emp.drafts.deleted')); setRemoving(null); await queryClient.invalidateQueries({ queryKey: DRAFTS_KEY }); },
    onError: (e) => { toast.error(refusal(e)); setRemoving(null); },
  });
  if (!can('hrm.employments.create')) return <div className="erp-page"><PageHeader title={t('emp.drafts.title')} /><EmptyState title={t('emp.hire.denied')} /></div>;
  const when = (iso: string) => <bdi>{formatDate(iso, lang, timeZone, numbers)}</bdi>;
  return (
    <div className="erp-page">
      <PageHeader title={t('emp.drafts.title')} description={t('emp.drafts.description')} actions={<Button variant="primary" isDisabled={!writable} onPress={() => { void navigate(`${EMPLOYEES_PATH}/new`); }}>{t('emp.act.hire')}</Button>} />
      {drafts.isPending && <Skeleton />}
      {drafts.isError && <ErrorPanel title={t('emp.error.load')} message={refusal(drafts.error)} />}
      {drafts.isSuccess && (drafts.data.length === 0 ? <EmptyState title={t('emp.drafts.empty')}>{t('emp.drafts.empty.body')}</EmptyState> : (
        <ScrollRegion label={t('emp.drafts.title')}>
          <table className="erp-table erp-emp-table" aria-label={t('emp.drafts.title')}>
            <thead><tr><th scope="col">{t('emp.drafts.col.name')}</th><th scope="col">{t('emp.drafts.col.step')}</th><th scope="col">{t('emp.drafts.col.saved')}</th><th scope="col">{t('emp.drafts.col.expires')}</th><th scope="col"><span className="erp-visually-hidden">{t('emp.col.actions')}</span></th></tr></thead>
            <tbody>
              {drafts.data.map((d) => {
                const form = fromDraft(d.data);
                const name = [form.personLabel, [form.firstName, form.lastName].filter((x) => x.trim()).join(' ')].find((x) => x.trim() !== '') ?? t('emp.drafts.unnamed');
                return (
                  <tr key={d.id}>
                    <th scope="row"><bdi>{name}</bdi></th>
                    <td>{t(`emp.step.${STEPS[form.step] ?? 'person'}` as MessageKey)}</td>
                    <td>{when(d.updatedAt)}</td>
                    <td>{when(d.expiresAt)}</td>
                    <td className="erp-row">
                      <Button variant="secondary" isDisabled={!writable} onPress={() => { void navigate(`${EMPLOYEES_PATH}/new?draft=${d.id}`); }}>{t('emp.drafts.continue')}</Button>
                      <Button variant="quiet" isDisabled={!writable} onPress={() => setRemoving(d)}>{t('emp.drafts.delete')}</Button>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </ScrollRegion>
      ))}
      {removing && (
        <Dialog title={t('emp.drafts.delete.title')} isOpen onOpenChange={(open) => { if (!open) setRemoving(null); }}
          actions={(close) => (<><Button variant="quiet" onPress={close}>{t('emp.dialog.cancel')}</Button><Button variant="danger" isPending={remove.isPending} onPress={() => remove.mutate(removing)}>{t('emp.drafts.delete')}</Button></>)}>
          <p>{t('emp.drafts.delete.body')}</p>
        </Dialog>
      )}
    </div>
  );
}
