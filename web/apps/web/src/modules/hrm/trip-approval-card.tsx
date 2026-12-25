// The travel request in the shared approvals inbox (slice S1.75d; FR-HRM-EXP-04, FR-XM-32): the trip with its itinerary and, when an advance is asked for and the person may decide, how much of it is
// allowed. The Approve button of the task stays the inbox's own; without a saved amount the whole advance asked for is allowed.
import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Skeleton, TextField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { AMOUNT } from '../../api/expenses';
import { travelApi, type TripView } from '../../api/travel';
import { useShell } from '../../shell/context';
import type { ApprovalCardProps } from '../kernel/approval-cards';
import { trimZeros } from './expense-model';
import { useExpenseRefusal } from './expense-parts';
import { TripFacts, useTrip } from './trips';
import './trips-messages';

export default function TripApprovalCard({ documentId }: ApprovalCardProps) {
  const { t } = useText();
  const refusal = useExpenseRefusal();
  const trip = useTrip(documentId);
  if (trip.isPending) return <Skeleton lines={5} />;
  return (
    <section aria-label={t('trip.card')} className="erp-stack">
      {trip.isError ? <p className="erp-muted" role="status">{refusal(trip.error)}</p> : <><TripFacts view={trip.data} />{trip.data.canDecide && !trip.data.amountsHidden && <Allow view={trip.data} />}</>}
    </section>
  );
}

function Allow({ view }: { view: TripView }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useExpenseRefusal();
  const queryClient = useQueryClient();
  const [amount, setAmount] = useState(trimZeros(view.advanceApproved ?? view.advanceRequested ?? ''));
  const save = useMutation({
    mutationFn: () => travelApi.allow(view.id, amount.trim()),
    onSuccess: async () => { toast.success(t('trip.allow.saved')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'trips'] }); },
  });
  return (
    <div className="erp-stack">
      {save.isError && <Banner tone="danger">{refusal(save.error)}</Banner>}
      <TextField label={t('trip.allow', { currency: view.currencyCode })} help={t('trip.allow.help')} value={amount} onChange={setAmount} />
      <div className="erp-row"><Button variant="secondary" isDisabled={!writable || !AMOUNT.test(amount.trim())} isPending={save.isPending} onPress={() => save.mutate()}>{t('trip.allow.save')}</Button></div>
    </div>
  );
}
