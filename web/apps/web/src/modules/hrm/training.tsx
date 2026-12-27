// Required training (slice S1.50b; FR-HRM-LND-04 to LND-07): `/learning/compliance`, tabs for the required training list, the rules, the certifications and the reports. Each tab is shown only
// with its permission; the server checks again.
import { useState } from 'react';
import { useDocumentTitle } from '@erp/engine';
import { EmptyState, PageHeader, Tabs } from '@erp/ui';
import { useText } from '@erp/i18n';
import { useShell } from '../../shell/context';
import { linked } from '../../shell/linked';
import { BudgetTab } from './training-budget';
import { BondsTab } from './training-bonds';
import { CertificationsTab } from './training-certs';
import { ReportsTab } from './training-reports';
import { RequiredTab } from './training-required';
import { RulesTab } from './training-rules';
import './learning.css';
import './training-messages';

export default function TrainingComplianceScreen() {
  const { t } = useText();
  const { can } = useShell();
  const [tab, setTab] = useState(() => linked('tab') ?? 'required');
  useDocumentTitle(t('trn.title'));
  const heading = <PageHeader title={t('trn.title')} description={t('trn.description')} />;
  const tabs = [
    ...(can('hrm.training_requirements.read') ? [{ id: 'required', title: t('trn.tab.required'), content: <RequiredTab /> }] : []),
    ...(can('hrm.mandatory_training_rules.read') || can('hrm.mandatory_training_rules.manage') ? [{ id: 'rules', title: t('trn.tab.rules'), content: <RulesTab /> }] : []),
    ...(can('hrm.training_requirements.read') ? [{ id: 'certs', title: t('trn.tab.certs'), content: <CertificationsTab /> }, { id: 'reports', title: t('trn.tab.reports'), content: <ReportsTab /> }] : []),
    ...(can('hrm.learning_records.read') && can('hrm.session_enrollments.read') ? [{ id: 'budget', title: t('trn.tab.budget'), content: <BudgetTab /> }] : []),
    ...(can('hrm.training_bonds.read') ? [{ id: 'bonds', title: t('trn.tab.bonds'), content: <BondsTab /> }] : []),
  ];
  if (tabs.length === 0) return <div className="erp-page">{heading}<EmptyState title={t('trn.denied')}>{t('trn.denied.body')}</EmptyState></div>;
  return <div className="erp-page">{heading}<Tabs label={t('trn.tabs')} selectedKey={tabs.some((x) => x.id === tab) ? tab : (tabs[0]?.id ?? 'required')} onSelectionChange={setTab} tabs={tabs} /></div>;
}
