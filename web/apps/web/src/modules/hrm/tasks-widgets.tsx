// The home tile "my field tasks" (slice S1.67c Build item 21; FR-HRM-SSP-03): how many tasks wait for the person (assigned, acknowledged, in progress or returned) and how many of
// those are overdue, with a link. One page of the person's own tasks is asked for; the tile draws nothing while it cannot be answered (not licensed, no permission).
import { useQuery } from '@tanstack/react-query';
import { ClipboardList } from 'lucide-react';
import { Link } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { tasksApi } from '../../api/tasks';
import { OPEN_STATUSES } from './tasks-model';
import './tasks-messages';

export function MyTasksWidget() {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const answer = useQuery({ queryKey: ['hrm', 'tasks', 'tile'], queryFn: ({ signal }) => tasksApi.mine({ limit: 200 }, signal), retry: false });
  if (!answer.data) return null;
  const open = answer.data.items.filter((x) => OPEN_STATUSES.includes(x.status));
  const overdue = open.filter((x) => x.overdue).length;
  return (
    <li className="erp-tile">
      <ClipboardList size={24} aria-hidden="true" />
      <h2>{open.length > 0 ? t('tf.tile.open', { count: formatInteger(open.length, numbers), n: open.length }) : t('tf.tile.none')}</h2>
      {overdue > 0 && <p>{t('tf.tile.overdue', { count: formatInteger(overdue, numbers), n: overdue })}</p>}
      <Link href="/tasks/mine">{t('tf.tile.open.link')}</Link>
    </li>
  );
}
