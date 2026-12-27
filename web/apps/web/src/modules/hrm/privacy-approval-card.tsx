// A privacy request in the approvals inbox (slice S1.89 part b; FR-ADM-SEC-06, FR-XM-32): the second person sees what goes and what stays before deciding, and that an approved erasure is carried out by itself in the
// next nightly run. The decision stays the inbox's own.
import { useQuery } from '@tanstack/react-query';
import { Banner, Skeleton } from '@erp/ui';
import { isolate, useText } from '@erp/i18n';
import { privacyApi } from '../../api/privacy';
import type { ApprovalCardProps } from '../kernel/approval-cards';
import { CONFIDENTIAL, PRIVACY_KEY, StoredPlan, useNames, usePrivacyFormat, usePrivacyRefusal } from './privacy-parts';

export default function PrivacyApprovalCard({ documentId }: ApprovalCardProps) {
  const { t } = useText();
  const refusal = usePrivacyRefusal();
  const request = useQuery({ queryKey: [...PRIVACY_KEY, 'one', documentId], queryFn: ({ signal }) => privacyApi.one(documentId, signal), ...CONFIDENTIAL });
  const f = usePrivacyFormat();
  const name = useNames([request.data?.employmentId ?? null]);
  if (request.isPending) return <Skeleton lines={4} />;
  const subjects = request.data?.plan?.subjects ?? [];
  const who = request.data?.kind === 'retention' ? t('prv.people', { count: f.count(subjects.length) }) : name(request.data?.employmentId ?? null) || subjects[0]?.personNo || '';
  const copy = request.data?.kind === 'access';
  return (
    <section aria-label={t('prv.card')} className="erp-stack">
      {request.isError ? <p role="status">{refusal(request.error)}</p> : (<>
        <p><strong>{t('prv.about', { who: isolate(who) })}</strong></p>
        <Banner tone={copy ? 'info' : 'warning'} {...(copy ? {} : { title: t('prv.erasure.final') })}>{t(copy ? 'prv.card.access' : 'prv.erasure.night')}</Banner>
        <StoredPlan subjects={subjects} /></>)}
    </section>
  );
}
