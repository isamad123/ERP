// The compliance tile of the home page (slice S1.46a Build item 1, "overdue appears on the HR workspace queue"; R-383): how many tasks are overdue and how many are due soon, for the person's own scope.
// It shows nothing while nothing is open or late, so a quiet company sees no tile. The count comes from the server's summary (the same data scope as the task list).
import { useQuery } from '@tanstack/react-query';
import { CalendarClock } from 'lucide-react';
import { Link } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { complianceApi } from '../../api/compliance';
import { useShell } from '../../shell/context';
import './compliance-messages';

export function ComplianceWidget() {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const { activeCompany } = useShell();
  const summary = useQuery({ queryKey: ['hrm', 'compliance', 'summary', activeCompany?.id], queryFn: ({ signal }) => complianceApi.summary(activeCompany?.id, signal), retry: false });
  const data = summary.data;
  if (!data || data.overdue + data.dueSoon === 0) return null;
  return (
    <li className="erp-tile">
      <CalendarClock size={24} aria-hidden="true" />
      {data.overdue > 0 && <h2>{t('cpl.widget.overdue', { count: formatInteger(data.overdue, numbers), n: data.overdue })}</h2>}
      {data.dueSoon > 0 && <p>{t('cpl.widget.dueSoon', { count: formatInteger(data.dueSoon, numbers), n: data.dueSoon })}</p>}
      <Link href="/payroll/compliance">{t('cpl.widget.open')}</Link>
    </li>
  );
}
