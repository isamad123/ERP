// Settling one conflict of a pack (S1.74d3; FR-ADM-PKG-02, R-1517): keep the customer's value, take the pack's, or choose field by field. Each field shows its two values with
// the choice under them, so nothing lies outside the drawer; only fields of the pack's value are offered (the server's own marks of an object are not a choice), and nothing is invented.
import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, RadioGroupField, TextAreaField, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { describeField, packsApi, type PackItem, type Resolution } from '../../api/packs';
import { useProblemText } from './ops-parts';

export function ResolveDialog({ item, onClose }: { item: PackItem; onClose: () => void }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const toast = useToast();
  const client = useQueryClient();
  const problemText = useProblemText();
  const own = item.customerValue ?? {};
  const pack = item.conflictValue ?? item.packValue ?? {};
  const differing = Object.keys(pack).filter((k) => JSON.stringify(own[k]) !== JSON.stringify(pack[k]));
  const [resolution, setResolution] = useState<Resolution>('keep');
  const [fields, setFields] = useState<Record<string, 'tenant' | 'pack'>>({});
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  const language = (code: string) => t(`packs.lang.${code}` as MessageKey);
  const mergeable = item.customerValue !== null && differing.length > 1;
  const save = async () => {
    if (resolution === 'merge' && differing.some((k) => !fields[k])) { setFailure(t('packs.resolve.choose')); return; }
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
        <RadioGroupField label={t('packs.resolve.how')} value={resolution} onChange={(v) => setResolution(v as Resolution)}
          options={[{ id: 'keep', label: t('packs.resolve.keep') }, { id: 'take_pack', label: t('packs.resolve.take') }, ...(mergeable ? [{ id: 'merge', label: t('packs.resolve.merge') }] : [])]} />
        <section className="erp-stack" aria-label={t('packs.resolve.values')}>
          {differing.map((k) => {
            const [mine, theirs] = describeField(own[k], pack[k], locale, language);
            return (
              <div key={k} className="erp-card erp-config-card">
                <h3 className="erp-h3"><bdi className="erp-code">{k}</bdi></h3>
                <dl className="erp-num-facts"><div><dt>{t('packs.items.col.customer')}</dt><dd><bdi>{mine}</bdi></dd></div><div><dt>{t('packs.items.col.newer')}</dt><dd><bdi>{theirs}</bdi></dd></div></dl>
                {resolution === 'merge' && (
                  <RadioGroupField label={t('packs.resolve.use.aria', { field: k })} value={fields[k] ?? ''} onChange={(v) => setFields({ ...fields, [k]: v === 'pack' ? 'pack' : 'tenant' })}
                    options={[{ id: 'tenant', label: t('packs.resolve.mine') }, { id: 'pack', label: t('packs.resolve.packs') }]} />
                )}
              </div>
            );
          })}
        </section>
        <TextAreaField label={t('packs.reason.label')} value={reason} onChange={setReason} maxLength={500} />
      </div>
    </Dialog>
  );
}
