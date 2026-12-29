// A loan whose borrower moved to another company of the group (slice S1.75b, R-2067, R-2068; FR-XM-30): on the loan page, whether the rest moved or why not yet, and for a person who may, the
// push and the choice of the new company's loan type. Nothing is shown for a loan without a transfer. The server decides every state again.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, SelectField, useToast } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { loansApi, type LoanDetail, type LoanMoveItem } from '../../api/loans';
import { useShell } from '../../shell/context';
import { useRefusal } from './run-support';
import './runs-messages';

export function LoanTransferPanel({ d }: { d: LoanDetail }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const { can, writable } = useShell();
  const toast = useToast();
  const client = useQueryClient();
  const refusal = useRefusal();
  const [type, setType] = useState<string | null>(null);
  const stateText = (i: LoanMoveItem) => t(`loan.move.state.${i.state}` as MessageKey, { no: i.movedToLoanNo ?? '' });
  const key = ['hrm', 'loans', 'move', d.employmentId];
  // 404: the other company is outside the person's scope; then the page says nothing about the move.
  const move = useQuery({ queryKey: key, queryFn: ({ signal }) => loansApi.move(d.employmentId, signal), retry: false, enabled: d.borrowerMoved === true });
  const item = move.data?.items.find((i) => i.loanId === d.id);
  const push = useMutation({
    mutationFn: () => loansApi.moveNow(d.employmentId, item?.state === 'needs_type' && type ? [{ loanId: d.id, toLoanTypeId: type }] : []),
    onSuccess: async (answer) => {
      const now = answer.items.find((i) => i.loanId === d.id);
      await client.invalidateQueries({ queryKey: ['hrm', 'loans'] });
      if (now) toast[now.state === 'moved' ? 'success' : 'info'](stateText(now));
    },
  });
  if (d.transferredFromLoanId) return <p className="erp-muted">{t('loan.move.from')}</p>;
  if (!move.data || !item) return null;
  const types = move.data.types.filter((x) => x.kind === item.kind);
  const mayMove = writable && can('hrm.loans.transfer') && (item.state === 'due' || item.state === 'needs_type');
  return (
    <section className="erp-stack" aria-label={t('loan.move.title')}>
      <h2>{t('loan.move.title')}</h2>
      <p>{t('loan.move.intro', { date: formatDate(`${move.data.firstDay}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) })}</p>
      <Banner tone={item.state === 'moved' ? 'success' : 'info'}>{stateText(item)}</Banner>
      {item.hasGuarantor && item.state !== 'left' && <p className="erp-muted">{t('loan.move.guarantor')}</p>}
      {mayMove && item.state === 'needs_type' && <SelectField label={t('loan.move.type')} isRequired value={type} onChange={setType} options={types.map((x) => ({ id: x.id, label: x.code }))} />}
      {mayMove && <div className="erp-row"><Button isPending={push.isPending} isDisabled={item.state === 'needs_type' && type === null} onPress={() => push.mutate()}>{t('loan.move.now')}</Button></div>}
      {push.isError && <Banner tone="danger">{push.error instanceof ApiProblem ? refusal(push.error) : refusal(null)}</Banner>}
    </section>
  );
}
