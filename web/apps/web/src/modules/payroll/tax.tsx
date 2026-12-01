// Income tax (slice S1.36b; FR-HRM-PAY-19 to PAY-22, GHR-06, GHR-08, AS-4): the declarations sent for verification (and one declaration, the approval's link), the statutory table versions with
// a new version, and the preview of new table or rule versions over a calculated run. Each tab shows only to a person with its permission; every decision is the server's.
import { Route, Routes, useSearchParams } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { ErrorPanel, PageHeader, Tabs } from '@erp/ui';
import { useText } from '@erp/i18n';
import { useShell } from '../../shell/context';
import { DeclarationPage, QueueTab } from './tax-declarations';
import { PreviewTab } from './tax-preview';
import { TablesTab } from './tax-tables';
import './tax-messages';

export default function TaxScreen() {
  return (
    <Routes>
      <Route index element={<TaxPage />} />
      <Route path="declarations/:id" element={<DeclarationPage />} />
    </Routes>
  );
}

function TaxPage() {
  const { t } = useText();
  const { can } = useShell();
  const [params, setParams] = useSearchParams();
  useDocumentTitle(t('tax.title'));
  const tabs = [
    ...(can('hrm.tax_declarations.read') ? [{ id: 'declarations', title: t('tax.tab.declarations'), content: <QueueTab /> }] : []),
    ...(can('hrm.statutory_tables.read') ? [{ id: 'tables', title: t('tax.tab.tables'), content: <TablesTab /> }] : []),
    ...(can('hrm.pay.tax.preview') ? [{ id: 'preview', title: t('tax.tab.preview'), content: <PreviewTab /> }] : []),
  ];
  if (tabs.length === 0) return <div className="erp-page"><PageHeader title={t('tax.title')} /><ErrorPanel level={1} message={t('tax.denied')} /></div>;
  const first = tabs[0]?.id ?? 'declarations';
  const wanted = params.get('tab');
  const tab = tabs.find((x) => x.id === wanted)?.id ?? first;
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('tax.title')} description={t('tax.description')} />
      <Tabs label={t('tax.tab.label')} tabs={tabs} selectedKey={tab} onSelectionChange={(id) => setParams(id === first ? {} : { tab: id })} />
    </div>
  );
}
