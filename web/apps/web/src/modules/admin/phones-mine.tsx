// "My phones" (slice S1.99; FR-KRN-SYN-01, FR-HRM-MOB-28, R-3043): the phones registered for the signed-in person, and removing one that was lost, sold or replaced. The page says what removing does and what it cannot do:
// the app erases its data when it next reaches the server, not before.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, PageHeader, Skeleton, StatusChip, useToast, type Status } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem, lost, unclear } from '../../api/client';
import { phones, type DeviceLine, type TrustState } from '../../api/phones';
import { useShell } from '../../shell/context';
import './phones-messages';
import './configure.css';

const KEY = ['iam', 'my-phones'] as const;
const TONE: Record<TrustState, Status> = { pending: 'pending', trusted: 'active', blocked: 'blocked', revoked: 'inactive' };

export default function MyPhonesScreen() {
  const { t, server } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const { capabilities, me } = useShell();
  const [removing, setRemoving] = useState<DeviceLine | null>(null);
  const may = capabilities.state !== 'locked' && !me.support; // a lost phone can be removed while the licence is read-only too
  useDocumentTitle(t('phones.mine'));
  const list = useQuery({ queryKey: KEY, queryFn: phones.mine, gcTime: 0, retry: false, refetchOnMount: 'always' });
  const when = (at: string) => formatDateTime(at, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
  const problem = list.error instanceof ApiProblem ? list.error : null;
  const words = (problem && problem.status !== 0 ? server(problem.key) : null) ?? t('phones.loadError');
  const rows = [...(list.data ?? [])].sort((a, b) => Number(a.trustState === 'revoked') - Number(b.trustState === 'revoked'));
  const again = <Button onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>;
  return (
    <div className="erp-page">
      <PageHeader title={t('phones.mine')} description={t('phones.mine.description')} />
      <div className="erp-stack">
        {list.isPending && <Skeleton lines={4} />}
        {lost(list) ? <ErrorPanel message={words} reference={problem?.reference ?? null} action={again} /> : list.isError && <Banner tone="warning" action={again}>{t('phones.stale')}</Banner>}
        {!lost(list) && list.data && (rows.length === 0 ? <EmptyState title={t('phones.empty')}>{t('phones.mine.empty')}</EmptyState> : (
          <ul className="erp-config-list" aria-label={t('phones.mine')}>
            {rows.map((d) => {
              const name = nameOfPhone(d, t('phones.unnamed'));
              return (
                <li key={d.id} className="erp-card erp-config-card">
                  <div className="erp-row erp-wrap"><strong><bdi>{name}</bdi></strong><StatusChip status={TONE[d.trustState]} label={t(`phones.mine.state.${d.trustState}`)} /></div>
                  <span className="erp-muted">{t('phones.line', { platform: d.platform, version: d.appVersion, registered: when(d.registeredAt), seen: when(d.lastSeenAt) })}</span>
                  {(d.trustState === 'pending' || d.trustState === 'blocked') && <span>{t(`phones.mine.${d.trustState}`)}</span>}
                  {d.trustState === 'revoked' && <span>{d.wipeConfirmedAt ? t('phones.wipe.done', { when: when(d.wipeConfirmedAt) }) : t('phones.mine.notErased')}</span>}
                  {d.trustState !== 'revoked' && <div><Button isDisabled={!may} aria-label={t('phones.mine.remove.of', { name })} onPress={() => setRemoving(d)}>{t('phones.mine.remove')}</Button></div>}
                </li>);
            })}
          </ul>
        ))}
      </div>
      {removing && <Remove phone={list.data?.find((d) => d.id === removing.id) ?? removing} onClose={() => setRemoving(null)} />}
    </div>
  );
}

const nameOfPhone = (d: DeviceLine, unnamed: string) => d.label ?? d.model ?? unnamed;

function Remove({ phone, onClose }: { phone: DeviceLine; onClose: () => void }) {
  const { t, server } = useText();
  const toast = useToast();
  const client = useQueryClient();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const done = phone.trustState === 'revoked'; // the answer was lost, and the list read since shows it is removed
  const name = nameOfPhone(phone, t('phones.unnamed'));
  const run = async () => {
    setBusy(true);
    setError(null);
    try {
      await phones.removeMine(phone.id);
      toast.success(t('phones.mine.removed', { name }));
      onClose();
    } catch (e) {
      setError(unclear(e) ? t('phones.unsure') : server((e as ApiProblem).key) ?? t('phones.mine.error'));
    } finally {
      setBusy(false);
      void client.invalidateQueries({ queryKey: KEY });
    }
  };
  return (
    <Dialog role="alertdialog" title={t('phones.mine.remove.title', { name })} isOpen onOpenChange={(open) => { if (!open && !busy) onClose(); }}
      actions={() => (<><Button variant="secondary" isDisabled={busy} onPress={onClose}>{t(done ? 'common.close' : 'common.cancel')}</Button>{!done && <Button variant="danger" isPending={busy} onPress={() => { void run(); }}>{t('phones.mine.remove')}</Button>}</>)}>
      <div className="erp-stack">
        {done && <Banner tone="success">{t('phones.mine.removed', { name })}</Banner>}
        <ul>{(['signedOut', 'erased', 'until', 'again'] as const).map((x) => <li key={x}>{t(`phones.mine.effect.${x}`)}</li>)}</ul>
        {error && !done && <Banner tone="danger">{error}</Banner>}
      </div>
    </Dialog>
  );
}
