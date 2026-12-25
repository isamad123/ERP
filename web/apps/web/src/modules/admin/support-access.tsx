// Vendor support access (slice S1.63b Build item 10; FR-ADM-SEC-09, FR-KRN-TEN-12, FR-XM-32): the vendor's requests and grants, and the administrator's approve,
// reject and revoke, each confirmed with its effect. Access is read only and time-boxed; it never shows salary or restricted fields. The server decides everything
// again (permission, the vendor's signed request, nobody approving a request made under their own address); the screen shows its answers.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, Link, PageHeader, Skeleton, StatusChip, useToast, type Status } from '@erp/ui';
import { useDocumentTitle } from '@erp/engine';
import { formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { decisionsFor, supportAccess, type SupportDecision, type SupportGrantView } from '../../api/support-access';
import { useShell } from '../../shell/context';
import { ReasonDialog } from './users-parts';
import './users.css';
import './support-access-messages';

const KEY = ['iam', 'support-grants'] as const;
const CHIP: Record<SupportGrantView['status'], Status> = {
  requested: 'pending', approved: 'active', rejected: 'rejected', revoked: 'blocked', expired: 'inactive', withdrawn: 'inactive',
};
/** Areas with a text of their own (the configuration area and the HR module); another module's area shows its code. */
const KNOWN_AREAS = new Set(['configuration', 'hrm']);

export default function SupportAccessScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const toast = useToast();
  const queryClient = useQueryClient();
  useDocumentTitle(t('sa.title'));
  const [target, setTarget] = useState<{ grant: SupportGrantView; decision: SupportDecision } | null>(null);
  const list = useQuery({ queryKey: KEY, queryFn: ({ signal }) => supportAccess.list(signal), refetchOnMount: 'always' });
  const problem = list.error instanceof ApiProblem ? list.error : null;
  const rows = list.data ?? [];
  // A revoke is offered whatever the licence state: the customer can always end the vendor's access (the server allows it in read-only).
  const canDecide = can('iam.support_grants.decide');
  const lang = locale === 'ur' ? 'ur' : 'en';
  const when = (value: string | null, none: string) => (value ? formatDateTime(value, lang, timeZone, numbers) : none);
  const areaText = (area: string) => (KNOWN_AREAS.has(area) ? t(`sa.area.${area}` as MessageKey) : area);
  const length = (minutes: number) => (minutes % 60 === 0 ? t('sa.hours', { hours: minutes / 60 }) : t('sa.minutes', { minutes }));
  return (
    <div className="erp-page">
      <PageHeader title={t('sa.title')} description={t('sa.description')} />
      {list.isPending ? <Skeleton lines={5} /> : list.isError && rows.length === 0 ? (
        <ErrorPanel message={problem?.status === 403 ? t('sa.denied') : t('sa.loadError')} reference={problem?.reference ?? null}
          action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>} />
      ) : rows.length === 0 ? (
        <EmptyState title={t('sa.empty')}>{t('sa.empty.body')}</EmptyState>
      ) : (
        <table className="erp-table erp-table-stack">
          <caption className="erp-visually-hidden">{t('sa.title')}</caption>
          <thead><tr>
            <th scope="col">{t('sa.col.vendor')}</th><th scope="col">{t('sa.col.areas')}</th><th scope="col">{t('sa.col.reason')}</th><th scope="col">{t('sa.col.length')}</th>
            <th scope="col">{t('sa.col.requested')}</th><th scope="col">{t('sa.col.status')}</th><th scope="col">{t('sa.col.until')}</th><th scope="col">{t('sa.col.used')}</th>
            <th scope="col">{t('sa.col.actions')}</th>
          </tr></thead>
          <tbody>
            {rows.map((g) => {
              const decisions = decisionsFor(g.status).filter((d) => d !== 'approve' || g.instructionVerified).filter((d) => d === 'revoke' || writable);
              return (
                <tr key={g.id}>
                  <th scope="row"><bdi>{g.vendorName}</bdi></th>
                  <td><div className="erp-stack">{g.areas.map((a) => <span key={a}>{areaText(a)}</span>)}</div></td>
                  <td><bdi>{g.reason}</bdi></td>
                  <td>{length(g.durationMinutes)}</td>
                  <td>{when(g.requestedAt, t('sa.none'))}</td>
                  <td>
                    <StatusChip status={CHIP[g.status]} label={t(`sa.status.${g.status}` as MessageKey)} />
                    {g.status === 'requested' && !g.instructionVerified && <Banner tone="warning">{t('sa.unverified')}</Banner>}
                  </td>
                  <td>{g.status === 'approved' || g.status === 'expired' || g.status === 'revoked' ? when(g.revokedAt ?? g.expiresAt, t('sa.none')) : t('sa.none')}</td>
                  <td>{when(g.lastUsedAt, t('sa.never'))}</td>
                  <td>
                    <span className="erp-row erp-wrap">
                      {canDecide && decisions.map((d) => (
                        <Button key={d} variant={d === 'approve' ? 'primary' : 'quiet'} aria-label={t(`sa.${d}.for` as MessageKey, { name: g.vendorName })}
                          onPress={() => setTarget({ grant: g, decision: d })}>{t(`sa.${d}` as MessageKey)}</Button>
                      ))}
                      {can('aud.changes.view') && <Link href={`/admin/audit?entityType=iam.support_grant&entityId=${g.grantRef}`}>{t('sa.history')}</Link>}
                    </span>
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      )}
      {target && (
        <ReasonDialog isOpen reasonOptional danger={target.decision !== 'approve'} title={t(`sa.${target.decision}.title` as MessageKey)}
          confirmLabel={t(`sa.${target.decision}` as MessageKey)}
          effect={t(`sa.${target.decision}.effect` as MessageKey, { name: target.grant.vendorName, areas: target.grant.areas.map(areaText).join(', '), length: length(target.grant.durationMinutes) })}
          onClose={() => setTarget(null)}
          onConfirm={async (note) => {
            await supportAccess.decide(target.grant.id, target.decision, note);
            toast.success(t(`sa.${target.decision}.done` as MessageKey));
            void queryClient.invalidateQueries({ queryKey: KEY });
          }} />
      )}
    </div>
  );
}
