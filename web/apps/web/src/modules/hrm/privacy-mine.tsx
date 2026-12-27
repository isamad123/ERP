// "My data" (slice S1.89 part b; FR-HRM-EMP-19, FR-ADM-SEC-06) at `/me/data`: a person asks for a copy of what the company keeps about them, sees how far the request is, and downloads the copy while it is there.
// The full data file opens for the person only, nobody in HR.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, PageHeader, SelectField, Skeleton, TextAreaField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { privacyApi, type OwnRequest } from '../../api/privacy';
import { useShell } from '../../shell/context';
import { CONFIDENTIAL, PRIVACY_KEY, PrivacyProblem, RequestChip, save, usePrivacyFormat, usePrivacyRefusal, useReadAgain } from './privacy-parts';

const onItsWay = (items: OwnRequest[]) => items.some((r) => r.status === 'submitted' || r.status === 'approved');

export default function MyDataScreen() {
  const { t } = useText();
  const f = usePrivacyFormat();
  const toast = useToast();
  const refusal = usePrivacyRefusal();
  const { writable } = useShell();
  const [asking, setAsking] = useState(false);
  useDocumentTitle(t('prv.mine'));
  const list = useQuery({ queryKey: [...PRIVACY_KEY, 'mine'], queryFn: ({ signal }) => privacyApi.mine(signal), ...CONFIDENTIAL });
  const file = useMutation({ mutationFn: (x: OwnRequest['files'][number]) => privacyApi.file(x.id), gcTime: 0, onSuccess: (b, x) => save(b, x.kind === 'data' ? 'my-data.json' : 'my-data.pdf'), onError: (e) => toast.error(refusal(e)) });
  const items = list.data?.items ?? [];
  const open = onItsWay(items);
  return (
    <div className="erp-page">
      <PageHeader title={t('prv.mine')} description={t('prv.mine.description')}
        actions={list.isSuccess && !open ? <Button variant="primary" isDisabled={!writable} onPress={() => setAsking(true)}>{t('prv.mine.ask')}</Button> : undefined} />
      {list.isPending && <Skeleton lines={3} />}
      {list.isError && <PrivacyProblem error={list.error} retry={() => { void list.refetch(); }} />}
      {list.isSuccess && items.length === 0 && <EmptyState title={t('prv.mine.none')} />}
      {items.length > 0 && (
        <ul className="erp-case-list" aria-label={t('prv.mine')}>
          {items.map((r) => (
            <li key={r.id} className="erp-card erp-case-card">
              <div className="erp-row"><strong><bdi>{r.requestNo}</bdi></strong><RequestChip status={r.status} /><span className="erp-muted">{f.day(r.receivedOn)}</span></div>
              {r.files.length > 0 && (<>
                <p>{t('prv.mine.until', { day: f.day(r.expiresOn) })}</p>
                <div className="erp-row">{r.files.map((x) => <Button key={x.id} isPending={file.isPending && file.variables.id === x.id} aria-label={`${t(`prv.mine.${x.kind}`)} ${r.requestNo}`} onPress={() => file.mutate(x)}>{t(`prv.mine.${x.kind}`)}</Button>)}</div></>)}
              {(r.status === 'submitted' || r.status === 'approved') && <p>{t('prv.mine.waiting')}</p>}
              {r.status === 'expired' && <p>{t('prv.copy.gone')}</p>}
            </li>))}
        </ul>)}
      {asking && !open && <AskMine onClose={() => setAsking(false)} />}
    </div>
  );
}

function AskMine({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const f = usePrivacyFormat();
  const toast = useToast();
  const client = useQueryClient();
  const refusal = usePrivacyRefusal();
  const readAgain = useReadAgain();
  const [reason, setReason] = useState('');
  const [language, setLanguage] = useState<string>(f.lang);
  const send = useMutation({
    mutationFn: () => privacyApi.askMine(reason.trim(), language),
    onSuccess: async () => { toast.success(t('prv.sent')); onClose(); await client.invalidateQueries({ queryKey: PRIVACY_KEY }); },
    onError: (e) => readAgain<{ items: OwnRequest[] }>(e, ['mine'], (now) => onItsWay(now.items)),
  });
  return (
    <Dialog title={t('prv.mine.ask')} isOpen onOpenChange={(o) => { if (!o && !send.isPending) onClose(); }} actions={(close) => (<>
      <Button onPress={close}>{t('common.cancel')}</Button>
      <Button variant="primary" isPending={send.isPending} isDisabled={!reason.trim()} onPress={() => send.mutate()}>{t('prv.access.send')}</Button></>)}>
      <div className="erp-stack">
        {send.isError && <Banner tone="danger">{refusal(send.error, true)}</Banner>}
        <p>{t('prv.mine.ask.body')}</p>
        <TextAreaField label={t('prv.reason')} isRequired maxLength={1000} value={reason} onChange={setReason} />
        <SelectField label={t('prv.language')} value={language} onChange={setLanguage} options={[{ id: 'en', label: t('prv.language.en') }, { id: 'ur', label: t('prv.language.ur') }]} />
      </div>
    </Dialog>
  );
}
