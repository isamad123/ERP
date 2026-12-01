// Payroll journals (slice S1.45; FR-XM-27, D-43): the accounting events payroll, loans and expenses raise, the journal lines they make, the export file for the customer's accounting
// package, the account mapping that turns a payroll item into accounts, and the history of exports. Every decision is the server's; this screen shows what it answered.
import { useMemo, useState } from 'react';
import { Route, Routes, useSearchParams } from 'react-router';
import { EngineProvider, useDocumentTitle, type EngineApi } from '@erp/engine';
import { ErrorPanel, PageHeader, SelectField, Tabs } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { sendText } from '../../api/client';
import { companyName, useShell } from '../../shell/context';
import { HistoryTab } from './journals-history';
import { MappingForm, MappingList } from './journals-mappings';
import { WaitingTab } from './journals-waiting';
import './journals-messages';

const api: EngineApi = { send: sendText };

export default function JournalsScreen() {
  return (
    <EngineProvider api={api}>
      <Routes>
        <Route index element={<JournalPage />} />
        <Route path="mappings/new" element={<MappingForm />} />
        <Route path="mappings/:id" element={<MappingForm />} />
      </Routes>
    </EngineProvider>
  );
}

function JournalPage() {
  const { t } = useText();
  const { me, can, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const [params, setParams] = useSearchParams();
  useDocumentTitle(t('jrn.title'));
  const readable = useMemo(() => me.companies.filter((c) => can('hrm.pay.journal.read', c.id)), [me.companies, can]);
  const [picked, setPicked] = useState<string | null>(null);
  const companyId = picked ?? readable.find((c) => c.id === activeCompany?.id)?.id ?? readable.find((c) => c.id === me.defaultCompanyId)?.id ?? readable[0]?.id ?? null;
  const mayMap = can('itg.account_mappings.read');
  const mayRead = companyId !== null;
  const wanted = params.get('tab');
  const tab = wanted === 'mappings' && mayMap ? 'mappings' : wanted === 'history' && mayRead ? 'history' : mayRead ? 'waiting' : 'mappings';
  const tabs = [
    ...(mayRead && companyId ? [
      { id: 'waiting', title: t('jrn.tab.waiting'), content: <WaitingTab companyId={companyId} /> },
      { id: 'history', title: t('jrn.tab.history'), content: <HistoryTab companyId={companyId} /> },
    ] : []),
    ...(mayMap ? [{ id: 'mappings', title: t('jrn.tab.mappings'), content: <MappingList /> }] : []),
  ];
  if (tabs.length === 0) {
    return <div className="erp-page"><PageHeader title={t('jrn.title')} /><ErrorPanel level={1} message={t('jrn.denied')} /></div>;
  }
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('jrn.title')} description={t('jrn.description')} />
      {mayRead && readable.length > 1 && tab !== 'mappings' && (
        <SelectField label={t('jrn.company')} options={readable.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code }))} value={companyId} onChange={setPicked} />
      )}
      <Tabs label={t('jrn.tab.label')} tabs={tabs} selectedKey={tab} onSelectionChange={(id) => setParams(id === 'waiting' ? {} : { tab: id })} />
    </div>
  );
}
