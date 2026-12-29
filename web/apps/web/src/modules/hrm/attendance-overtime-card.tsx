// Overtime in the shared approvals inbox (G10, FR-HRM-ATT-12, R-3559): the person whose turn it is may set fewer minutes before approving. The Approve button of the
// task stays the inbox's own; without a saved figure what was asked or worked is allowed, within the policy's limits.
import { useState } from 'react';
import { useMutation } from '@tanstack/react-query';
import { useText } from '@erp/i18n';
import { Banner, Button, TextField, useToast } from '@erp/ui';
import { attendanceDaysApi } from '../../api/attendance-days';
import { useShell } from '../../shell/context';
import type { ApprovalCardProps } from '../kernel/approval-cards';
import { useRefusal } from './attendance-own';
import './attendance-days-messages';

export default function OvertimeApprovalCard({ documentId }: ApprovalCardProps) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const [minutes, setMinutes] = useState('');
  const count = /^\d{1,4}$/.test(minutes.trim()) ? Number(minutes.trim()) : null;
  const save = useMutation({
    mutationFn: () => attendanceDaysApi.allowOvertime(documentId, count),
    onSuccess: () => toast.success(t(count === null ? 'atd.ot.allow.removed' : 'atd.ot.allow.saved')),
  });
  return (
    <section aria-label={t('atd.ot.allow.card')} className="erp-stack">
      {save.isError && <Banner tone="danger">{refusal(save.error)}</Banner>}
      <TextField label={t('atd.ot.allow')} help={t('atd.ot.allow.help')} value={minutes} onChange={setMinutes} inputMode="numeric" isCode maxLength={4} />
      <div className="erp-row">
        <Button variant="secondary" isDisabled={!writable || (minutes.trim() !== '' && (count === null || count < 1))} isPending={save.isPending} onPress={() => save.mutate()}>{t('atd.ot.allow.save')}</Button>
      </div>
    </section>
  );
}
