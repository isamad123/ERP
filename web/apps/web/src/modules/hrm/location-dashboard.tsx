// The location part of the live attendance dashboard (slice S1.64c, R-984; FR-HRM-ATT-68, OFF-08): today's people who punched from the phone under the remote rules,
// on field duty, or whose punch was sent later; each count opens the people behind it (the same scope as the counts). Counts and names only, never a position.
import { useInfiniteQuery } from '@tanstack/react-query';
import { Button, EmptyState, ErrorPanel, ScrollRegion, Skeleton } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import type { DashboardFilter, LocationTotals } from '../../api/attendance-reports';
import { LOCATION_FLAGS, locationApi, type LocationFlag, type LocationPerson } from '../../api/location';
import { isDenied, PAGE, useNumberText, type useOrgNames } from './live-parts';
import './location-messages';
import './location.css';

const COUNT_OF: Record<LocationFlag, 'remote' | 'fieldDuty' | 'syncedLater'> = { remote: 'remote', field_duty: 'fieldDuty', synced_later: 'syncedLater' };

/** The three location counts as buttons; shown only when the server answers them. */
export function LocationCards({ counts, selected, onOpen }: { counts: LocationTotals; selected: string | null; onOpen: (flag: LocationFlag) => void }) {
  const { t } = useText();
  const text = useNumberText();
  if (counts.remote === undefined && counts.fieldDuty === undefined && counts.syncedLater === undefined) return null;
  return (
    <div className="erp-live-cards" role="group" aria-label={t('loc.dash.cards')}>
      {LOCATION_FLAGS.map((flag) => (
        <button key={flag} type="button" className="erp-card erp-live-card" data-selected={selected === flag || undefined} aria-pressed={selected === flag} onClick={() => onOpen(flag)}>
          <span className="erp-live-card-count">{text.count(counts[COUNT_OF[flag]] ?? 0)}</span>
          <span className="erp-live-card-label">{t(`loc.dash.${flag}` as MessageKey)}</span>
        </button>
      ))}
    </div>
  );
}

/** The people behind a location count, paged with "Show more", refreshed with the counts. */
export function LocationPeopleList({ filter, flag, onClose, refetchMs, names }: {
  filter: DashboardFilter; flag: LocationFlag; onClose: () => void; refetchMs: number; names: ReturnType<typeof useOrgNames>;
}) {
  const { t } = useText();
  const text = useNumberText();
  const people = useInfiniteQuery({
    queryKey: ['hrm', 'attendance-live', 'location-people', filter, flag],
    queryFn: ({ pageParam, signal }) => locationApi.locationPeople({ ...filter, flag, limit: PAGE, offset: pageParam }, signal),
    initialPageParam: 0,
    getNextPageParam: (last, all) => (last.more ? all.reduce((n, p) => n + p.items.length, 0) : undefined),
    refetchInterval: refetchMs,
  });
  const rows: LocationPerson[] = people.data?.pages.flatMap((p) => p.items) ?? [];
  const total = people.data?.pages[0]?.total ?? 0;
  const title = t('loc.dash.people', { what: t(`loc.dash.${flag}` as MessageKey) });
  return (
    <section className="erp-stack" aria-label={title}>
      <div className="erp-row erp-wrap">
        <h2>{title}</h2>
        {people.data && <span className="erp-muted">{t('alive.people.count', { count: text.count(total) })}</span>}
        <Button variant="quiet" onPress={onClose}>{t('alive.people.close')}</Button>
      </div>
      {people.isPending && <Skeleton />}
      {people.isError && <ErrorPanel title={t('alive.people.error')} message={isDenied(people.error) ? t('alive.denied') : t('alive.people.error')} action={<Button variant="primary" onPress={() => { void people.refetch(); }}>{t('common.retry')}</Button>} />}
      {people.data && rows.length === 0 && <EmptyState title={t('alive.people.empty')} />}
      {rows.length > 0 && (
        <ScrollRegion className="erp-loc-scroll" label={title}><table className="erp-table erp-loc-table">
          <caption className="erp-visually-hidden">{title}</caption>
          <thead><tr>
            <th scope="col">{t('alive.col.employeeNo')}</th><th scope="col">{t('alive.col.name')}</th><th scope="col">{t('alive.col.unit')}</th><th scope="col">{t('alive.col.location')}</th>
            <th scope="col">{t('alive.col.status')}</th><th scope="col">{t('alive.col.firstPunch')}</th><th scope="col">{t('loc.dash.flags')}</th>
          </tr></thead>
          <tbody>{rows.map((p) => (
            <tr key={p.employmentId}>
              <td><bdi>{p.employeeNo}</bdi></td>
              <td><bdi>{`${p.firstName} ${p.lastName ?? ''}`.trim()}</bdi></td>
              <td><bdi>{names.unitName(p.unitId)}</bdi></td>
              <td><bdi>{names.locationName(p.locationId)}</bdi></td>
              <td>{t(`alive.status.${p.status}` as MessageKey)}</td>
              <td><bdi>{p.firstPunch ? text.dateTime(p.firstPunch) : ''}</bdi></td>
              <td>{[p.remote ? t('loc.dash.remote') : null, p.fieldDuty ? t('loc.dash.field_duty') : null, p.syncedLater ? t('loc.dash.synced_later') : null].filter(Boolean).join(', ')}</td>
            </tr>))}</tbody>
        </table></ScrollRegion>
      )}
      {people.hasNextPage && <div><Button variant="secondary" isPending={people.isFetchingNextPage} onPress={() => { void people.fetchNextPage(); }}>{t('alive.people.more')}</Button></div>}
    </section>
  );
}
