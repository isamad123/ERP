// The gratuity tab of the employee profile (slice S1.37b Build item 9): the panel and its texts are loaded only when the tab is opened.
import { lazy, Suspense } from 'react';
import { Skeleton } from '@erp/ui';

const GratuityPanel = lazy(() => import('./gratuity-panel'));

export default function GratuityTab({ employmentId, companyId }: { employmentId: string; companyId: string }) {
  return <Suspense fallback={<Skeleton lines={4} />}><GratuityPanel employmentId={employmentId} companyId={companyId} /></Suspense>;
}
