// The form of a probation review in the approvals inbox (G30, FR-HRM-ONB-12): how far it is and the way to it, where HR answers HR's own questions. The decision stays the inbox's own.
import { useQuery } from '@tanstack/react-query';
import { Banner, Skeleton } from '@erp/ui';
import { useText } from '@erp/i18n';
import { separationsApi } from '../../api/separations';
import type { ApprovalCardProps } from '../kernel/approval-cards';
import { FormState } from './probations';
import { useRefusal } from './separations-parts';
import './separations-messages';

export default function ProbationApprovalCard({ documentId }: ApprovalCardProps) {
  const { t } = useText();
  const refusal = useRefusal();
  const form = useQuery({ queryKey: ['hrm', 'probations', 'form', documentId], queryFn: ({ signal }) => separationsApi.reviewForm(documentId, signal) });
  if (form.isPending) return <Skeleton />;
  if (form.isError) return <p className="erp-muted" role="status">{refusal(form.error)}</p>;
  if (!form.data) return null;
  return (
    <section aria-label={t('sep.form.name')} className="erp-stack">
      <FormState form={form.data} />
      {form.data.status === 'sent' && form.data.hrOpen && <Banner tone="warning">{t('sep.form.hrFirst')}</Banner>}
    </section>
  );
}
