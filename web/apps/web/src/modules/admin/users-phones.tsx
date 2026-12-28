// The Phones tab of the user record (slice S1.61a; FR-KRN-SYN-01, FR-HRM-MOB-24, MOB-25, MOB-28, MSEC-04): the phones the person registered for the mobile app,
// their trust state, the risk signals the app reported (flagged for review), the erase command and its confirmation, and the administrator's decisions
// trust, block and revoke, each with a reason and a statement of its effect. The server checks everything again (permission, data scope, nobody trusts their
// own phone, a second administrator when the customer asks for one). Lazily loaded with its texts; shown only with the mobile licence.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, Skeleton, useToast } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { decisionsFor, phones as phoneApi, type DeviceDecision, type DeviceLine } from '../../api/phones';
import { useShell } from '../../shell/context';
import { ReasonDialog } from './users-parts';
import './phones-messages';

export const phonesKey = (userId: string) => ['iam', 'user', userId, 'phones'] as const;

export function UserPhones({ userId, userName, canManage }: { userId: string; userName: string; canManage: boolean }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const { capabilities, me, writable } = useShell();
  const may = canManage && capabilities.state !== 'locked' && !me.support; // a phone can be blocked or revoked while the licence is read-only too; trusted, only when it is not
  const toast = useToast();
  const queryClient = useQueryClient();
  const phones = useQuery({ queryKey: phonesKey(userId), queryFn: () => phoneApi.ofUser(userId), refetchOnMount: 'always' });
  const [target, setTarget] = useState<{ device: DeviceLine; decision: DeviceDecision } | null>(null);
  const when = (iso: string) => formatDateTime(iso, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
  const decide = useMutation({ mutationFn: ({ device, decision, reason }: { device: string; decision: DeviceDecision; reason: string }) => phoneApi.decide(device, decision, reason) });

  if (phones.isPending) return <Skeleton lines={3} />;
  if (phones.isError) {
    return <ErrorPanel message={t('phones.loadError')} action={<Button variant="primary" onPress={() => { void phones.refetch(); }}>{t('common.retry')}</Button>} />;
  }

  const items = phones.data.items;
  return (
    <section aria-label={t('phones.title')} className="erp-stack">
      <h2 className="erp-h3">{t('phones.title')}</h2>
      {items.length === 0 ? <EmptyState title={t('phones.empty')}>{t('phones.empty.body')}</EmptyState> : (
        <ul className="erp-stack" aria-label={t('phones.title')}>
          {items.map((d) => (
            <li key={d.id} className="erp-stack" data-testid={`phone-${d.id}`}>
              <div className="erp-row erp-wrap">
                <strong><bdi>{d.label ?? d.model ?? t('phones.unnamed')}</bdi></strong>
                <span>{t(`phones.state.${d.trustState}` as MessageKey)}</span>
              </div>
              <span className="erp-muted">{t('phones.line', { platform: d.platform, version: d.appVersion, registered: when(d.registeredAt), seen: when(d.lastSeenAt) })}</span>
              {d.riskFlaggedAt && d.riskSignals.length > 0 && (
                <Banner tone="warning">{t('phones.flagged', { signals: d.riskSignals.map((s) => t(`phones.signal.${s}` as MessageKey)).join(', ') })}</Banner>
              )}
              {d.wipeRequestedAt && !d.wipeConfirmedAt && <span>{t('phones.wipe.pending', { when: when(d.wipeRequestedAt) })}</span>}
              {d.wipeConfirmedAt && <span className="erp-muted">{t('phones.wipe.done', { when: when(d.wipeConfirmedAt) })}</span>}
              {d.pendingTrustRequestId && <span>{t('phones.waiting')}</span>}
              {may && (
                <div className="erp-row erp-wrap" role="group" aria-label={t('phones.title')}>
                  {decisionsFor(d.trustState).filter((x) => x !== 'trust' || (writable && !d.pendingTrustRequestId)).map((x) => (
                    <Button key={x} variant={x === 'revoke' ? 'secondary' : 'quiet'} onPress={() => setTarget({ device: d, decision: x })}>{t(`phones.${x}` as MessageKey)}</Button>
                  ))}
                </div>
              )}
            </li>
          ))}
        </ul>
      )}
      {target && (
        <ReasonDialog isOpen danger={target.decision !== 'trust'} title={t(`phones.${target.decision}.title` as MessageKey)} confirmLabel={t(`phones.${target.decision}.confirm` as MessageKey)}
          effect={t(`phones.${target.decision}.effect` as MessageKey, { name: userName })} onClose={() => setTarget(null)}
          onConfirm={async (reason) => {
            const answer = await decide.mutateAsync({ device: target.device.id, decision: target.decision, reason });
            toast.success(t(answer?.outcome === 'pending' ? 'phones.trust.pending' : (`phones.${target.decision}.done` as MessageKey)));
            void queryClient.invalidateQueries({ queryKey: phonesKey(userId) });
          }} />
      )}
    </section>
  );
}
