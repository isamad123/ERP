// The portal's tiles for the home page (slice S1.26a Build item 5): my open requests and, for a manager, the team's contracts that end soon. Each tile is one list item of the home page's grid.
import { useQuery } from '@tanstack/react-query';
import { ClipboardList, CalendarClock } from 'lucide-react';
import { Link } from '@erp/ui';
import { formatDate, formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { meApi } from '../../api/me';
import { ME_KEY } from './me-parts';

const useHome = () => useQuery({ queryKey: [...ME_KEY, 'home'], queryFn: ({ signal }) => meApi.home(undefined, signal), retry: false });

export function MyRequestsWidget() {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const home = useHome();
  if (!home.data) return null; // a person with no employment, or while loading, sees no tile
  const open = home.data.openChangeRequests + home.data.openServiceRequests;
  return (
    <li className="erp-tile">
      <ClipboardList size={24} aria-hidden="true" />
      <h2>{open > 0 ? t('me.widget.requests', { count: formatInteger(open, numbers), n: open }) : t('me.widget.requests.none')}</h2>
      <Link href="/me/requests">{t('me.widget.requests.open')}</Link>
    </li>
  );
}

export function TeamEndsWidget() {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const home = useHome();
  const ends = home.data?.teamContractEnds ?? [];
  if (ends.length === 0) return null;
  return (
    <li className="erp-tile">
      <CalendarClock size={24} aria-hidden="true" />
      <h2>{t('me.widget.ends', { count: formatInteger(ends.length, numbers), n: ends.length })}</h2>
      <ul className="erp-list">{ends.slice(0, 5).map((e) => (<li key={e.employmentId}><bdi>{e.name || e.employeeNo}</bdi> · {formatDate(`${e.date}T12:00:00Z`, lang, timeZone, numbers)}</li>))}</ul>
    </li>
  );
}
