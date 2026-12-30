// The security overview (slice S1.98; FR-ADM-SEC-01): figures the server counts, each with what it means and, for people who may open it, the way to the list behind it, and the latest security events.
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, EmptyState, Link, PageHeader, StatusChip, type Status } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { securityApi, type SecurityOverview } from '../../api/security';
import { useShell } from '../../shell/context';
import { Loaded, useFormats } from './ops-parts';
import './security-messages';

const LICENCE = ['active', 'warning', 'grace', 'read_only', 'locked'];
const SEVERITY: Record<string, Status> = { info: 'active', warning: 'pending', critical: 'blocked' };

export default function SecurityScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('sec.title'));
  const allowed = can('iam.security_dashboard.read');
  const query = useQuery({ queryKey: ['iam', 'security-overview'], queryFn: ({ signal }) => securityApi.overview(signal), refetchOnMount: 'always', enabled: allowed });
  return (
    <div className="erp-page">
      <PageHeader title={t('sec.title')} description={t('sec.description')} />
      {!allowed ? <Banner tone="danger">{t('ops.denied')}</Banner> : <Loaded query={query} denied={t('sec.allCompanies')}>{(o) => <Overview o={o} />}</Loaded>}
    </div>
  );
}

function Overview({ o }: { o: SecurityOverview }) {
  const { t } = useText();
  const { can } = useShell();
  const f = useFormats();
  const n = f.int;
  const tiles: { id: string; value: string; body: string; href: string; open: 'users' | 'audit' | 'apiClients' | 'accessReports' | 'licence'; may: boolean; alarm?: boolean }[] = [
    { id: 'failed', value: n(o.failedSignIns.lastDay), body: t('sec.failed.body', { week: n(o.failedSignIns.lastWeek) }), href: '/admin/audit?tab=events', open: 'audit', may: can('aud.security_events.view') },
    { id: 'locked', value: n(o.lockedAccounts), body: t('sec.locked.body'), href: '/admin/users', open: 'users', may: can('iam.users.read') },
    { id: 'mfa', value: `${n(o.mfa.withMfa)} / ${n(o.mfa.activeUsers)}`, body: t('sec.mfa.body'), href: '/admin/users', open: 'users', may: can('iam.users.read') },
    { id: 'privileged', value: n(o.mfa.privilegedWithoutMfa), body: t('sec.privileged.body', { all: n(o.mfa.privilegedUsers) }), href: '/admin/users', open: 'users', may: can('iam.users.read'), alarm: o.mfa.privilegedWithoutMfa > 0 },
    { id: 'asked', value: n(o.mfa.requiredWithout), body: t('sec.asked.body', { all: n(o.mfa.required) }), href: '/admin/users', open: 'users', may: can('iam.users.read'), alarm: o.mfa.requiredWithout > 0 },
    { id: 'keys', value: n(o.apiKeysNearExpiry), body: t('sec.keys.body', { days: o.apiKeyNoticeDays }), href: '/admin/api-clients', open: 'apiClients', may: can('iam.api_clients.read') },
    { id: 'stale', value: n(o.staleAccounts), body: t('sec.stale.body', { days: o.staleDays }), href: '/admin/access-reports', open: 'accessReports', may: can('iam.roles.read') },
    { id: 'licence', value: LICENCE.includes(o.licence.state) ? t(`lic.state.${o.licence.state}` as MessageKey) : o.licence.state, body: o.licence.expiresOn ? t('sec.licence.until', { date: f.day(o.licence.expiresOn) }) : t('sec.licence.noEnd'), href: '/settings/licence', open: 'licence', may: can('cfg.licence.read') },
  ];
  return (
    <div className="erp-stack">
      <p className="erp-small erp-muted">{t('sec.at', { when: f.when(o.at) })}</p>
      <ul className="erp-tiles" aria-label={t('sec.figures')}>
        {tiles.map((x) => (
          <li key={x.id} className="erp-tile">
            <h2>{t(`sec.${x.id}` as MessageKey)}</h2>
            <span className="erp-tile-value"><bdi>{x.value}</bdi></span>
            {x.alarm && <StatusChip status="pending" label={t('sec.attention')} />}
            <p>{x.body}</p>
            {x.may && <Link href={x.href}>{t(`nav.${x.open}`)}</Link>}
          </li>
        ))}
      </ul>
      {o.recentEvents && (
        <section className="erp-stack" aria-labelledby="sec-events">
          <h2 id="sec-events" className="erp-h3">{t('sec.events')}</h2>
          {o.recentEvents.length === 0 ? <EmptyState title={t('sec.events.none')} /> : (
            <table className="erp-table erp-table-stack" aria-labelledby="sec-events">
              <thead><tr><th scope="col">{t('sec.col.when')}</th><th scope="col">{t('sec.col.event')}</th><th scope="col">{t('sec.col.severity')}</th><th scope="col">{t('sec.col.about')}</th></tr></thead>
              <tbody>
                {o.recentEvents.map((e) => (
                  <tr key={e.id}>
                    <th scope="row">{f.when(e.at)}</th>
                    <td><bdi className="erp-code">{e.type}</bdi></td>
                    <td><StatusChip status={SEVERITY[e.severity] ?? 'active'} label={e.severity in SEVERITY ? t(`sec.severity.${e.severity}` as MessageKey) : e.severity} /></td>
                    <td><bdi>{e.subject ?? '–'}</bdi></td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
          {can('aud.security_events.view') && <div><Link href="/admin/audit?tab=events">{t('sec.events.all')}</Link></div>}
        </section>
      )}
    </div>
  );
}
