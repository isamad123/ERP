// Reviews (slice S1.49b; FR-HRM-PRF-04, FR-HRM-PRF-09, GHR-02): `/performance/reviews` my reviews, `/team` the team's reviews of a cycle, `/outcomes` the outcome suggestions, `/rate/:assignmentId` one review
// to answer and `/:participantId` a person's review page (reviewers, results, sign-off). The server decides what each person may see; the screen shows what it sends.
import type { ReactNode } from 'react';
import { Route, Routes, useLocation } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { EmptyState, Link, PageHeader } from '@erp/ui';
import { useText } from '@erp/i18n';
import { useShell } from '../../shell/context';
import { MyReviews, RatePage } from './reviews-inbox';
import { ParticipantPage } from './reviews-participant';
import { OutcomesTab, TeamReviews } from './reviews-team';
import { REVIEWS } from './reviews-parts';
import './reviews.css';
import './reviews-messages';

export default function ReviewsScreen() {
  return (
    <Routes>
      <Route index element={<Hub><MyReviews /></Hub>} />
      <Route path="team" element={<Hub><TeamReviews /></Hub>} />
      <Route path="outcomes" element={<Hub><OutcomesTab /></Hub>} />
      <Route path="rate/:assignmentId" element={<RatePage />} />
      <Route path=":participantId" element={<ParticipantPage />} />
    </Routes>
  );
}

function Hub({ children }: { children: ReactNode }) {
  const { t } = useText();
  const { can } = useShell();
  const { pathname } = useLocation();
  useDocumentTitle(t('nav.reviews'));
  if (!can('hrm.review_participants.read')) return <div className="erp-page"><PageHeader title={t('nav.reviews')} /><EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState></div>;
  const tabs = [
    { href: REVIEWS, label: t('rev.tab.my') },
    ...(can('hrm.review_cycles.read') ? [{ href: `${REVIEWS}/team`, label: t('rev.tab.team') }] : []), // the team's reviews start from the cycles; an employee reads none
    ...(can('hrm.review_participants.outcomes') ? [{ href: `${REVIEWS}/outcomes`, label: t('rev.tab.outcomes') }] : []),
  ];
  const here = pathname.replace(/\/$/, '');
  return (
    <div className="erp-page">
      <PageHeader title={t('nav.reviews')} description={t('rev.description')} />
      <nav className="erp-rev-nav" aria-label={t('rev.tabs')}>
        {tabs.map((x) => <Link key={x.href} href={x.href} {...(here === x.href ? { 'aria-current': 'page' as const } : {})}>{x.label}</Link>)}
      </nav>
      {children}
    </div>
  );
}
