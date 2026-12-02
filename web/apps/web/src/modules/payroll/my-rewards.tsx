// My total rewards (slice S1.44b Build item 7; FR-HRM-CMP-06, GHR-06): the signed-in person's own statement for a year in which they were paid. Only their own employments are asked for.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Button, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton } from '@erp/ui';
import { useDocumentTitle } from '@erp/engine';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { fundApi } from '../../api/fund';
import { RewardsPanel } from './rewards-panel';
import './fund-messages';

export default function MyRewardsScreen() {
  const { t } = useText();
  useDocumentTitle(t('rew.my.title'));
  const mine = useQuery({ queryKey: ['hrm', 'my-rewards'], queryFn: ({ signal }) => fundApi.myRewards(signal) });
  const [year, setYear] = useState<string | null>(null);
  if (mine.isPending) return <div className="erp-page"><PageHeader title={t('rew.my.title')} /><Skeleton lines={3} /><span className="erp-visually-hidden" role="status">{t('fnd.loading')}</span></div>;
  if (mine.isError) {
    const denied = mine.error instanceof ApiProblem && mine.error.status === 403;
    return <div className="erp-page"><PageHeader title={t('rew.my.title')} /><ErrorPanel message={denied ? t('rew.denied') : t('rew.error')} reference={mine.error instanceof ApiProblem ? mine.error.reference : null}
      action={denied ? undefined : <Button variant="secondary" onPress={() => { void mine.refetch(); }}>{t('fnd.retry')}</Button>} /></div>;
  }
  const employment = mine.data.employments[0];
  const chosen = year ?? (mine.data.years[0] === undefined ? null : String(mine.data.years[0]));
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('rew.my.title')} description={t('rew.my.description')} />
      {!employment || mine.data.years.length === 0 ? <EmptyState title={t('rew.my.empty')} /> : (
        <>
          <SelectField label={t('rew.year')} options={mine.data.years.map((y) => ({ id: String(y), label: String(y) }))} value={chosen} onChange={setYear} />
          {chosen && <RewardsPanel employmentId={employment.id} year={Number(chosen)} />}
        </>
      )}
    </div>
  );
}
