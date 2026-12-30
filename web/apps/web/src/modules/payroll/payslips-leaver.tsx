// The page of a person who left, while the company lets them sign in (gap part G24, R-3861, R-3862; FR-HRM-ONB-17, FR-HRM-PAY-27): their own final settlement and tax certificates; the payslips are the other entry of
// their menu. The server serves this page as "/" to nobody else, and refuses everything that is not here.
import { useDocumentTitle } from '@erp/engine';
import { Banner, PageHeader } from '@erp/ui';
import { useText } from '@erp/i18n';
import { useShell } from '../../shell/context';
import { MyCertificates } from './my-certificates';
import { OwnSettlements } from './my-settlement';
import { useDay } from './offcycle-support';
import './payslips-messages';

export default function LeaverPage() {
  const { t } = useText();
  const { me } = useShell();
  const day = useDay();
  useDocumentTitle(t('psl.left.title'));
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('psl.left.title')} description={t('psl.left.description')} />
      {me.leaverUntil && <Banner tone="info">{t('psl.left.until', { day: day(me.leaverUntil) })}</Banner>}
      <h2 className="erp-h3">{t('psl.left.settlement')}</h2>
      <OwnSettlements />
      <MyCertificates />
    </div>
  );
}
