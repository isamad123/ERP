// Screens of the kernel's web module (slice S1.12b). The route table also fixes the deep links of the notification
// catalogue (S1.11b1: /settings/licence, /admin/jobs/runs, /admin/jobs/health, /admin/audit, /admin/documents/quarantine,
// /documents/{id}); screens of later slices open "not available yet" until their slice adds the component.
import { lazy } from 'react';
import menu from '../../../../../src/Platform/Erp.Kernel.Infrastructure/Access/menu.json';
import { declareScreens, type ScreenComponents } from './declare';
import { HomePage } from '../pages/home';

const NotificationsPage = lazy(() => import('../pages/notifications'));
// S1.12c: the first list and form screen (the engine is loaded with it, not with the shell).
const BranchesScreen = lazy(() => import('./kernel/branches'));
// S1.12d: the approval inbox (workflow tasks and approvals of changes), loaded with its route.
const ApprovalsScreen = lazy(() => import('./kernel/approvals'));
// S1.95: the requests a person sent (with the questions of their approvers) and their own account.
const SentRequestsScreen = lazy(() => import('./kernel/self-requests'));
const AccountScreen = lazy(() => import('./kernel/self-account'));
// S1.14a: companies, locations and holiday calendars (the units and the org chart follow in S1.14b).
const CompaniesScreen = lazy(() => import('./organization/companies'));
const LocationsScreen = lazy(() => import('./organization/locations'));
const CalendarsScreen = lazy(() => import('./organization/calendars'));
// S1.14b: organization units, unit types, hierarchies and the org chart.
const UnitsScreen = lazy(() => import('./organization/units'));
const OrgChartScreen = lazy(() => import('./organization/org-chart'));
// S1.13a: the administrator's user console.
const UsersScreen = lazy(() => import('./admin/users'));
// S1.13b: roles, groups, data scopes, field security, delegations, access reports and audit search (ruling Q1).
const RolesScreen = lazy(() => import('./admin/roles'));
const GroupsScreen = lazy(() => import('./admin/groups'));
const ScopesScreen = lazy(() => import('./admin/scopes'));
const FieldsScreen = lazy(() => import('./admin/fields'));
const DelegationsScreen = lazy(() => import('./admin/delegations'));
const ReportsScreen = lazy(() => import('./admin/reports'));
const AuditScreen = lazy(() => import('./admin/audit'));
// S1.98 (FR-ADM-SEC-01, -03, -05, FR-ADM-ROL-05): the security pages.
const SecurityScreen = lazy(() => import('./admin/security'));
const SecurityAlertsScreen = lazy(() => import('./admin/security-alerts'));
const AccessCheckScreen = lazy(() => import('./admin/security-access'));
const SensitiveFieldsScreen = lazy(() => import('./admin/security-fields'));
const BlockedFilesScreen = lazy(() => import('./admin/security-blocked')); // G26 (FR-ADM-OPS-05): the link of the notice about a blocked file
// S1.15a: the settings centre, the feature flags and the sign-in page (login branding); numbering, routes and templates follow in S1.15c and d.
const SettingsScreen = lazy(() => import('./admin/settings'));
const FlagsScreen = lazy(() => import('./admin/flags'));
const BrandingScreen = lazy(() => import('./admin/branding'));
// S1.91: the home page set-up per role (FR-HRM-SSP-06).
const HomeSetupScreen = lazy(() => import('./admin/home-setup'));
// S1.15b: labels, option lists and custom field definitions.
const LabelsScreen = lazy(() => import('./admin/labels'));
const OptionListsScreen = lazy(() => import('./admin/option-lists'));
const CustomFieldsScreen = lazy(() => import('./admin/custom-fields'));
const ConnectorsScreen = lazy(() => import('./admin/connectors'));
// S1.74d3: keys, scheduled reports and the copy of all data.
const KeysScreen = lazy(() => import('./admin/access-keys'));
const SchedulesScreen = lazy(() => import('./admin/exports-schedules'));
const FileExchangesScreen = lazy(() => import('./admin/connectors-files')); // S1.74d4 (FR-ADM-INT-05)
const PortableScreen = lazy(() => import('./admin/exports-portable'));
const AdminHelpScreen = lazy(() => import('./admin/admin-help'));
// S1.97 (FR-KRN-ORG-05, ORG-07, DOC-04): financial years, ownership of companies, banks and the keeping of files.
const FinancialYearsScreen = lazy(() => import('./organization/company-years'));
const OwnershipScreen = lazy(() => import('./organization/company-ownership'));
const BanksScreen = lazy(() => import('./organization/company-banks'));
const FilesKeptScreen = lazy(() => import('./admin/company-files'));
const CurrenciesScreen = lazy(() => import('./admin/currencies'));
// S1.15c: numbering schemes and the approval route editor.
// S1.16a: the import centre and the template designer.
const ImportsScreen = lazy(() => import('./admin/imports'));
// S1.16b: the export centre.
const ExportsScreen = lazy(() => import('./admin/exports'));
const ApiClientsScreen = lazy(() => import('./admin/api-clients'));
// S1.63b: the vendor's support requests and grants (approve, reject, revoke).
const SupportAccessScreen = lazy(() => import('./admin/support-access'));
// S1.63c: segregation-of-duties rules, the conflict report and the findings. Not behind the licence add-on iam.sod: without it the screen still shows the
// rules in force (they keep applying) and lets them be ended, but offers no adding or changing (review S1.63c M2, R-849).
const SodScreen = lazy(() => import('./admin/sod'));
const NumberingScreen = lazy(() => import('./admin/numbering'));
const RoutesScreen = lazy(() => import('./admin/routes'));
// S1.99 (FR-ADM-USR-03): the administrators' overview of all requests.
const ApprovalRequestsScreen = lazy(() => import('./admin/approvals-monitor'));
// S1.15d: notification texts and rules, document templates.
const NotifyScreen = lazy(() => import('./admin/notify'));
const DocumentTemplatesScreen = lazy(() => import('./admin/doctemplates'));
const PageDesignScreen = lazy(() => import('./admin/pagedesign'));
// S1.18b: the first-run set-up guide and the readiness checklist.
const SetupScreen = lazy(() => import('./admin/setup'));
// S1.23b: the pack manager (country and industry packs; the wizard's pack step links here).
const PacksScreen = lazy(() => import('./admin/packs'));
// S1.16c: the job centre (its runs, notification log and system health are also tabs of it) and the licence page.
const JobsScreen = lazy(() => import('./admin/jobs'));
const MessagesScreen = lazy(() => import('./admin/jobs').then((m) => ({ default: m.MessagesScreen })));
const HealthScreen = lazy(() => import('./admin/jobs').then((m) => ({ default: m.HealthScreen })));
const VersionScreen = lazy(() => import('./admin/version'));
const LicenceScreen = lazy(() => import('./admin/licence'));
const LanguagesScreen = lazy(() => import('./admin/languages')); // S1.19a
const TranslationsScreen = lazy(() => import('./admin/translations')); // S1.74c

/** The components of the screens the server declares for this module (its Access/menu.json), by screen id. */
export const kernelComponents: ScreenComponents = {
  home: HomePage,
  // S1.18b (ruling Q1): the set-up guide is reached from the home page card and the menu; ticking and go-live are checked again by the server.
  setup: SetupScreen,
  notifications: NotificationsPage,
  approvals: ApprovalsScreen,
  'sent-requests': SentRequestsScreen,
  account: AccountScreen,
  // S1.14a (ruling Q1: menu group Administration; each entry needs the permission to read what it shows).
  companies: CompaniesScreen,
  // S1.12c (FR-KRN-ORG-02): branches; `tables` lists what the screen shows, for the Urdu label check (Build item 15).
  branches: BranchesScreen,
  locations: LocationsScreen,
  // S1.14b (ruling Q1: between Locations and Holiday calendars).
  'org-units': UnitsScreen,
  'org-chart': OrgChartScreen,
  'holiday-calendars': CalendarsScreen,
  // S1.13a (FR-ADM-USR-01): the user console; the menu entry needs the permission to read users (ruling Q1).
  users: UsersScreen,
  // S1.13b (FR-ADM-ROL-01 to -11, FR-ADM-USR-06, FR-KRN-AUD-04): each entry needs its own permission.
  roles: RolesScreen,
  groups: GroupsScreen,
  'data-scopes': ScopesScreen,
  'field-security': FieldsScreen,
  delegations: DelegationsScreen,
  'home-setup': HomeSetupScreen,
  'access-reports': ReportsScreen,
  // S1.15a (ruling Q1: "Settings", "Feature flags" and "Sign-in page" in the Administration group; each needs the permission to read what it shows).
  settings: SettingsScreen,
  'feature-flags': FlagsScreen,
  'sign-in-page': BrandingScreen,
  // S1.15b (ruling Q1): "Labels", "Option lists" and "Custom fields" after "Sign-in page". The labels editor is also reached with ?table= from the
  // screens that name a table (R-210: the unit types screen).
  labels: LabelsScreen,
  'option-lists': OptionListsScreen,
  'custom-fields': CustomFieldsScreen,
  // S1.74d2 (FR-ADM-INT-03, FR-ADM-LOC-03).
  connectors: ConnectorsScreen,
  currencies: CurrenciesScreen,
  'financial-years': FinancialYearsScreen,
  ownership: OwnershipScreen,
  banks: BanksScreen,
  'files-kept': FilesKeptScreen,
  keys: KeysScreen,
  'scheduled-reports': SchedulesScreen,
  'portable-export': PortableScreen,
  'file-exchanges': FileExchangesScreen,
  'admin-help': AdminHelpScreen,
  // S1.15c (ruling Q1): "Numbering" and "Approval routes" after "Custom fields".
  numbering: NumberingScreen,
  'approval-routes': RoutesScreen,
  'approval-requests': ApprovalRequestsScreen,
  // S1.16a (ruling Q1): "Imports" in the Administration group; the template designer is a route of it for people who may design templates.
  imports: ImportsScreen,
  packs: PacksScreen,
  // S1.15d (ruling Q1): "Notification texts" and "Document templates" after "Approval routes".
  'notification-texts': NotifyScreen,
  'document-templates': DocumentTemplatesScreen,
  'page-design': PageDesignScreen,
  // S1.16c (ruling Q1): "Licence", "Background jobs", "Notification log" and "System health" in the Administration group; the last two open the job centre's tabs
  // (the health path is the one the notification catalogue links to). The licence page answers in the locked state.
  licence: LicenceScreen,
  // S1.63a (FR-ADM-OPS-09, R-679): the release notes and version page after "Licence", for the same people; it answers in the locked state too.
  version: VersionScreen,
  languages: LanguagesScreen,
  translations: TranslationsScreen,
  'notification-log': MessagesScreen,
  'system-health': HealthScreen,
  jobs: JobsScreen,
  audit: AuditScreen,
  security: SecurityScreen,
  'security-alerts': SecurityAlertsScreen,
  'access-check': AccessCheckScreen,
  'sensitive-fields': SensitiveFieldsScreen,
  quarantine: BlockedFilesScreen,
  exports: ExportsScreen,
  // S1.27c: the keys of connected systems, next to Exports in the Administration group.
  'api-clients': ApiClientsScreen,
  // S1.63b (FR-ADM-SEC-09): vendor support access; it answers in the locked state so a grant can always be revoked.
  // S1.63c (FR-KRN-IAM-15, FR-ADM-ROL-08): segregation of duties, after the access screens' neighbours in the Administration group.
  sod: SodScreen,
  'support-access': SupportAccessScreen,
  // A file follows its record (S1.11c1 ruling Q23): the server decides when the screen asks for it.
};

/** The declarations with their components, for tests and the labels editor; the running shell gets the declarations from the server. */
export const kernelScreens = /* @__PURE__ */ declareScreens(menu.screens, kernelComponents);
