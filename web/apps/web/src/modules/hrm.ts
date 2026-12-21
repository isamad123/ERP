// Screens of the HR web module, declared now so the menu follows the licence and the person's permissions (product owner
// ruling 2026-11-21: People, Time and Payroll show now and open "not available yet" until their slices build them).
// Features are D-24 keys of the licence; permissions are the read permission of each area's main table.
import { lazy } from 'react';
import { LifeBuoy, Activity, AlertTriangle, ArrowLeftRight, Banknote, BarChart3, BookOpen, Briefcase, CalendarCheck, CalendarClock, CalendarDays, CalendarRange, ClipboardCheck, ClipboardEdit, ClipboardList, Clock, Copy, FilePen, FileSearch, FileText, GitCompare, GitFork, Gift, GraduationCap, Grid3x3, HandCoins, HeartPulse, Landmark, LayoutGrid, ListChecks, ListTree, Lock, Mail, MailCheck, Map as MapIcon, MapPin, Megaphone, MonitorSmartphone, QrCode, Receipt, Router, ScrollText, ShieldCheck, Sigma, SunMoon, Tags, Target, Timer, TrendingUp, Upload, UserCheck, UserPlus, UserCog, UserMinus, UserRound, UserRoundX, Users, UsersRound, Wallet } from 'lucide-react';
import type { ScreenDeclaration } from '../navigation/screens';
import { registerApprovalCard } from './kernel/approval-cards';
import { registerHomeWidget } from './home-widgets';

// S1.23a: the policy framework's screens (policies with versions and assignments; "Which policy applies?"), loaded with their routes.
const PoliciesScreen = lazy(() => import('./hr/policies'));
const ResolutionScreen = lazy(() => import('./hr/policy-resolution'));

// S1.27a: attendance capture screens, loaded with their routes.
const PunchScreen = lazy(() => import('./hrm/attendance-punch'));
const KioskScreen = lazy(() => import('./hrm/attendance-kiosk'));
const QrScreen = lazy(() => import('./hrm/attendance-qr'));
// S1.27b: devices, device users, unmapped punches and the punch log, loaded with its route.
const DevicesScreen = lazy(() => import('./hrm/devices'));
// S1.64a: attendance sites, their geo-fences and who they apply to, loaded with its route.
const SitesScreen = lazy(() => import('./hrm/sites'));
// S1.64c: the attendance map with the evidence of a punch, the employee's own locations, the purpose register and the location notices, loaded with their routes.
const LocationMapScreen = lazy(() => import('./hrm/location-map'));
const MyLocationsScreen = lazy(() => import('./hrm/my-locations'));
const LocationPurposesScreen = lazy(() => import('./hrm/location-purposes'));
const LocationNoticesScreen = lazy(() => import('./hrm/location-notices'));
// S1.28b: shifts (engine), the roster grid and the optional holidays with the shift of a day, loaded with their routes.
const ShiftsScreen = lazy(() => import('./hrm/shifts'));
const RostersScreen = lazy(() => import('./hrm/rosters'));
const OptionalHolidaysScreen = lazy(() => import('./hrm/optional-holidays'));
// S1.30a: attendance requests (corrections and duty) and the exception queue, loaded with their routes.
const RequestsScreen = lazy(() => import('./hrm/requests'));
const ExceptionsScreen = lazy(() => import('./hrm/exceptions'));
// S1.30b: the live attendance dashboard, the attendance reports and the manager's team view, loaded with their routes.
const DashboardScreen = lazy(() => import('./hrm/dashboard'));
const ReportsScreen = lazy(() => import('./hrm/reports'));
const TeamScreen = lazy(() => import('./hrm/team'));
// S1.51b: the HR dashboard (six tiles) and the standard HR reports (list and runner), loaded with their routes.
const HrDashboardScreen = lazy(() => import('./hrm/hr-dashboard'));
const HrReportsScreen = lazy(() => import('./hrm/hr-reports'));
const MobileReportsScreen = lazy(() => import('./hrm/mobile-reports'));
// S1.69c: the executive workspace and its definitions page, loaded with its route.
const ExecutiveScreen = lazy(() => import('./hrm/executive'));
// S1.33a: leave (my leave, apply, request page) and the team leave calendar, loaded with their routes.
const LeaveScreen = lazy(() => import('./hrm/leave'));
const LeaveTeamScreen = lazy(() => import('./hrm/leave-team'));
// S1.33b: HR's leave screens (types, rules, ledger with recompute, year-end, reports), loaded with their routes.
const LeaveTypesScreen = lazy(() => import('./hrm/leave-types'));
const LeaveRestrictionsScreen = lazy(() => import('./hrm/leave-restrictions'));
const LeaveRulesScreen = lazy(() => import('./hrm/leave-rules'));
const LeaveLedgerScreen = lazy(() => import('./hrm/leave-ledger'));
const LeaveYearEndScreen = lazy(() => import('./hrm/leave-year-end'));
const LeaveReportsScreen = lazy(() => import('./hrm/leave-reports'));
// S1.25a: the checklist screens (HR's onboarding overview, the templates, and everyone's own tasks), loaded with their routes.
const OnboardingScreen = lazy(() => import('./hrm/onboarding'));
const ChecklistTemplatesScreen = lazy(() => import('./hrm/checklist-templates'));
// S1.25b: separations (the employee's resignation page, HR's list and detail, alumni) and the probation reviews, loaded with their routes.
const ResignScreen = lazy(() => import('./hrm/resign'));
const SeparationsScreen = lazy(() => import('./hrm/separations'));
const AlumniScreen = lazy(() => import('./hrm/alumni'));
const ProbationsScreen = lazy(() => import('./hrm/probations'));
const MyTasksScreen = lazy(() => import('./hrm/my-tasks'));
const PreboardingScreen = lazy(() => import('./hrm/preboarding'));
// S1.26a (FR-HRM-SSP-01, -07, -12, FR-HRM-EMP-08; slice S1.26 Build items 1 to 5): the employee portal (my profile with change requests, my requests, out of office) and its home page tiles, loaded with their routes.
const MyProfileScreen = lazy(() => import('./hrm/me-profile'));
const MyRequestsScreen = lazy(() => import('./hrm/me-requests'));
const MyDelegationScreen = lazy(() => import('./hrm/me-delegation'));
registerHomeWidget({ id: 'my-requests', permission: 'hrm.service_requests.read', component: lazy(() => import('./hrm/me-widgets').then((m) => ({ default: m.MyRequestsWidget }))) });
registerHomeWidget({ id: 'team-contract-ends', permission: 'hrm.employments.read', component: lazy(() => import('./hrm/me-widgets').then((m) => ({ default: m.TeamEndsWidget }))) });
// S1.26b (FR-HRM-SSP-02, -03, -10; slice S1.26 Build items 6 to 8): the manager portal (team, calendar, requests for the team) and the HR and payroll workspaces with their home tiles, loaded with their routes.
const ManagerScreen = lazy(() => import('./hrm/manager'));
const HrWorkspaceScreen = lazy(() => import('./hrm/workspace').then((m) => ({ default: m.HrWorkspaceScreen })));
const PayrollWorkspaceScreen = lazy(() => import('./hrm/workspace').then((m) => ({ default: m.PayrollWorkspaceScreen })));
registerHomeWidget({ id: 'workspace-hr', permission: 'hrm.workspace.hr', component: lazy(() => import('./hrm/workspace-widgets').then((m) => ({ default: m.HrWorkspaceWidget }))) });
registerHomeWidget({ id: 'workspace-payroll', permission: 'hrm.workspace.payroll', component: lazy(() => import('./hrm/workspace-widgets').then((m) => ({ default: m.PayrollWorkspaceWidget }))) });
registerHomeWidget({ id: 'compliance', permission: 'hrm.compliance_tasks.read', component: lazy(() => import('./payroll/compliance-widget').then((m) => ({ default: m.ComplianceWidget }))) }); // S1.46a
// S1.67c (FR-HRM-TFA-01 to -70, web screens): my field tasks, the assigner's list, form and assignment, the task page, types and templates, the task map and the task reports, the review card and the home tile, loaded with their routes.
// S1.72c instalment 4 (FR-HRM-ERL-05, -08): the help desk for employees, the agents' queue with set-up and report, and one ticket, loaded with their routes.
const HelpdeskScreen = lazy(() => import('./hrm/helpdesk'));
const HelpdeskQueueScreen = lazy(() => import('./hrm/helpdesk-queue'));
const HelpdeskTicketScreen = lazy(() => import('./hrm/helpdesk-ticket'));
const MyFieldTasksScreen = lazy(() => import('./hrm/tasks-mine'));
const TasksScreen = lazy(() => import('./hrm/tasks-manage'));
const TaskFormScreen = lazy(() => import('./hrm/task-form'));
const TaskAssignScreen = lazy(() => import('./hrm/task-assign'));
const TaskPageScreen = lazy(() => import('./hrm/task-page'));
const TaskSetupScreen = lazy(() => import('./hrm/task-setup'));
const TaskMapScreen = lazy(() => import('./hrm/task-map'));
const TaskReportsScreen = lazy(() => import('./hrm/task-reports'));
registerHomeWidget({ id: 'my-field-tasks', permission: 'hrm.tasks.update', component: lazy(() => import('./hrm/tasks-widgets').then((m) => ({ default: m.MyTasksWidget }))) });
registerApprovalCard('hrm.task_review', lazy(() => import('./hrm/task-approval-card')));
// S1.33a: the approvals inbox shows this card under the fields of a leave request or a leave cancellation (lazy, so the shell does not grow).
const LeaveApprovalCard = lazy(() => import('./hrm/leave-approval-card'));
registerApprovalCard('hrm.leave_request', LeaveApprovalCard);
registerApprovalCard('hrm.leave_cancellation', LeaveApprovalCard);
// S1.34a: the pay groups (made by the engine) and the payroll calendar with its readiness list, loaded with their routes.
const PayGroupsScreen = lazy(() => import('./payroll/pay-groups'));
const PayCalendarScreen = lazy(() => import('./payroll/calendar'));
// S1.38c: the payroll runs list and the run page (stages, flags, variance, review, lock, reopen, close), loaded with their routes.
const PayRunsScreen = lazy(() => import('./payroll/runs'));
// S1.45: payroll journals (waiting events, preview, export, account mapping, export history), loaded with their route.
const JournalsScreen = lazy(() => import('./payroll/journals'));
// S1.44a: increment cycles (cycles with budget, proposals, recommendation, HR review, bulk application), loaded with its route.
const IncrementsScreen = lazy(() => import('./payroll/increments'));
// S1.66a: recruitment (requisitions, postings, applications, candidates), loaded with its route.
const RecruitmentScreen = lazy(() => import('./recruitment/recruitment'));
// S1.66b: the interviews and scorecards of an interviewer.
const MyInterviewsScreen = lazy(() => import('./recruitment/my-interviews'));
// S1.62a: the parallel-run comparison with the legacy payroll, loaded with its route.
const ParallelScreen = lazy(() => import('./payroll/parallel'));
// S1.44a items 3 and 4: benefits (plans, enrolments, claims), a person's own benefits and the allowances report, loaded with their routes.
const BenefitsScreen = lazy(() => import('./payroll/benefits'));
const MyBenefitsScreen = lazy(() => import('./payroll/my-benefits'));
const AllowancesScreen = lazy(() => import('./payroll/allowances'));
// S1.44b: the provident fund, the liability accruals and the total rewards statements, loaded with their routes.
const FundScreen = lazy(() => import('./payroll/fund'));
const MyFundScreen = lazy(() => import('./payroll/my-fund'));
const LiabilitiesScreen = lazy(() => import('./payroll/liabilities'));
const RewardsScreen = lazy(() => import('./payroll/rewards'));
const MyRewardsScreen = lazy(() => import('./payroll/my-rewards'));
// S1.39b: off-cycle pay (retroactive adjustments waiting, bonus batches, salary holds), loaded with its route.
const OffCycleScreen = lazy(() => import('./payroll/offcycle'));
// S1.43: final settlements (list, settlement page) and the employee's own settlement, loaded with their routes.
const SettlementsScreen = lazy(() => import('./payroll/settlements'));
const MySettlementScreen = lazy(() => import('./payroll/my-settlement'));
// S1.48b: the form list with my reviews, the form builder and a response, loaded with their routes.
const FormsScreen = lazy(() => import('./hr/forms'));
// S1.42: expense claims (my claims, the claim form and page), the payments list and the admin lists of categories and exchange rates, loaded with their routes.
const ExpensesScreen = lazy(() => import('./hrm/expenses'));
const ExpenseFinanceScreen = lazy(() => import('./hrm/expense-finance'));
const ExpenseCategoriesScreen = lazy(() => import('./hrm/expense-admin').then((m) => ({ default: m.CategoriesScreen })));
const ExchangeRatesScreen = lazy(() => import('./hrm/expense-admin').then((m) => ({ default: m.RatesScreen })));
// S1.42: the approvals inbox shows this card (lines, flags, receipts and the approver's line decisions) under the fields of an expense claim (lazy, so the shell does not grow).
const ExpenseApprovalCard = lazy(() => import('./hrm/expense-approval-card'));
registerApprovalCard('hrm.expense_claim', ExpenseApprovalCard);
// S1.50a: learning (catalogue, my learning, sessions with the roster, the manager's team view and the courses), loaded with their routes.
const LearningCatalogueScreen = lazy(() => import('./hrm/learning-catalogue'));
const MyLearningScreen = lazy(() => import('./hrm/learning-my'));
const LearningSessionsScreen = lazy(() => import('./hrm/learning-sessions'));
const LearningTeamScreen = lazy(() => import('./hrm/learning-team'));
const LearningCoursesScreen = lazy(() => import('./hrm/learning-courses'));
// S1.50b: required training, rules, certifications and learning reports, loaded with the route.
const TrainingComplianceScreen = lazy(() => import('./hrm/training'));
// S1.49a: performance (review cycles, my goals with the goal detail, team goals and the goal tree), loaded with their routes.
const PerformanceCyclesScreen = lazy(() => import('./hrm/performance-cycles'));
const PerformanceGoalsScreen = lazy(() => import('./hrm/performance-goals'));
const PerformanceTeamScreen = lazy(() => import('./hrm/performance-team'));
const PerformanceTreeScreen = lazy(() => import('./hrm/performance-tree'));
// S1.49b: reviews (my reviews, rating, team reviews, a person's review page and the outcome suggestions), loaded with their routes.
const ReviewsScreen = lazy(() => import('./hrm/reviews'));
// S1.41: loans and advances (types, applications and the loan page, the outstanding and reconciliation reports) and the loan card of the approvals inbox, loaded with their routes.
// S1.40a (FR-HRM-PAY-23 to -25): the payments of a run, one payment batch and the failed payments, reached by links from the run page (no menu entries of their own).
const RunPaymentsScreen = lazy(() => import('./payroll/payments'));
const PaymentBatchScreen = lazy(() => import('./payroll/payment-batch'));
const FailedPaymentsScreen = lazy(() => import('./payroll/payments-failed'));
// S1.40b (FR-HRM-PAY-28, -29): the employee's payslips, the payslips of a run (a link from the run page) and the payroll reports, loaded with their routes; the home tile is registered below.
const MyPayslipsScreen = lazy(() => import('./payroll/my-payslips'));
const RunPayslipsScreen = lazy(() => import('./payroll/run-payslips'));
const PayrollReportsScreen = lazy(() => import('./payroll/payroll-reports'));
registerHomeWidget({ id: 'my-payslips', permission: 'hrm.pay_results.read', component: lazy(() => import('./payroll/payslip-widget').then((m) => ({ default: m.MyPayslipsWidget }))) });
// S1.46a: the compliance calendar, obligations, registers and pack release preview (one screen with tabs), loaded with its route.
const ComplianceScreen = lazy(() => import('./payroll/compliance'));
// S1.36b: income tax (declarations to verify with one declaration, statutory table versions, the preview of new versions) and the employee's own declarations, loaded with their routes.
const TaxScreen = lazy(() => import('./payroll/tax'));
const MyTaxScreen = lazy(() => import('./payroll/my-tax'));
// S1.37b: contributions of a run per scheme and province, and who may be missing a registration, loaded with its route.
const ContributionsScreen = lazy(() => import('./payroll/contributions'));
// S1.75a: the what-if payroll (a calculated run worked out again with changes, nothing saved), loaded with its route.
const WhatIfScreen = lazy(() => import('./payroll/whatif'));
// S1.54d: company-level funds, and tax elections with the taxpayer class, loaded with their routes.
const CompanyFundsScreen = lazy(() => import('./payroll/funds'));
const TaxElectionsScreen = lazy(() => import('./payroll/tax-elections'));
const LoansScreen = lazy(() => import('./payroll/loans'));
const LoanTypesScreen = lazy(() => import('./payroll/loan-types'));
const LoanReportsScreen = lazy(() => import('./payroll/loan-reports'));
const LoanApprovalCard = lazy(() => import('./payroll/loan-approval-card'));
registerApprovalCard('hrm.loan_application', LoanApprovalCard);
// S1.24a: HR's document vault (papers, requests, document types) and the employee's own page, loaded with their routes.
const DocumentsScreen = lazy(() => import('./hrm/documents'));
const MyDocumentsScreen = lazy(() => import('./hrm/my-documents'));
// S1.24b: HR's letters and the employee's own page "Letters and policies to acknowledge", loaded with their routes.
const LettersScreen = lazy(() => import('./hrm/letters'));
const MyLettersScreen = lazy(() => import('./hrm/my-letters'));
// S1.24c: HR's policy publications (the employee accepts them on the page above).
const PublicationsScreen = lazy(() => import('./hrm/publications'));
// S1.31: the attendance lock console (periods with lock and reopen requests, late punches) and the retroactive adjustments, loaded with their routes.
const PeriodsScreen = lazy(() => import('./hrm/periods'));
const AdjustmentsScreen = lazy(() => import('./hrm/periods').then((m) => ({ default: m.AdjustmentsScreen })));

// S1.22b: grades, positions, headcount budgets, the strength report and the chart by position, loaded with their routes.
const GradesScreen = lazy(() => import('./hr/positions').then((m) => ({ default: m.GradesScreen })));
const BudgetsScreen = lazy(() => import('./hr/positions').then((m) => ({ default: m.BudgetsScreen })));
const PositionsScreen = lazy(() => import('./hr/positions'));
const StrengthScreen = lazy(() => import('./hr/strength'));
const PositionChartScreen = lazy(() => import('./hr/position-chart'));
// S1.21a: the employee list with the hire form and the profile (one lazy module, routes inside), and the unfinished hires of the signed-in person.
const EmployeesScreen = lazy(() => import('./hr/employees'));
const UnfinishedHiresScreen = lazy(() => import('./hr/unfinished-hires'));
// S1.21b: the duplicate review queue and the entry to the employee import.
const DuplicatesScreen = lazy(() => import('./hr/duplicates'));
const ImportEmployeesScreen = lazy(() => import('./hr/import-employees'));

export const hrmScreens: ScreenDeclaration[] = [
  // S1.21a (FR-HRM-EMP-01 to -07; slice S1.21 Build items 1 to 5, ruling Q1): the employee list (hire form and profile under it) and the person's own unfinished hires.
  { id: 'employees', path: '/people/employees/*', labelKey: 'nav.employees', icon: Users, group: 'people', feature: 'hrm.core', permission: 'hrm.employments.read', component: EmployeesScreen },
  // S1.51b (FR-HRM-RPT-01, RPT-02, RPT-04): the HR dashboard and the standard HR reports; the reports screen also routes /people/reports/:code (the runner).
  { id: 'hr-dashboard', path: '/people/dashboard', labelKey: 'nav.hrDashboard', icon: LayoutGrid, group: 'people', feature: 'hrm.core', permission: 'hrm.reports.hr.read', component: HrDashboardScreen },
  // S1.69c (FR-HRM-WSP-27 to -33): the executive dashboard; /people/executive/definitions explains every figure.
  { id: 'executive', path: '/people/executive/*', labelKey: 'nav.executive', icon: LayoutGrid, group: 'people', feature: 'hrm.core', permission: 'hrm.executive_dashboard.read', component: ExecutiveScreen },
  { id: 'hr-reports', path: '/people/reports/*', labelKey: 'nav.hrReports', icon: BarChart3, group: 'people', feature: 'hrm.core', permission: 'hrm.reports.hr.read', component: HrReportsScreen },
  // S1.69d (FR-HRM-RPT-07, spec 06a section 13A.3): the administrators' reports of how the phone app is used.
  { id: 'mobile-reports', path: '/people/mobile-reports', labelKey: 'nav.mobileReports', icon: BarChart3, group: 'people', feature: 'hrm.core', permission: 'hrm.reports.mobile.read', component: MobileReportsScreen },
  { id: 'unfinished-hires', path: '/people/unfinished-hires', labelKey: 'nav.unfinishedHires', icon: ClipboardEdit, group: 'people', feature: 'hrm.core', permission: 'hrm.employments.create', component: UnfinishedHiresScreen },
  // S1.21b (FR-HRM-EMP-07, -18; slice S1.21 Build items 9 and 10, ruling Q1): importing employees and the possible duplicates to review.
  { id: 'import-employees', path: '/people/import', labelKey: 'nav.importEmployees', icon: Upload, group: 'people', feature: 'hrm.core', permission: 'hrm.employments.create', component: ImportEmployeesScreen },
  { id: 'possible-duplicates', path: '/people/duplicates', labelKey: 'nav.possibleDuplicates', icon: Copy, group: 'people', feature: 'hrm.core', permission: 'hrm.person_duplicate_cases.read', component: DuplicatesScreen },
  // S1.22b (FR-HRM-POS-01 to -04, -06; ruling Q1): the People group; each entry needs the permission to read its main table.
  // S1.24a (FR-HRM-DOC-01 to DOC-03; slice S1.24 Build items 2 to 4, ruling Q1, Q5): HR's vault and the employee's own page.
  { id: 'documents', path: '/people/documents/*', labelKey: 'nav.documents', icon: FileSearch, group: 'people', feature: 'hrm.core', permission: 'hrm.employee_documents.verify', component: DocumentsScreen },
  // S1.25a (FR-HRM-ONB-01, ONB-04; slice S1.25 Build items 1 to 3, ruling Q1): HR's checklists and templates, and "My checklist tasks" for every owner.
  { id: 'onboarding', path: '/people/onboarding', labelKey: 'nav.onboarding', icon: ListChecks, group: 'people', feature: 'hrm.core', permission: 'hrm.checklists.create', component: OnboardingScreen },
  { id: 'checklist-templates', path: '/people/checklist-templates', labelKey: 'nav.checklistTemplates', icon: ClipboardEdit, group: 'people', feature: 'hrm.core', permission: 'hrm.checklist_templates.read', component: ChecklistTemplatesScreen },
  { id: 'my-tasks', path: '/me/tasks', labelKey: 'nav.myTasks', icon: CalendarCheck, group: 'people', feature: 'hrm.core', permission: 'hrm.checklist_items.read', component: MyTasksScreen },
  // S1.73b (FR-HRM-ONB-02, ONB-10): the new hire's tasks before day one and the buddy's new colleagues; reached by the notification link and from My checklist tasks (no menu entry of its own).
  { id: 'preboarding', path: '/me/preboarding', labelKey: 'nav.myTasks', icon: CalendarCheck, feature: 'hrm.core', permission: 'hrm.checklist_items.read', component: PreboardingScreen },
  // S1.25b (FR-HRM-ONB-03, -12, -13, -14): the employee's resignation (under Me), HR's separations with the clearance, the alumni and the probation reviews; the detail page is /people/separations/:id.
  { id: 'resign', path: '/me/resignation', labelKey: 'nav.resign', icon: UserMinus, group: 'people', feature: 'hrm.core', permission: 'hrm.separations.submit', component: ResignScreen },
  { id: 'separations', path: '/people/separations/*', labelKey: 'nav.separations', icon: UserRoundX, group: 'people', feature: 'hrm.core', permission: 'hrm.separations.read', component: SeparationsScreen },
  { id: 'alumni', path: '/people/alumni', labelKey: 'nav.alumni', icon: UsersRound, group: 'people', feature: 'hrm.core', permission: 'hrm.separations.exit_data', component: AlumniScreen },
  { id: 'probations', path: '/people/probations', labelKey: 'nav.probations', icon: UserCheck, group: 'people', feature: 'hrm.core', permission: 'hrm.probation_records.read', component: ProbationsScreen },
  // S1.26a: the employee portal under Me.
  { id: 'my-profile', path: '/me/profile', labelKey: 'nav.myProfile', icon: UserRound, group: 'people', feature: 'hrm.core', permission: 'hrm.persons.read', component: MyProfileScreen },
  { id: 'my-requests', path: '/me/requests', labelKey: 'nav.myRequests', icon: ClipboardList, group: 'people', feature: 'hrm.core', permission: 'hrm.service_requests.read', component: MyRequestsScreen },
  { id: 'my-delegation', path: '/me/delegation', labelKey: 'nav.myDelegation', icon: UserCog, group: 'people', feature: 'hrm.core', permission: 'iam.delegations.create', component: MyDelegationScreen },
  { id: 'my-team', path: '/people/team', labelKey: 'nav.myTeam', icon: UsersRound, group: 'people', feature: 'hrm.core', permission: 'hrm.team.read', component: ManagerScreen },
  { id: 'hr-workspace', path: '/people/workspace', labelKey: 'nav.hrWorkspace', icon: LayoutGrid, group: 'people', feature: 'hrm.core', permission: 'hrm.workspace.hr', component: HrWorkspaceScreen },
  { id: 'payroll-workspace', path: '/payroll/workspace', labelKey: 'nav.payrollWorkspace', icon: ListChecks, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.workspace.payroll', component: PayrollWorkspaceScreen },
  { id: 'my-documents', path: '/me/documents', labelKey: 'nav.myDocuments', icon: FilePen, group: 'people', feature: 'hrm.core', permission: 'hrm.employee_documents.create', component: MyDocumentsScreen },
  // S1.24b (FR-HRM-DOC-04, DOC-05, DOC-07; slice S1.24 Build items 5 to 8): HR's letters and the employee's page of letters to acknowledge.
  { id: 'letters', path: '/people/letters/*', labelKey: 'nav.letters', icon: Mail, group: 'people', feature: 'hrm.core', permission: 'hrm.employee_letters.create', component: LettersScreen },
  { id: 'my-letters', path: '/me/letters', labelKey: 'nav.myLetters', icon: MailCheck, group: 'people', feature: 'hrm.core', permission: 'hrm.employee_letters.acknowledge', component: MyLettersScreen },
  // S1.24c (FR-HRM-DOC-06; slice S1.24 Build items 9 and 10): HR publishes policies to an audience and sees who accepted.
  { id: 'publications', path: '/people/policy-publications', labelKey: 'nav.publications', icon: Megaphone, group: 'people', feature: 'hrm.core', permission: 'hrm.policy_publications.create', component: PublicationsScreen },
  // S1.66a (REC-01, REC-02): recruitment.
  { id: 'recruitment', path: '/recruitment', labelKey: 'nav.recruitment', icon: UserPlus, group: 'people', feature: 'hrm.recruitment', permission: 'hrm.requisitions.read', component: RecruitmentScreen, tables: [] },
  // S1.66b (REC-06, REC-07, BR-13): my interviews and scorecards.
  { id: 'my-interviews', path: '/me/interviews', labelKey: 'nav.myInterviews', icon: UserPlus, group: 'people', feature: 'hrm.recruitment', permission: 'hrm.scorecards.submit', component: MyInterviewsScreen, tables: [] },
  { id: 'positions', path: '/hr/positions/*', labelKey: 'nav.positions', icon: Briefcase, group: 'people', feature: 'hrm.core', permission: 'hrm.positions.read', component: PositionsScreen, tables: ['hrm.positions'] },
  { id: 'headcount', path: '/hr/headcount/*', labelKey: 'nav.headcount', icon: Grid3x3, group: 'people', feature: 'hrm.core', permission: 'hrm.headcount_budgets.read', component: BudgetsScreen, tables: ['hrm.headcount_budgets'] },
  { id: 'grades', path: '/hr/grades/*', labelKey: 'nav.grades', icon: Sigma, group: 'people', feature: 'hrm.core', permission: 'hrm.grades.read', component: GradesScreen, tables: ['hrm.grades'] },
  { id: 'strength-report', path: '/hr/strength-report', labelKey: 'nav.strengthReport', icon: Users, group: 'people', feature: 'hrm.core', permission: 'hrm.positions.read', component: StrengthScreen },
  { id: 'position-chart', path: '/hr/position-chart', labelKey: 'nav.positionChart', icon: GitFork, group: 'people', feature: 'hrm.core', permission: 'hrm.positions.read', component: PositionChartScreen },
  { id: 'attendance', path: '/time/attendance/*', labelKey: 'nav.attendance', icon: Clock, feature: 'hrm.core', permission: 'hrm.attendance_days.read', comesWith: 'S1.29' },
  // S1.30a (FR-HRM-ATT-11, ATT-14; slice S1.30 Build item 4): the more specific routes win over the attendance placeholder above, which S1.30b replaces.
  { id: 'attendance-exceptions', path: '/time/exceptions', labelKey: 'nav.exceptions', icon: AlertTriangle, group: 'time', feature: 'hrm.core', permission: 'hrm.attendance_exceptions.read', component: ExceptionsScreen },
  // S1.30b (FR-HRM-ATT-18, ATT-19, SSP-02, RPT-05): live attendance, reports and the team view.
  { id: 'attendance-dashboard', path: '/time/dashboard', labelKey: 'nav.liveAttendance', icon: Activity, group: 'time', feature: 'hrm.core', permission: 'hrm.attendance_dashboard.read', component: DashboardScreen },
  { id: 'attendance-team', path: '/time/team', labelKey: 'nav.teamAttendance', icon: UsersRound, group: 'time', feature: 'hrm.core', permission: 'hrm.attendance_dashboard.read', component: TeamScreen },
  { id: 'attendance-reports', path: '/time/reports', labelKey: 'nav.attendanceReports', icon: BarChart3, group: 'time', feature: 'hrm.core', permission: 'hrm.attendance_reports.read', component: ReportsScreen },
  // S1.31 (FR-XM-26, FR-HRM-ATT-17, ATT-21, GHR-04): the lock console and the adjustments of locked days.
  { id: 'attendance-periods', path: '/time/periods/*', labelKey: 'nav.attendancePeriods', icon: Lock, group: 'time', feature: 'hrm.core', permission: 'hrm.attendance_periods.read', component: PeriodsScreen },
  { id: 'attendance-adjustments', path: '/time/adjustments/*', labelKey: 'nav.attendanceAdjustments', icon: FilePen, group: 'time', feature: 'hrm.core', permission: 'hrm.attendance_adjustments.read', component: AdjustmentsScreen },
  { id: 'attendance-requests', path: '/time/requests/*', labelKey: 'nav.attendanceRequests', icon: ClipboardEdit, group: 'time', feature: 'hrm.core', permission: 'hrm.regularization_requests.read', component: RequestsScreen },
  { id: 'punch', path: '/time/punch', labelKey: 'nav.punch', icon: Clock, group: 'time', feature: 'hrm.core', permission: 'hrm.attendance.punch', component: PunchScreen },
  { id: 'my-locations', path: '/me/locations', labelKey: 'nav.myLocations', icon: MapPin, group: 'people', feature: 'hrm.core', permission: 'hrm.attendance.punch', component: MyLocationsScreen },
  { id: 'kiosk', path: '/time/kiosk', labelKey: 'nav.kiosk', icon: MonitorSmartphone, group: 'time', feature: 'hrm.core', permission: 'hrm.attendance.kiosk', component: KioskScreen },
  { id: 'qr', path: '/time/qr', labelKey: 'nav.qr', icon: QrCode, group: 'time', feature: 'hrm.core', permission: 'hrm.attendance.qr_display', component: QrScreen },
  { id: 'devices', path: '/time/devices', labelKey: 'nav.devices', icon: Router, group: 'time', feature: 'hrm.core', permission: 'hrm.attendance_devices.read', component: DevicesScreen },
  { id: 'sites', path: '/time/sites/*', labelKey: 'nav.sites', icon: MapPin, group: 'time', feature: 'hrm.core', permission: 'hrm.attendance_sites.read', component: SitesScreen },
  { id: 'location-map', path: '/time/map', labelKey: 'nav.locationMap', icon: MapIcon, group: 'time', feature: 'hrm.core', permission: 'hrm.location_map.read', component: LocationMapScreen },
  { id: 'location-purposes', path: '/time/location-purposes', labelKey: 'nav.locationPurposes', icon: ShieldCheck, group: 'time', feature: 'hrm.core', permission: 'hrm.location_purposes.read', component: LocationPurposesScreen },
  { id: 'location-notices', path: '/time/location-notices', labelKey: 'nav.locationNotices', icon: Megaphone, group: 'time', feature: 'hrm.core', permission: 'hrm.location_notices.read', component: LocationNoticesScreen },
  { id: 'shifts', path: '/time/shifts/*', labelKey: 'nav.shifts', icon: Timer, group: 'time', feature: 'hrm.core', permission: 'hrm.shifts.read', component: ShiftsScreen, tables: ['hrm.shifts'] },
  { id: 'rosters', path: '/time/rosters/*', labelKey: 'nav.rosters', icon: LayoutGrid, group: 'time', feature: 'hrm.core', permission: 'hrm.rosters.read', component: RostersScreen, tables: ['hrm.rosters'] },
  { id: 'optional-holidays', path: '/time/optional-holidays', labelKey: 'nav.optionalHolidays', icon: SunMoon, group: 'time', feature: 'hrm.core', permission: 'hrm.holidays.read', component: OptionalHolidaysScreen },
  { id: 'leave', path: '/time/leave/*', labelKey: 'nav.leave', icon: CalendarDays, group: 'time', feature: 'hrm.core', permission: 'hrm.leave_requests.read', component: LeaveScreen },
  { id: 'leave-team', path: '/time/leave-team', labelKey: 'nav.leaveTeam', icon: UsersRound, group: 'time', feature: 'hrm.core', permission: 'hrm.leave_requests.read', component: LeaveTeamScreen },
  // S1.33b (FR-HRM-LVE-01, -03, -10, -11, -14): HR's leave screens; each needs the permission to read what it shows.
  { id: 'leave-types', path: '/time/leave-admin/types', labelKey: 'nav.leaveTypes', icon: ListChecks, group: 'time', feature: 'hrm.core', permission: 'hrm.leave_types.update', component: LeaveTypesScreen },
  // S1.73b (FR-HRM-LVE-09): blackout periods and the most people of one team on leave on one day.
  { id: 'leave-restrictions', path: '/time/leave-admin/restrictions', labelKey: 'nav.leaveRestrictions', icon: Lock, group: 'time', feature: 'hrm.core', permission: 'hrm.leave_restrictions.update', component: LeaveRestrictionsScreen },
  { id: 'leave-rules', path: '/time/leave-admin/rules', labelKey: 'nav.leaveRules', icon: BookOpen, group: 'time', feature: 'hrm.core', permission: 'hrm.leave_types.update', component: LeaveRulesScreen },
  { id: 'leave-ledger', path: '/time/leave-admin/ledger', labelKey: 'nav.leaveLedger', icon: ScrollText, group: 'time', feature: 'hrm.core', permission: 'hrm.leave_ledger.post', component: LeaveLedgerScreen },
  { id: 'leave-year-end', path: '/time/leave-admin/year-end', labelKey: 'nav.leaveYearEnd', icon: CalendarCheck, group: 'time', feature: 'hrm.core', permission: 'hrm.leave_year_end_runs.read', component: LeaveYearEndScreen },
  { id: 'leave-reports', path: '/time/leave-admin/reports', labelKey: 'nav.leaveReports', icon: BarChart3, group: 'time', feature: 'hrm.core', permission: 'hrm.leave_reports.read', component: LeaveReportsScreen },
  // S1.23a (FR-HRM-POL-02, -03; ruling Q1): HR administrators manage policies; both entries need the permission to read policies.
  { id: 'policies', path: '/hr/policies/*', labelKey: 'nav.policies', icon: ScrollText, group: 'people', feature: 'hrm.core', permission: 'hrm.policies.read', component: PoliciesScreen },
  { id: 'policy-resolution', path: '/hr/policy-resolution', labelKey: 'nav.policyResolution', icon: FileSearch, group: 'people', feature: 'hrm.core', permission: 'hrm.policies.read', component: ResolutionScreen },
  // S1.34a (FR-HRM-PAY-01, FR-HRM-PAY-38): the more specific routes win over the placeholder below, which S1.35 replaces.
  { id: 'pay-groups', path: '/payroll/pay-groups/*', labelKey: 'nav.payGroups', icon: UsersRound, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.pay_groups.read', component: PayGroupsScreen, tables: ['hrm.pay_groups'] },
  { id: 'pay-calendar', path: '/payroll/calendar', labelKey: 'nav.payCalendar', icon: CalendarRange, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.pay_periods.read', component: PayCalendarScreen },
  // S1.42 (FR-HRM-EXP-01 to -03, -05): claims, payments and the master data behind them; the more specific routes win over the placeholder below.
  { id: 'expenses', path: '/expenses/*', labelKey: 'nav.expenses', icon: Receipt, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.expense_claims.read', component: ExpensesScreen, tables: ['hrm.expense_claims'] },
  { id: 'expense-payments', path: '/expenses/finance', labelKey: 'nav.expenseFinance', icon: Banknote, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.expense_claims.read', component: ExpenseFinanceScreen },
  { id: 'expense-categories', path: '/payroll/expense-categories/*', labelKey: 'nav.expenseCategories', icon: Tags, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.expense_categories.update', component: ExpenseCategoriesScreen, tables: ['hrm.expense_categories'] },
  { id: 'exchange-rates', path: '/payroll/exchange-rates/*', labelKey: 'nav.exchangeRates', icon: ArrowLeftRight, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.exchange_rates.update', component: ExchangeRatesScreen, tables: ['hrm.exchange_rates'] },
  // S1.50a (FR-HRM-LND-01 to LND-03, GHR-09): learning; each entry needs the read permission of what it shows.
  { id: 'learning-catalogue', path: '/learning/catalogue', labelKey: 'nav.learningCatalogue', icon: GraduationCap, group: 'people', feature: 'hrm.learning', permission: 'hrm.courses.read', component: LearningCatalogueScreen },
  { id: 'learning-my', path: '/learning/my', labelKey: 'nav.myLearning', icon: BookOpen, group: 'people', feature: 'hrm.learning', permission: 'hrm.learning_records.read', component: MyLearningScreen },
  { id: 'learning-team', path: '/learning/team', labelKey: 'nav.learningTeam', icon: UsersRound, group: 'people', feature: 'hrm.learning', permission: 'hrm.session_enrollments.read', component: LearningTeamScreen },
  { id: 'learning-sessions', path: '/learning/sessions/*', labelKey: 'nav.learningSessions', icon: CalendarRange, group: 'people', feature: 'hrm.learning', permission: 'hrm.course_sessions.read', component: LearningSessionsScreen },
  // S1.50b (FR-HRM-LND-04 to LND-07): required training, certifications and learning reports.
  { id: 'learning-compliance', path: '/learning/compliance', labelKey: 'nav.learningCompliance', icon: ShieldCheck, group: 'people', feature: 'hrm.learning', permission: 'hrm.training_requirements.read', component: TrainingComplianceScreen },
  // The approvals inbox links an enrolment to /learning/enrolments/<id>: it opens the person's learning (a link target only, not in the menu).
  { id: 'learning-enrolment', path: '/learning/enrolments/*', labelKey: 'nav.myLearning', icon: GraduationCap, feature: 'hrm.learning', permission: 'hrm.learning_records.read', component: MyLearningScreen },
  { id: 'learning-courses', path: '/learning/courses/*', labelKey: 'nav.courses', icon: ListChecks, group: 'people', feature: 'hrm.learning', permission: 'hrm.courses.create', component: LearningCoursesScreen },
  // S1.49a (FR-HRM-PRF-01, FR-HRM-PRF-02): performance; each entry needs the read permission of what it shows. The approvals inbox links a goal to /performance/goals/<id>.
  { id: 'performance-cycles', path: '/performance/cycles/*', labelKey: 'nav.performanceCycles', icon: CalendarClock, group: 'people', feature: 'hrm.performance', permission: 'hrm.review_cycles.read', component: PerformanceCyclesScreen },
  { id: 'performance-goals', path: '/performance/goals/*', labelKey: 'nav.myGoals', icon: Target, group: 'people', feature: 'hrm.performance', permission: 'hrm.goals.read', component: PerformanceGoalsScreen },
  { id: 'performance-team', path: '/performance/team', labelKey: 'nav.teamGoals', icon: UsersRound, group: 'people', feature: 'hrm.performance', permission: 'hrm.goals.read', component: PerformanceTeamScreen },
  { id: 'performance-tree', path: '/performance/tree', labelKey: 'nav.goalTree', icon: ListTree, group: 'people', feature: 'hrm.performance', permission: 'hrm.goals.read', component: PerformanceTreeScreen },
  // S1.49b (FR-HRM-PRF-04, FR-HRM-PRF-09, GHR-02): reviews; the approvals inbox links a review sign-off to /performance/reviews/<participant id>.
  { id: 'performance-reviews', path: '/performance/reviews/*', labelKey: 'nav.reviews', icon: ClipboardCheck, group: 'people', feature: 'hrm.performance', permission: 'hrm.review_participants.read', component: ReviewsScreen },
  // S1.48b (FR-HRM-PRF-03, FR-HRM-ONB-12): a person's reviews, and HR's forms with the builder.
  { id: 'forms', path: '/people/forms/*', labelKey: 'nav.forms', icon: ClipboardEdit, group: 'people', feature: 'hrm.performance', permission: 'hrm.form_responses.respond', component: FormsScreen },
  // S1.41 (FR-HRM-LON-01 to -03, -05, -07): the more specific routes win over the placeholder below.
  { id: 'compliance', path: '/payroll/compliance/*', labelKey: 'nav.compliance', icon: CalendarClock, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.compliance_tasks.read', component: ComplianceScreen },
  { id: 'contributions', path: '/payroll/contributions', labelKey: 'nav.contributions', icon: Sigma, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.pay.results.read', component: ContributionsScreen }, // S1.37b
  { id: 'what-if', path: '/payroll/what-if', labelKey: 'nav.whatIf', icon: GitCompare, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.pay.simulate', component: WhatIfScreen }, // S1.75a
  // S1.54d (FR-HRM-PAY-17 to -20): company-level funds (never an employee deduction), and tax elections with the recorded taxpayer class.
  { id: 'company-funds', path: '/payroll/company-funds', labelKey: 'nav.companyFunds', icon: Sigma, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.company_contributions.read', component: CompanyFundsScreen },
  { id: 'tax-elections', path: '/payroll/tax-elections', labelKey: 'nav.taxElections', icon: FileText, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.tax_elections.read', component: TaxElectionsScreen },
  { id: 'loans', path: '/payroll/loans/*', labelKey: 'nav.loans', icon: HandCoins, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.loans.read', component: LoansScreen, tables: ['hrm.loans'] },
  { id: 'loan-types', path: '/payroll/loan-types/*', labelKey: 'nav.loanTypes', icon: ListChecks, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.loan_types.update', component: LoanTypesScreen, tables: ['hrm.loan_types'] },
  { id: 'loan-reports', path: '/payroll/loan-reports', labelKey: 'nav.loanReports', icon: BarChart3, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.loan_reports.read', component: LoanReportsScreen },
  // S1.36b (FR-HRM-PAY-19 to PAY-22): the employee's tax declarations and payroll's income tax screen; the approval of a declaration links to /payroll/tax/declarations/<id>.
  { id: 'my-tax', path: '/me/tax', labelKey: 'nav.myTax', icon: FileText, group: 'people', feature: 'hrm.payroll', permission: 'hrm.tax_declarations.declare', component: MyTaxScreen },
  { id: 'tax', path: '/payroll/tax/*', labelKey: 'nav.tax', icon: Landmark, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.tax_declarations.read', component: TaxScreen },
  { id: 'my-payslips', path: '/me/payslips', labelKey: 'nav.myPayslips', icon: Receipt, group: 'people', feature: 'hrm.payroll', permission: 'hrm.pay_results.read', component: MyPayslipsScreen },
  { id: 'payroll-reports', path: '/payroll/reports', labelKey: 'nav.payrollReports', icon: BarChart3, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.pay_reports.read', component: PayrollReportsScreen },
  { id: 'run-payslips', path: '/payroll/runs/:id/payslips', labelKey: 'nav.payroll', icon: Wallet, feature: 'hrm.payroll', permission: 'hrm.pay.payslip.read_all', component: RunPayslipsScreen },
  // S1.45 (FR-XM-27): the payroll journal export; the more specific route wins over the placeholder below.
  { id: 'journals', path: '/payroll/journals/*', labelKey: 'nav.journals', icon: BookOpen, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.pay.journal.read', component: JournalsScreen, tables: ['itg.account_mappings'] },
  // S1.44a (FR-HRM-CMP-02): increment cycles.
  { id: 'increments', path: '/payroll/increments', labelKey: 'nav.increments', icon: TrendingUp, group: 'payroll', feature: 'hrm.core', permission: 'hrm.increment_cycles.read', component: IncrementsScreen },
  // S1.62a (FR-HRM-PAY-35): the parallel-run comparison.
  { id: 'parallel', path: '/payroll/parallel', labelKey: 'nav.parallel', icon: GitCompare, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.parallel_runs.read', component: ParallelScreen, tables: [] },
  // S1.44a (FR-HRM-CMP-05, CMP-03): benefits, my benefits, the allowances report.
  { id: 'benefits', path: '/payroll/benefits', labelKey: 'nav.benefits', icon: HeartPulse, group: 'payroll', feature: 'hrm.core', permission: 'hrm.benefit_plans.read', component: BenefitsScreen },
  { id: 'allowances', path: '/payroll/allowances', labelKey: 'nav.allowances', icon: Gift, group: 'payroll', feature: 'hrm.core', permission: 'hrm.comp.allowances.read', component: AllowancesScreen },
  { id: 'my-benefits', path: '/me/benefits', labelKey: 'nav.myBenefits', icon: HeartPulse, group: 'people', feature: 'hrm.core', permission: 'hrm.benefit_enrollments.read', component: MyBenefitsScreen },
  // S1.44b (FR-HRM-CMP-04, CMP-06, CMP-07): the provident fund, liabilities and total rewards, and a person's own fund and rewards.
  { id: 'fund', path: '/payroll/fund', labelKey: 'nav.fund', icon: Landmark, group: 'payroll', feature: 'hrm.core', permission: 'hrm.provident_fund_accounts.read', component: FundScreen },
  { id: 'liabilities', path: '/payroll/liabilities', labelKey: 'nav.liabilities', icon: Sigma, group: 'payroll', feature: 'hrm.core', permission: 'hrm.liability_accruals.read', component: LiabilitiesScreen },
  { id: 'rewards', path: '/payroll/rewards', labelKey: 'nav.rewards', icon: Gift, group: 'payroll', feature: 'hrm.core', permission: 'hrm.comp.rewards.read', component: RewardsScreen },
  { id: 'my-fund', path: '/me/fund', labelKey: 'nav.myFund', icon: Landmark, group: 'people', feature: 'hrm.core', permission: 'hrm.provident_fund_accounts.read', component: MyFundScreen },
  { id: 'my-rewards', path: '/me/rewards', labelKey: 'nav.myRewards', icon: Gift, group: 'people', feature: 'hrm.core', permission: 'hrm.comp.rewards.read', component: MyRewardsScreen },
  { id: 'off-cycle', path: '/payroll/off-cycle', labelKey: 'nav.offCycle', icon: Wallet, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.pay_runs.read', component: OffCycleScreen }, // S1.39b
  { id: 'settlements', path: '/payroll/settlements/*', labelKey: 'nav.settlements', icon: Wallet, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.settlement.manage', component: SettlementsScreen }, // S1.43
  { id: 'my-settlement', path: '/me/settlement', labelKey: 'nav.mySettlement', icon: FileText, group: 'people', feature: 'hrm.payroll', permission: 'hrm.settlement.acknowledge', component: MySettlementScreen }, // S1.43
  { id: 'run-payments', path: '/payroll/runs/:id/payments', labelKey: 'nav.payroll', icon: Wallet, feature: 'hrm.payroll', permission: 'hrm.payment_batches.read', component: RunPaymentsScreen },
  { id: 'payment-batch', path: '/payroll/payment-batches/:id', labelKey: 'nav.payroll', icon: Wallet, feature: 'hrm.payroll', permission: 'hrm.payment_batches.read', component: PaymentBatchScreen },
  { id: 'payments-failed', path: '/payroll/payments/failed', labelKey: 'nav.payroll', icon: Wallet, feature: 'hrm.payroll', permission: 'hrm.payment_batches.read', component: FailedPaymentsScreen },
  // S1.67c (FR-HRM-TFA-01 to -70): field tasks. The task page and the forms are reached by links (the server answers who may see a task); the licence key is hrm.tasks (R-990).
  { id: 'helpdesk', path: '/helpdesk', labelKey: 'nav.helpdesk', icon: LifeBuoy, group: 'people', feature: 'hrm.relations', permission: 'hrm.helpdesk.read_own', component: HelpdeskScreen },
  { id: 'helpdesk-queue', path: '/helpdesk/queue', labelKey: 'nav.helpdeskQueue', icon: LifeBuoy, group: 'people', feature: 'hrm.relations', permission: 'hrm.helpdesk.agent', orPermissions: ['hrm.helpdesk.manage'], component: HelpdeskQueueScreen },
  { id: 'helpdesk-ticket', path: '/helpdesk/:id', labelKey: 'nav.helpdesk', icon: LifeBuoy, feature: 'hrm.relations', permission: 'hrm.helpdesk.read_own', orPermissions: ['hrm.helpdesk.agent', 'hrm.helpdesk.manage'], component: HelpdeskTicketScreen },
  { id: 'my-field-tasks', path: '/tasks/mine', labelKey: 'nav.myFieldTasks', icon: ClipboardList, group: 'people', feature: 'hrm.tasks', permission: 'hrm.tasks.update', component: MyFieldTasksScreen },
  { id: 'tasks', path: '/tasks', labelKey: 'nav.tasks', icon: ClipboardCheck, group: 'people', feature: 'hrm.tasks', permission: 'hrm.tasks.read', component: TasksScreen },
  { id: 'task-new', path: '/tasks/new', labelKey: 'nav.tasks', icon: ClipboardCheck, feature: 'hrm.tasks', permission: 'hrm.tasks.create', component: TaskFormScreen },
  { id: 'task-edit', path: '/tasks/:id/edit', labelKey: 'nav.tasks', icon: ClipboardCheck, feature: 'hrm.tasks', permission: 'hrm.tasks.create', component: TaskFormScreen },
  { id: 'task-assign', path: '/tasks/:id/assign', labelKey: 'nav.tasks', icon: ClipboardCheck, feature: 'hrm.tasks', permission: 'hrm.tasks.assign', component: TaskAssignScreen },
  { id: 'task-map', path: '/tasks/map', labelKey: 'nav.taskMap', icon: MapIcon, group: 'people', feature: 'hrm.tasks', permission: 'hrm.tasks.map', orPermissions: ['hrm.tasks.map_executive'], component: TaskMapScreen },
  { id: 'task-reports', path: '/tasks/reports', labelKey: 'nav.taskReports', icon: BarChart3, group: 'people', feature: 'hrm.tasks', permission: 'hrm.tasks.reports.read', component: TaskReportsScreen },
  { id: 'task-setup', path: '/tasks/setup', labelKey: 'nav.taskSetup', icon: ClipboardEdit, group: 'people', feature: 'hrm.tasks', permission: 'hrm.task_types.manage', orPermissions: ['hrm.task_templates.manage'], component: TaskSetupScreen },
  { id: 'task-page', path: '/tasks/:id', labelKey: 'nav.tasks', icon: ClipboardCheck, feature: 'hrm.tasks', component: TaskPageScreen },
  { id: 'payroll', path: '/payroll/runs/*', labelKey: 'nav.payroll', icon: Wallet, group: 'payroll', feature: 'hrm.payroll', permission: 'hrm.pay_runs.read', component: PayRunsScreen, tables: ['hrm.pay_runs'] },
];
