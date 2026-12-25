// The preview of a staged pack release for return and register templates (slice S1.46a Build item 3, CR-102; FR-HRM-CPL-04, GHR-08, POL-06): before anyone upgrades a pack, which templates would be
// added, updated, kept as the customer changed them, or switched off. Nothing is written by looking. The customer's own change of a template is always kept on an upgrade; "take the pack value" is the
// pack manager's.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Button, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { complianceApi } from '../../api/compliance';
import { EFFECT_TONE, impactOrder, templateSummary } from './compliance-model';
import { useRefusal } from './compliance-common';

export default function PacksTab() {
  const { t } = useText();
  const refusal = useRefusal();
  const { numbers } = useLocaleSettings();
  const [pack, setPack] = useState('');
  const packs = useQuery({ queryKey: ['hrm', 'compliance', 'packs'], queryFn: ({ signal }) => complianceApi.packs(signal) });
  const impact = useQuery({ queryKey: ['hrm', 'compliance', 'impact', pack], queryFn: ({ signal }) => complianceApi.impact(pack, signal), enabled: pack !== '' });
  const installed = packs.data?.installed ?? [];
  const summary = (value: Record<string, unknown> | null) => {
    const s = templateSummary(value);
    return value === null ? '' : t('cpl.pack.summary', { columns: s.columns === null ? '–' : formatInteger(s.columns, numbers), file: s.fileType ?? '–' });
  };
  return (
    <div className="erp-stack">
      <p>{t('cpl.pack.intro')}</p>
      {packs.isPending && <Skeleton lines={2} />}
      {packs.isError && <ErrorPanel title={t('cpl.loadError')} message={refusal(packs.error)} />}
      {packs.data && installed.length === 0 && <EmptyState title={t('cpl.pack.none')}>{t('cpl.pack.none.body')}</EmptyState>}
      {installed.length > 0 && <SelectField label={t('cpl.pack.choose')} options={[{ id: '', label: t('cpl.run.choose') }, ...installed.map((p) => ({ id: p.packId, label: `${p.packId} · ${p.version}` }))]} value={pack} onChange={setPack} />}
      {pack !== '' && impact.isPending && <Skeleton lines={4} />}
      {impact.isError && <ErrorPanel title={t('cpl.loadError')} message={refusal(impact.error)} action={<Button variant="primary" onPress={() => { void impact.refetch(); }}>{t('cpl.retry')}</Button>} />}
      {impact.data && (<>
        <p role="status">{t('cpl.pack.versions', { from: impact.data.fromVersion ?? '–', to: impact.data.toVersion })}</p>
        {(impact.data.unvalidated ?? 0) > 0 && <p>{t('cpl.pack.unvalidated', { count: impact.data.unvalidated ?? 0 })}{impact.data.needsSecondApprover ? ` ${t('cpl.pack.secondApprover')}` : ''}</p>}
        <ul className="erp-cpl-chips" aria-label={t('cpl.pack.counts')}>
          {Object.entries(impact.data.counts).map(([effect, n]) => <li key={effect}><StatusChip status={EFFECT_TONE[effect] ?? 'inactive'} label={`${t(`cpl.effect.${effect}` as MessageKey)}: ${formatInteger(n, numbers)}`} /></li>)}
        </ul>
        {impact.data.items.length === 0 ? <EmptyState title={t('cpl.pack.noTemplates')} /> : (
          <ScrollRegion label={t('cpl.pack.region')}>
            <table className="erp-table erp-cpl-table">
              <caption className="erp-visually-hidden">{t('cpl.pack.region')}</caption>
              <thead><tr>
                <th scope="col">{t('cpl.obl.col.code')}</th><th scope="col">{t('cpl.pack.col.company')}</th><th scope="col">{t('cpl.pack.col.effect')}</th>
                <th scope="col">{t('cpl.pack.col.customer')}</th><th scope="col">{t('cpl.pack.col.pack')}</th>
              </tr></thead>
              <tbody>{impactOrder(impact.data.items).map((i) => (
                <tr key={`${i.key}@${i.companyId ?? ''}`}>
                  <td><bdi>{i.key}</bdi></td>
                  <td><bdi>{i.companyCode ?? ''}</bdi></td>
                  <td><StatusChip status={EFFECT_TONE[i.effect] ?? 'inactive'} label={t(`cpl.effect.${i.effect}` as MessageKey)} /></td>
                  <td>{summary(i.customerValue)}</td>
                  <td>{summary(i.packValue)}</td>
                </tr>))}
              </tbody>
            </table>
          </ScrollRegion>)}
        {impact.data.truncated && <p>{t('cpl.pack.truncated')}</p>}
      </>)}
    </div>
  );
}
