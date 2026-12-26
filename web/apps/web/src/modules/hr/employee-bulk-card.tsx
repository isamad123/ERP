// What the approver of a bulk update, or of its rollback, sees under the task in the approvals inbox (slice S1.87b, R-2594): the new value by name and each person's change. The decision buttons and the link to the page
// are the inbox's own.
import { useText } from '@erp/i18n';
import type { ApprovalCardProps } from '../kernel/approval-cards';
import { BulkSummary } from './employee-bulk';

export default function BulkApprovalCard({ documentId }: ApprovalCardProps) {
  const { t } = useText();
  return <section aria-labelledby="erp-bulk-card" className="erp-stack"><h3 id="erp-bulk-card">{t('blk.card')}</h3><BulkSummary id={documentId} /></section>;
}
