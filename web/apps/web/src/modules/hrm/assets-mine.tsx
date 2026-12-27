// "Company things I have" (slice S1.89 part b; FR-HRM-AST-01, -06) at `/me/assets`, where the notice of an issued item leads: the person confirms that they received it and may ask to give it back, once. HR takes
// it back. The words are the phone's (S1.71c). The serial number and the value are never in the answer.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, PageHeader, Skeleton, TextAreaField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { assetsApi, type MyAsset } from '../../api/assets';
import { useShell } from '../../shell/context';
import { ASSETS_KEY, AssetDialog, AssetProblem, AssetStatus, useAssetFormat, useAssetRefusal } from './assets-parts';

export default function MyAssetsScreen() {
  const { t } = useText();
  const f = useAssetFormat();
  const refusal = useAssetRefusal();
  const toast = useToast();
  const client = useQueryClient();
  const { writable } = useShell();
  const [asking, setAsking] = useState<MyAsset | null>(null);
  useDocumentTitle(t('ast.mine'));
  const list = useQuery({ queryKey: [...ASSETS_KEY, 'mine'], queryFn: ({ signal }) => assetsApi.mine(signal), retry: false });
  const confirm = useMutation({
    mutationFn: (a: MyAsset) => assetsApi.confirm(a.id),
    onSuccess: () => { toast.success(t('ast.mine.confirmed')); },
    onError: (e) => { toast.error(refusal(e, true)); },
    onSettled: () => client.invalidateQueries({ queryKey: ASSETS_KEY }),
  });
  return (
    <div className="erp-page">
      <PageHeader title={t('ast.mine')} description={t('ast.mine.description')} />
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <AssetProblem error={list.error} retry={() => { void list.refetch(); }} />}
      {list.data?.length === 0 && <EmptyState title={t('ast.mine.none')} />}
      {list.data && list.data.length > 0 && (
        <ul className="erp-case-list" aria-label={t('ast.mine')}>
          {list.data.map((a) => {
            const kind = f.name(a.typeName, a.typeCode);
            const mine = a.status === 'issued';
            return (
              <li key={a.id} className="erp-card erp-case-card">
                <div className="erp-row"><strong>{kind}</strong><bdi>{a.tag}</bdi><AssetStatus status={a.status} group="mine" /></div>
                <p>{t('ast.mine.given', { day: f.day(a.issuedOn) })}{mine && a.expectedReturnOn && <> · {t('ast.mine.due', { day: f.day(a.expectedReturnOn) })}</>}{a.returnedOn && <> · {t('ast.mine.returned.on', { day: f.day(a.returnedOn) })}</>}</p>
                {a.acknowledgedAt && <p className="erp-muted">{t('ast.mine.acknowledged', { day: f.on(a.acknowledgedAt) })}</p>}
                {mine && a.returnRequestedAt && <p>{t('ast.mine.asked', { day: f.on(a.returnRequestedAt) })}</p>}
                {mine && (!a.acknowledgedAt || !a.returnRequestedAt) && (
                  <div className="erp-row">
                    {!a.acknowledgedAt && <Button variant="primary" isDisabled={!writable} isPending={confirm.isPending && confirm.variables.id === a.id} aria-label={`${t('ast.mine.confirm')}: ${kind} ${a.tag ?? ''}`} onPress={() => confirm.mutate(a)}>{t('ast.mine.confirm')}</Button>}
                    {!a.returnRequestedAt && <Button variant="secondary" isDisabled={!writable} aria-label={`${t('ast.mine.give')}: ${kind} ${a.tag ?? ''}`} onPress={() => setAsking(a)}>{t('ast.mine.give')}</Button>}
                  </div>)}
              </li>);
          })}
        </ul>)}
      {asking && <AskReturn asset={asking} onClose={() => setAsking(null)} />}
    </div>
  );
}

function AskReturn({ asset, onClose }: { asset: MyAsset; onClose: () => void }) {
  const { t } = useText();
  const [note, setNote] = useState('');
  return (
    <AssetDialog title={t('ast.mine.give')} action={t('ast.mine.tell')} done={t('ast.mine.told')} onClose={onClose} send={() => assetsApi.askReturn(asset.id, note.trim())}>
      <p>{t('ast.mine.give.body')}</p>
      <TextAreaField label={t('ast.note.optional')} maxLength={500} value={note} onChange={setNote} />
    </AssetDialog>
  );
}
