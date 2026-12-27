// A week of project hours in the shared approvals inbox (slice S1.90; FR-HRM-ATT-22, FR-XM-32): the hours as they were entered and, for a correction, what changes. The decision buttons stay the inbox's own.
import { useQuery } from '@tanstack/react-query';
import { Banner, Skeleton } from '@erp/ui';
import { useText } from '@erp/i18n';
import { timesheetsApi } from '../../api/timesheets';
import type { ApprovalCardProps } from '../kernel/approval-cards';
import { TS, useWords, WeekTable } from './timesheets-table';

export default function TimesheetApprovalCard({ documentId }: ApprovalCardProps) {
  const { t } = useText();
  const words = useWords();
  const week = useQuery({ queryKey: [...TS, 'week', documentId], queryFn: ({ signal }) => timesheetsApi.week(documentId, signal), retry: false });
  return (
    <section aria-label={t('ts.card')} className="erp-stack">
      {week.isPending ? <Skeleton lines={5} /> : week.isError ? <p className="erp-muted" role="status">{words(week.error)}</p> : (
        <>
          {week.data.sheet.correctionReason && <Banner tone="info" title={t('ts.correction.title', { no: week.data.sheet.versionNo })}><bdi dir="auto">{week.data.sheet.correctionReason}</bdi></Banner>}
          <WeekTable week={week.data} />
        </>)}
    </section>
  );
}
