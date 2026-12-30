// Choosing somebody for a course or an outside certificate (gap part G34, line B163; FR-HRM-LND-02, -03): anybody the server finds for the caller, so a manager the own team and HR the company, also people without a
// seat or a record yet. The server judges the choice again.
import { useState } from 'react';
import { Button, Dialog, type Option } from '@erp/ui';
import { useText } from '@erp/i18n';
import { useShell } from '../../shell/context';
import { EmployeePicker } from '../hr/employee-pickers';
import './learning-messages';

export interface Person { employmentId: string; label: string }

export function PickPerson({ title, onPick, onClose }: { title: string; onPick: (person: Person) => void; onClose: () => void }) {
  const { t } = useText();
  const { activeCompany } = useShell();
  const [chosen, setChosen] = useState<Option | null>(null);
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('lrn.cancel')}</Button>
        <Button variant="primary" isDisabled={!chosen} onPress={() => { if (chosen) onPick({ employmentId: chosen.id, label: [chosen.detail, chosen.label].filter(Boolean).join(' ') }); }}>{t('lrn.team.continue')}</Button>
      </>}>
      <EmployeePicker label={t('lrn.field.employee')} mode="employment" listsOnOpen isRequired {...(activeCompany ? { companyId: activeCompany.id } : {})} value={chosen} onChange={setChosen} />
    </Dialog>
  );
}
