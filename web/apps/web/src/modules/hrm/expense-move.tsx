// Another way of payment for an approved claim whose salary does not come (X3, R-3355; FR-HRM-EXP-05, EXP-06): the next open month, or a payment run, with the reason. Shown only where the server says so
// (`canMovePayment`: who makes payment runs for claims, never the claimant); a run that has taken the claim keeps it.
import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Banner, Button, SelectField, TextAreaField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { expensesApi, MOVE_WAYS, type ClaimView, type MoveWay } from '../../api/expenses';
import { useAnswerWords, useChange } from '../../app/answer';
import { useShell } from '../../shell/context';
import './expenses-messages';

export function MovePayment({ view }: { view: ClaimView }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  const [way, setWay] = useState<MoveWay | null>(null);
  const [reason, setReason] = useState('');
  const change = useChange(useAnswerWords(t('expc.error.generic')), () => queryClient.invalidateQueries({ queryKey: ['hrm', 'expenses'] }));
  const send = () => change.run(() => expensesApi.move(view.id, way as MoveWay, reason.trim()), async () => {
    setWay(null); setReason('');
    toast.success(t('expc.move.done'));
    await queryClient.invalidateQueries({ queryKey: ['hrm', 'expenses'] });
  });
  return (
    <section className="erp-stack" aria-label={t('expc.move.title')}>
      <h2>{t('expc.move.title')}</h2>
      <p className="erp-muted">{t('expc.move.body')}</p>
      {change.problem && <Banner tone="danger">{change.problem}</Banner>}
      <SelectField label={t('expc.facts.payment')} options={MOVE_WAYS.map((w) => ({ id: w, label: t(w === 'payment_run' ? 'expc.via.payment_batch' : 'expc.move.next_salary') }))} value={way} isDisabled={!writable || change.busy} onChange={(w) => setWay(w as MoveWay)} />
      {way && <TextAreaField label={t('expc.decide.reason')} help={t('expc.move.reason.help')} isRequired maxLength={1000} value={reason} onChange={setReason} />}
      {way && <div><Button variant="primary" isDisabled={!writable || !reason.trim()} isPending={change.busy} onPress={() => { void send(); }}>{t('expc.move.title')}</Button></div>}
    </section>
  );
}
