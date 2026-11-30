// The policies that reach the signed-in employee (slice S1.24c; FR-HRM-DOC-06, ruling Q9): each published policy with its PDF and the button "I have read and accept" (recorded with the time, no signature).
// A new version asks again. This section is part of "Letters and policies to acknowledge" (my-letters.tsx).
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, Skeleton, StatusChip, useToast } from '@erp/ui';
import { formatDate, formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { publicationsApi, type MyPublication } from '../../api/publications';
import { useShell } from '../../shell/context';
import { openPdf, titleOf, useRefusal } from './publications';
import './publications-messages';

const MINE = ['hrm', 'policy-publications', 'mine'] as const;

export function MyPolicies() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const allowed = can('hrm.policy_acknowledgements.create');
  const list = useQuery({ queryKey: MINE, queryFn: ({ signal }) => publicationsApi.mine(signal), enabled: allowed });
  const accept = useMutation({
    mutationFn: (p: MyPublication) => publicationsApi.acknowledge(p.id),
    onSuccess: async () => { toast.success(t('pub.my.accepted')); await queryClient.invalidateQueries({ queryKey: MINE }); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (!allowed) return null;
  const items = list.data ?? [];
  return (
    <section className="erp-stack" aria-label={t('pub.my.heading')}>
      <h2>{t('pub.my.heading')}</h2>
      {list.isPending && <Skeleton />}
      {list.isError && <ErrorPanel title={t('pub.loadError')} message={refusal(list.error)} />}
      {list.data && items.length === 0 && <EmptyState title={t('pub.my.empty')}>{t('pub.my.empty.body')}</EmptyState>}
      {items.map((p) => (
        <section key={p.id} className="erp-card erp-stack" aria-label={titleOf(p.title, lang, p.policyCode ?? '')}>
          <div className="erp-row erp-wrap">
            <strong>{titleOf(p.title, lang, p.policyCode ?? '')}</strong>
            <span><bdi>{t('pub.my.version', { version: formatInteger(p.version, numbers) })}</bdi></span>
            <StatusChip status={!p.requiresAck ? 'inactive' : p.acknowledged ? 'approved' : 'pending'} label={t(!p.requiresAck ? 'pub.my.status.info' : p.acknowledged ? 'pub.my.status.accepted' : 'pub.my.status.pending')} />
          </div>
          {p.acknowledged && p.acknowledgedAt && <span>{t('pub.my.acceptedOn', { date: formatDate(p.acknowledgedAt, lang, timeZone, numbers) })}</span>}
          {p.requiresAck && !p.acknowledged && <Banner tone="info" title={t('pub.my.toAccept')}>{null}</Banner>}
          <div className="erp-row erp-wrap">
            <Button variant="quiet" onPress={() => { void openPdf(publicationsApi.file(p.id)).catch((x: unknown) => toast.error(refusal(x))); }}>{t('pub.my.open')}</Button>
            {p.requiresAck && !p.acknowledged && <Button variant="primary" isDisabled={!writable || accept.isPending} onPress={() => accept.mutate(p)}>{t('pub.my.accept')}</Button>}
          </div>
        </section>))}
    </section>
  );
}
