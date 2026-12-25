// Phone sync health (slice S1.61b Build item 11; FR-KRN-SYN-08): what the customer's phones sent and how it went over the last days, phones behind or not seen,
// unconfirmed wipes, uploads and push messages, and the phones with a problem. Read-only; a phone is managed on the Phones tab of its person's user record.
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, EmptyState, Link, StatusChip, type Status } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { opsApi, type SyncHealth } from '../../api/ops';
import { useShell } from '../../shell/context';
import { Loaded, useFormats } from './ops-parts';

const POLL_MS = 30000;
const PROBLEM: Record<string, Status> = { wipe_unconfirmed: 'blocked', not_seen: 'inactive', behind: 'pending', conflicts: 'pending', rejected: 'blocked', clock: 'info' };

/** The "Phone sync" tab of the job centre (shown when the customer holds the mobile apps). */
export function SyncHealthBody() {
  const { t } = useText();
  const { can } = useShell();
  const query = useQuery({ queryKey: ['sync-health'], queryFn: opsApi.syncHealth, refetchOnMount: 'always', refetchInterval: POLL_MS, enabled: can('job.runs.read') });
  if (!can('job.runs.read')) return <Banner tone="danger">{t('ops.denied')}</Banner>;
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('syh.description')}</p>
      <div><Button variant="secondary" onPress={() => { void query.refetch(); }}>{t('ops.refresh')}</Button></div>
      <Loaded query={query}>{(h) => <Body h={h} />}</Loaded>
    </div>
  );
}

function Body({ h }: { h: SyncHealth }) {
  const { t } = useText();
  const f = useFormats();
  const figures: [MessageKey, number][] = [
    ['syh.rejected', h.rejected], ['syh.conflicts', h.conflicts], ['syh.inReview', h.inReview], ['syh.behind', h.phonesBehind], ['syh.notSeen', h.phonesNotSeen],
    ['syh.wipes', h.unconfirmedWipes], ['syh.uploadsOpen', h.openUploads], ['syh.uploadsExpired', h.expiredUploads], ['syh.pushQueued', h.pushQueued], ['syh.pushFailed', h.pushFailed],
    ['syh.tokensEnded', h.pushTokensEnded],
  ];
  return (
    <>
      <p className="erp-small erp-muted">{t('syh.since', { days: f.int(h.staleDays), when: f.when(h.since) })}</p>
      <section className="erp-stack" aria-labelledby="syh-figures">
        <h2 id="syh-figures" className="erp-h3">{t('syh.figures')}</h2>
        <dl className="erp-row erp-wrap">
          {figures.map(([key, n]) => <div key={key}><dt className="erp-small erp-muted">{t(key)}</dt><dd><strong>{f.int(n)}</strong></dd></div>)}
        </dl>
      </section>

      <section className="erp-stack" aria-labelledby="syh-errors">
        <h2 id="syh-errors" className="erp-h3">{t('syh.errors')}</h2>
        {h.topErrors.length === 0 ? <p className="erp-muted">{t('syh.errors.empty')}</p> : (
          <table className="erp-table erp-table-stack">
            <caption className="erp-visually-hidden">{t('syh.errors')}</caption>
            <thead><tr><th scope="col">{t('syh.errors.col.code')}</th><th scope="col">{t('syh.errors.col.count')}</th></tr></thead>
            <tbody>{h.topErrors.map((e) => <tr key={e.errorCode}><th scope="row"><bdi dir="ltr">{e.errorCode}</bdi></th><td>{f.int(e.count)}</td></tr>)}</tbody>
          </table>
        )}
      </section>

      <section className="erp-stack" aria-labelledby="syh-devices">
        <h2 id="syh-devices" className="erp-h3">{t('syh.devices')}</h2>
        {!h.deviceDetails ? <EmptyState title={t('syh.devices')}>{t('syh.devices.noAccess')}</EmptyState>
          : h.devices.length === 0 ? <EmptyState title={t('syh.devices')}>{t('syh.devices.empty')}</EmptyState> : (
          <table className="erp-table erp-table-stack">
            <caption className="erp-visually-hidden">{t('syh.devices')}</caption>
            <thead><tr>
              <th scope="col">{t('syh.col.person')}</th><th scope="col">{t('syh.col.problem')}</th><th scope="col">{t('syh.col.version')}</th>
              <th scope="col">{t('syh.col.seen')}</th><th scope="col">{t('syh.col.sync')}</th><th scope="col">{t('syh.col.rejected')}</th><th scope="col">{t('syh.col.clock')}</th>
            </tr></thead>
            <tbody>
              {h.devices.map((d) => (
                <tr key={d.deviceId}>
                  <th scope="row"><Link href={`/admin/users/${d.userId}`}>{d.userName ?? t('syh.unknownPerson')}</Link></th>
                  <td><StatusChip status={PROBLEM[d.problem] ?? 'draft'} label={t(`syh.problem.${d.problem}` as MessageKey)} /></td>
                  <td><bdi dir="ltr">{d.appVersion}</bdi></td>
                  <td>{f.when(d.lastSeenAt)}</td>
                  <td>{d.lastSyncAt ? f.when(d.lastSyncAt) : t('ops.never')}</td>
                  <td>{f.int(d.rejected + d.conflicts)}</td>
                  <td>{d.clockSkewSeconds === null ? t('syh.clock.none') : t('syh.clock.seconds', { n: f.int(d.clockSkewSeconds) })}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </section>
    </>
  );
}
