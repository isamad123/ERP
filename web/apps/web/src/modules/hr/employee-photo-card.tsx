// What the approver of a photo change sees in the approvals inbox (gap part G3, line B11): the new picture, so that nobody approves what they cannot see. Other changes of personal data have their fields in the
// inbox itself and no card.
import { useQuery } from '@tanstack/react-query';
import { Banner, Skeleton } from '@erp/ui';
import { useText } from '@erp/i18n';
import { employeesApi } from '../../api/employees';
import type { ApprovalCardProps } from '../kernel/approval-cards';
import { usePhoto } from './employee-photo';
import './employees-messages';

export default function PhotoApprovalCard({ documentId }: ApprovalCardProps) {
  const { t } = useText();
  const change = useQuery({ queryKey: ['hrm', 'change-request', documentId], queryFn: () => employeesApi.changeRequest(documentId), retry: false });
  const proposed = change.data?.proposed as { fileId?: string } | string | undefined;
  const fileId = change.data?.entityType === 'photo' && typeof proposed === 'object' ? proposed.fileId : null;
  const image = usePhoto(fileId);
  if (change.data && change.data.entityType !== 'photo') return null;
  if (change.isPending) return <Skeleton lines={2} />;
  return (
    <section className="erp-stack" aria-label={t('emp.photo.new')}>
      <h3>{t('emp.photo.new')}</h3>
      {image.isPending && fileId ? <Skeleton lines={2} /> : image.data ? <img className="erp-emp-photo" src={image.data} alt={t('emp.photo.new')} width={96} height={96} /> : <Banner tone="warning">{t('emp.photo.hidden')}</Banner>}
    </section>
  );
}
