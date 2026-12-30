// The sign-off of a review in the shared approvals inbox (slice G33; FR-HRM-PRF-09, FR-XM-32): the answers and the score that are signed off, as the page of the review shows them: peer and 360 answers
// combined only, and withheld under the smallest number. The decision buttons stay the inbox's own.
import { useQuery } from '@tanstack/react-query';
import { Skeleton } from '@erp/ui';
import { useText } from '@erp/i18n';
import { reviewsApi } from '../../api/reviews';
import type { ApprovalCardProps } from '../kernel/approval-cards';
import { usePerfMessage } from './performance-parts';
import { ResultsAnswers } from './reviews-results';

export default function ReviewApprovalCard({ documentId }: ApprovalCardProps) {
  const { t } = useText();
  const message = usePerfMessage();
  const results = useQuery({ queryKey: ['hrm', 'reviews', 'results', documentId], queryFn: ({ signal }) => reviewsApi.results(documentId, signal), retry: false });
  if (results.isPending) return <Skeleton lines={5} />;
  return (
    <section aria-label={t('rev.results.title')} className="erp-stack">
      {results.isError ? <p className="erp-muted" role="status">{message(results.error)}</p> : <ResultsAnswers results={results.data} />}
    </section>
  );
}
