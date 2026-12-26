// Settling one conflict of a pack (S1.74d3; FR-ADM-PKG-02, R-1517): keep the customer's value, take the pack's, or choose field by field. The two values stand beside each other; nothing is invented.
import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, RadioGroupField, ScrollRegion, TextAreaField, useToast } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { describeValue, packsApi, type PackItem, type Resolution } from '../../api/packs';
import { useProblemText } from './ops-parts';

export function ResolveDialog({ item, onClose }: { item: PackItem; onClose: () => void }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const toast = useToast();
  const client = useQueryClient();
  const problemText = useProblemText();
  const own = item.customerValue ?? {};
  const pack = item.conflictValue ?? item.packValue ?? {};
  const differing = [...new Set([...Object.keys(own), ...Object.keys(pack)])].filter((k) => JSON.stringify(own[k]) !== JSON.stringify(pack[k]));
  const [resolution, setResolution] = useState<Resolution>('keep');
  const [fields, setFields] = useState<Record<string, 'tenant' | 'pack'>>(() => Object.fromEntries(differing.map((k) => [k, 'tenant'])));
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  const shown = (value: typeof own, key: string) => (key in value ? describeValue({ [key]: value[key] ?? null }, locale).slice(key.length + 2) : '–');
  const mergeable = item.customerValue !== null && differing.length > 1;
  const save = async () => {
    setBusy(true);
    setFailure(null);
    try {
      const answer = await packsApi.resolve(item.id, resolution, resolution === 'merge' ? fields : null, reason);
      await client.invalidateQueries({ queryKey: ['cfg', 'packs'] });
      toast.success(t(answer.status === 'pending' ? 'packs.done.pending' : 'packs.resolve.done'));
      onClose();
    } catch (error) { setFailure(problemText(error)); setBusy(false); }
  };
  return (
    <Dialog drawer title={t('packs.resolve.title', { key: item.key })} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => (<><Button variant="secondary" onPress={onClose}>{t('common.cancel')}</Button><Button variant="primary" isPending={busy} onPress={() => { void save(); }}>{t('packs.resolve.confirm')}</Button></>)}>
      <div className="erp-stack">
        {failure && <Banner tone="danger">{failure}</Banner>}
        <ScrollRegion className="erp-table-scroll" label={t('packs.resolve.values')}>
          <table className="erp-table erp-table-stack" aria-label={t('packs.resolve.values')}>
            <thead><tr><th scope="col">{t('packs.resolve.field')}</th><th scope="col">{t('packs.items.col.customer')}</th><th scope="col">{t('packs.items.col.newer')}</th>{resolution === 'merge' && <th scope="col">{t('packs.resolve.use')}</th>}</tr></thead>
            <tbody>
              {differing.map((k) => (
                <tr key={k}>
                  <th scope="row"><bdi className="erp-code">{k}</bdi></th><td><bdi>{shown(own, k)}</bdi></td><td><bdi>{shown(pack, k)}</bdi></td>
                  {resolution === 'merge' && (
                    <td><RadioGroupField label={t('packs.resolve.use.aria', { field: k })} value={fields[k] ?? 'tenant'} onChange={(v) => setFields({ ...fields, [k]: v === 'pack' ? 'pack' : 'tenant' })}
                      options={[{ id: 'tenant', label: t('packs.resolve.mine') }, { id: 'pack', label: t('packs.resolve.packs') }]} /></td>
                  )}
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
        <RadioGroupField label={t('packs.resolve.how')} value={resolution} onChange={(v) => setResolution(v as Resolution)}
          options={[{ id: 'keep', label: t('packs.resolve.keep') }, { id: 'take_pack', label: t('packs.resolve.take') }, ...(mergeable ? [{ id: 'merge', label: t('packs.resolve.merge') }] : [])]} />
        <TextAreaField label={t('packs.reason.label')} value={reason} onChange={setReason} maxLength={500} />
      </div>
    </Dialog>
  );
}
