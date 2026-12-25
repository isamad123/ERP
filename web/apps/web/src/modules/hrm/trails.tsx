// Work trails (slice S1.81d, CR-199 Part B): the tabs the caller's rights give. Looking (a supervisor, HR), who is recorded, and the company's rules, switch and notice.
// Each tab's requests are checked again by the server.
import { useDocumentTitle } from '@erp/engine';
import { EmptyState, PageHeader, Tabs } from '@erp/ui';
import { useText } from '@erp/i18n';
import { useShell } from '../../shell/context';
import { TrailAssignments } from './trail-assignments';
import { HrLook, TeamLook } from './trail-look';
import { TrailNotices, TrailRulesPanel, TrailSwitch } from './trail-setup';
import './trails-messages';

export default function TrailsScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('trail.title'));
  const tabs = [
    ...(can('hrm.trails.read_team') ? [{ id: 'team', title: t('trail.tab.team'), content: <TeamLook /> }] : []),
    ...(can('hrm.trails.read_person') ? [{ id: 'hr', title: t('trail.tab.hr'), content: <HrLook /> }] : []),
    ...(can('hrm.trails.assign') ? [{ id: 'who', title: t('trail.tab.who'), content: <TrailAssignments /> }] : []),
    ...(can('hrm.trails.configure') ? [
      { id: 'rules', title: t('trail.tab.rules'), content: <TrailRulesPanel /> },
      { id: 'notice', title: t('trail.tab.notice'), content: <TrailNotices /> },
      { id: 'switch', title: t('trail.tab.switch'), content: <TrailSwitch /> },
    ] : []),
  ];
  return (
    <div className="erp-page">
      <PageHeader title={t('trail.title')} description={t('trail.description')} />
      {tabs.length === 0 ? <EmptyState title={t('trail.denied')} /> : <Tabs label={t('trail.title')} tabs={tabs} />}
    </div>
  );
}
