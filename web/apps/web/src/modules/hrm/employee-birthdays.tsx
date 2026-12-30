// Colleagues' birthdays of one's own team and unit (G14, R-3695; FR-HRM-SSP-02): a home tile and a section of My team. Name, day and month only: the server never sends the year. A
// company that switched them off, or nobody in the next 30 days, leaves the tile out.
import { useQuery } from '@tanstack/react-query';
import { useLocaleSettings, useText } from '@erp/i18n';
import { meApi } from '../../api/me';
import { useShell } from '../../shell/context';
import './me-messages';

export function Birthdays() {
  const { t } = useText();
  const { can } = useShell();
  const { tag, numbers } = useLocaleSettings();
  const list = useQuery({ queryKey: ['hrm', 'me', 'birthdays'], queryFn: ({ signal }) => meApi.birthdays(signal), enabled: can('hrm.employments.read'), retry: false });
  if (!list.data?.enabled || list.data.items.length === 0) return null;
  const day = (date: string) => new Intl.DateTimeFormat(tag, { day: 'numeric', month: 'long', timeZone: 'UTC', numberingSystem: numbers.digits === 'western' ? 'latn' : 'arabext' }).format(new Date(`${date}T12:00:00Z`));
  return (
    <section className="erp-card erp-stack" aria-label={t('me.birthdays.title')}>
      <h2>{t('me.birthdays.title')}</h2>
      <ul className="erp-list">{list.data.items.slice(0, 10).map((b) => (<li key={b.employmentId}><bdi>{b.name}</bdi> · {day(b.date)}</li>))}</ul>
    </section>
  );
}
