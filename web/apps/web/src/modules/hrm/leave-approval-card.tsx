// The leave card of the shared approvals inbox (slice S1.33a; FR-HRM-LVE-05, -16, GHR-09, FR-XM-32): under the generic fields of a leave request (or the cancellation of approved
// leave) the manager sees the days counted one by one (sandwich days marked), the balance before and after, the employee's reason, the supporting documents, who applied (and for whom) and the
// coverage warning: how many of the team are away on each day against the limit. The warning never blocks; the decision buttons are the inbox's.
import './leave.css';
import { useQuery } from '@tanstack/react-query';
import { TriangleAlert } from 'lucide-react';
import { Banner, Skeleton } from '@erp/ui';
import { formatInteger, isolate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { leaveApi } from '../../api/leave';
import { PROOF_OWNER } from '../../api/attendance-requests';
import type { ApprovalCardProps } from '../kernel/approval-cards';
import { ProofList } from './proof-files';
import { DayList, LeaveFacts, LeaveSum, useDay } from './leave-parts';
import './leave-messages';

export default function LeaveApprovalCard({ documentId }: ApprovalCardProps) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const day = useDay();
  const details = useQuery({ queryKey: ['hrm', 'leave', 'details', documentId], queryFn: ({ signal }) => leaveApi.details(documentId, signal), retry: false });
  const coverage = useQuery({ queryKey: ['hrm', 'leave', 'coverage', documentId], queryFn: ({ signal }) => leaveApi.coverage(documentId, signal), retry: false });

  if (details.isPending) return <Skeleton lines={5} />;
  if (details.isError) return <section aria-label={t('leave.card.title')}><p className="erp-muted" role="status">{t('leave.card.unavailable')}</p></section>;
  const d = details.data;
  return (
    <section aria-labelledby="erp-leave-card" className="erp-stack">
      <h3 id="erp-leave-card">{t('leave.card.title')}</h3>
      <dl className="erp-facts">
        <LeaveFacts d={d} />
        {d.impact && <LeaveSum of={d.impact} unit={d.unit} />}
      </dl>
      {d.dayList.length > 0 && <DayList unit={d.unit} days={d.dayList.map((x) => ({ date: x.date, quantity: x.quantity, kind: x.kind, text: t(`leave.day.kind.${x.kind}` as MessageKey) }))} />}
      <div className="erp-stack">
        <h4>{t('leave.request.files')}</h4>
        <ProofList owner={PROOF_OWNER.leave} ownerId={d.id} canDelete={false} />
      </div>
      <div className="erp-stack" aria-live="polite">
        {coverage.isPending && <Skeleton lines={2} />}
        {coverage.isError && <p className="erp-muted">{t('leave.coverage.unavailable')}</p>}
        {coverage.data && !coverage.data.teamKnown && <Banner tone="info" title={t('leave.coverage.unknown')}>{t('leave.coverage.unknown.body')}</Banner>}
        {coverage.data?.teamKnown && coverage.data.warn && (
          <Banner tone="warning" title={t('leave.coverage.warn.title')}>
            <p className="erp-row"><TriangleAlert size={16} aria-hidden="true" />{t('leave.coverage.warn.body')}</p>
            <ul>
              {coverage.data.days.filter((x) => x.warn).map((x) => (
                <li key={x.date}>
                  {t('leave.coverage.line', { away: formatInteger(x.away, numbers), size: formatInteger(x.teamSize, numbers), date: day(x.date), limit: formatInteger(coverage.data.limitPercent, numbers) })}
                  {x.people.length > 0 && <> {t('leave.coverage.names', { names: x.people.map((p) => isolate([p.firstName, p.lastName].filter(Boolean).join(' ') || p.employeeNo)).join(', ') })}</>}
                </li>))}
            </ul>
          </Banner>)}
        {coverage.data?.teamKnown && !coverage.data.warn && <p className="erp-muted">{t('leave.coverage.ok', { limit: formatInteger(coverage.data.limitPercent, numbers) })}</p>}
      </div>
    </section>
  );
}
