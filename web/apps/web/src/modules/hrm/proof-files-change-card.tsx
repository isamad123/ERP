// The card of a change of personal data in the approvals inbox (G14, R-3691; FR-HRM-WSP-20): the proof the person attached, to open before deciding. The values themselves are the
// inbox's own fields.
import { useText } from '@erp/i18n';
import { PROOF_OWNER } from '../../api/attendance-requests';
import type { ApprovalCardProps } from '../kernel/approval-cards';
import { ProofList } from './proof-files';
import './requests-messages';

export default function ChangeApprovalCard({ documentId }: ApprovalCardProps) {
  const { t } = useText();
  return (
    <section className="erp-stack" aria-label={t('req.proof')}>
      <h3>{t('req.proof')}</h3>
      <ProofList owner={PROOF_OWNER.change} ownerId={documentId} canDelete={false} />
    </section>
  );
}
