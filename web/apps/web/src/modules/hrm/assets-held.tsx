// The company things one employee holds and gave back, on the employee's page (slice S1.99; FR-HRM-AST-01, -02). Giving out and taking back stay on the asset's own page, one click away.
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, EmptyState, Link, ScrollRegion, Skeleton } from '@erp/ui';
import { useText } from '@erp/i18n';
import { lost } from '../../api/client';
import { assetsApi } from '../../api/assets';
import { Attention } from './assets';
import { ASSETS_KEY, ASSETS_PATH, AssetProblem, AssetStatus, CONFIDENTIAL, useAssetFormat } from './assets-parts';

export default function HeldAssets({ employmentId }: { employmentId: string }) {
  const { t } = useText();
  const f = useAssetFormat();
  const list = useQuery({ queryKey: [...ASSETS_KEY, 'held', employmentId], queryFn: ({ signal }) => assetsApi.heldBy(employmentId, signal), ...CONFIDENTIAL });
  if (list.isPending) return <Skeleton lines={3} />;
  if (lost(list)) return <AssetProblem error={list.error} retry={() => { void list.refetch(); }} />;
  const rows = [...(list.data ?? [])].sort((a, b) => Number(b.status === 'issued') - Number(a.status === 'issued'));
  const out = rows.filter((r) => r.status === 'issued').length;
  return (
    <section className="erp-stack" aria-label={t('ast.held')}>
      {list.isError && <Banner tone="warning" action={<Button onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>}>{t('ast.held.stale')}</Banner>}
      {rows.length === 0 ? <EmptyState title={t('ast.held.none')} /> : (<>
        <p>{t('ast.held.count', { count: out })}</p>
        <ScrollRegion label={t('ast.held')}>
          <table className="erp-table erp-table-stack" aria-label={t('ast.held')}>
            <thead><tr><th scope="col">{t('ast.tag')}</th><th scope="col">{t('ast.type')}</th><th scope="col">{t('ast.held.given')}</th><th scope="col">{t('ast.held.back')}</th><th scope="col">{t('ast.status')}</th></tr></thead>
            <tbody>{rows.map((r) => (
              <tr key={r.id}>
                <th scope="row"><Link href={`${ASSETS_PATH}/${r.assetId}`}><bdi>{r.tag}</bdi></Link></th><td>{f.name(r.typeName, r.typeCode)}</td><td>{f.day(r.issuedOn)}</td><td>{f.day(r.returnedOn)}</td>
                <td><span className="erp-row erp-wrap"><AssetStatus status={r.status} group="held" />{r.status === 'issued' && <Attention h={r} asks={false} />}</span></td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      </>)}
    </section>
  );
}
