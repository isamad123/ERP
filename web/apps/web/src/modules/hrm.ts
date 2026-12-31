// Screens of the HR web module, declared now so the menu follows the licence and the person's permissions (product owner
// ruling 2026-11-21: People, Time and Payroll show now and open "not available yet" until their slices build them).
// Features are D-24 keys of the licence; permissions are the read permission of each area's main table.
import { lazy, type ComponentType } from 'react';
import menu from '../../../../../src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/menu.json';
import { declareScreens, type ScreenComponents } from './declare';
import { withOwnDates } from './hrm/portal-dates';
import { registerApprovalCard } from './kernel/approval-cards';
import { registerHomeWidget } from './home-widgets';

// S1.23a: the policy framework's screens (policies with versions and assignments; "Which policy applies?"), loaded with their routes.
const PoliciesScreen = lazy(() => import('./hr/policies'));
const ResolutionScreen = lazy(() => import('./hr/policy-resolution'));

// S1.27a: attendance capture screens, loaded with their routes.
const PunchScreen = lazy(() => import('./hrm/attendance-punch'));
// G25: the planned shifts of the coming days, loaded with its route.
const MyShiftsScreen = lazy(() => import('./hrm/shifts-mine'));
const KioskScreen = lazy(() => import('./hrm/attendance-kiosk'));
const QrScreen = lazy(() => import('./hrm/attendance-qr'));
// S1.27b: devices, device users, unmapped punches and the punch log, loaded with its route.
const DevicesScreen = lazy(() => import('./hrm/devices'));
// S1.64a: attendance sites, their geo-fences and who they apply to, loaded with its route.
const SitesScreen = lazy(() => import('./hrm/sites'));
// S1.64c: the attendance map with the evidence of a punch, the employee's own locations, the purpose register and the location notices, loaded with their routes.
const LocationMapScreen = lazy(() => import('./hrm/location-map'));
// S1.81a (CR-199 Part A): the stops of an assigned person's day, and who is assigned.
const FieldJourneysScreen = lazy(() => import('./hrm/location-journeys'));
const MyLocationsScreen = lazy(() => import('./hrm/my-locations'));
// S1.81d (CR-199 Part B3): the work trails.
const FieldDutyScreen = lazy(() => import('./hrm/tasks-field-duty'));
const TrailsScreen = lazy(() => import('./hrm/trails'));
const MyTrailsScreen = lazy(() => import('./hrm/my-trails'));
const LocationPurposesScreen = lazy(() => import('./hrm/location-purposes'));
const LocationNoticesScreen = lazy(() => import('./hrm/location-notices'));
// S1.28b: shifts (engine), the roster grid and the optional holidays with the shift of a day, loaded with their routes.
const ShiftsScreen = lazy(() => import('./hrm/shifts'));
const RostersScreen = lazy(() => import('./hrm/rosters'));
const OptionalHolidaysScreen = lazy(() => import('./hrm/optional-holidays'));
// S1.89a (FR-HRM-ATT-10, -12, -13): a person's days with why, overtime and late or early deductions.
const AttendanceDaysScreen = lazy(() => import('./hrm/attendance-days'));
const OvertimeScreen = lazy(() => import('./hrm/attendance-overtime'));
const PenaltiesScreen = lazy(() => import('./hrm/attendance-penalties'));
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
const InternalJobsScreen = lazy(() => import('./recruitment/self-jobs')); // S1.95 (FR-HRM-REC-15)
const MyDelegationScreen = lazy(() => import('./hrm/me-delegation'));
registerHomeWidget({ id: 'birthdays', permission: 'hrm.employments.read', component: lazy(() => import('./hrm/employee-birthdays').then((m) => ({ default: m.Birthdays }))) });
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
// S1.72f (FR-HRM-ERL-06, -07, NTF-13): announcements, polls and surveys; each list screen also opens the address a notice links to.
const AnnouncementsScreen = lazy(() => import('./hrm/announcements'));
const PollsScreen = lazy(() => import('./hrm/polls'));
const SurveysScreen = lazy(() => import('./hrm/surveys'));
// S1.89b (FR-HRM-AST-01, -06; FR-ADM-SEC-06, FR-HRM-PRV-04, FR-HRM-EMP-19): the asset register, one's own company things, the privacy requests with their approval card, and the copy of one's own data.
const AssetsScreen = lazy(() => import('./hrm/assets'));
const MyAssetsScreen = lazy(() => import('./hrm/assets-mine'));
const PrivacyScreen = lazy(() => import('./hrm/privacy'));
const MyDataScreen = lazy(() => import('./hrm/privacy-mine'));
const MyPhonesScreen = lazy(() => import('./admin/phones-mine')); // S1.99 (FR-KRN-SYN-01)
const PrivacyApprovalCard = lazy(() => import('./hrm/privacy-approval-card'));
registerApprovalCard('hrm.privacy_request', PrivacyApprovalCard);
registerApprovalCard('hrm.erasure_approval', PrivacyApprovalCard);
const DirectoryScreen = lazy(() => import('./hrm/directory'));
const HelpdeskScreen = lazy(() => import('./hrm/helpdesk'));
const HelpdeskQueueScreen = lazy(() => import('./hrm/helpdesk-queue'));
const HelpdeskTicketScreen = lazy(() => import('./hrm/helpdesk-ticket'));
// S1.72e (FR-HRM-ERL-01 to -03, BR-14): a person's own grievances with the door to the case work list, the list, one case, and the kinds of case with their editor, loaded with their routes.
const MyCasesScreen = lazy(() => import('./hrm/my-cases'));
const CasesScreen = lazy(() => import('./hrm/cases'));
const CasePageScreen = lazy(() => import('./hrm/case-page'));
const CaseTypesScreen = lazy(() => import('./hrm/case-types'));
const CaseTypeScreen = lazy(() => import('./hrm/case-types').then((m) => ({ default: m.CaseTypeScreen })));
const MyFieldTasksScreen = lazy(() => import('./hrm/tasks-mine'));
const TasksScreen = lazy(() => import('./hrm/tasks-manage'));
const TaskFormScreen = lazy(() => import('./hrm/task-form'));
const TaskAssignScreen = lazy(() => import('./hrm/task-assign'));
const TaskPageScreen = lazy(() => import('./hrm/task-page'));
const TaskSetupScreen = lazy(() => import('./hrm/task-setup'));
const TaskMapScreen = lazy(() => import('./hrm/task-map'));
const TaskReportsScreen = lazy(() => import('./hrm/task-reports'));
registerHomeWidget({ id: 'my-field-tasks', permission: 'hrm.tasks.update', component: lazy(() => import('./hrm/tasks-widgets').then((m) => ({ default: m.MyTasksWidget }))) });
registerApprovalCard('hrm.bulk_update', lazy(() => import('./hr/employee-bulk-card')));
registerApprovalCard('hrm.bulk_update_rollback', lazy(() => import('./hr/employee-bulk-card')));
registerApprovalCard('hrm.review_signoff', lazy(() => import('./hrm/reviews-approval-card')));
registerApprovalCard('hrm.overtime', lazy(() => import('./hrm/attendance-overtime-card')));
registerApprovalCard('hrm.probation_review', lazy(() => import('./hrm/probations-approval-card'))); // G30
registerApprovalCard('hrm.change_request', lazy(() => import('./hr/employee-photo-card'))); // G3, B11
registerApprovalCard('hrm.task_review', lazy(() => import('./hrm/task-approval-card')));
// S1.33a: the approvals inbox shows this card under the fields of a leave request or a leave cancellation (lazy, so the shell does not grow).
const LeaveApprovalCard = lazy(() => import('./hrm/leave-approval-card'));
registerApprovalCard('hrm.leave_request', LeaveApprovalCard);
registerApprovalCard('hrm.change_request', lazy(() => import('./hrm/proof-files-change-card'))); // G14: the proof to open before deciding
registerApprovalCard('hrm.leave_cancellation', LeaveApprovalCard);
// S1.34a: the pay groups (made by the engine) and the payroll calendar with its readiness list, loaded with their routes.
const PayGroupsScreen = lazy(() => import('./payroll/pay-groups'));
const PayCalendarScreen = lazy(() => import('./payroll/calendar'));
const PayCompaniesScreen = lazy(() => import('./payroll/pay-companies')); // S1.75b: every company's payroll on one screen
// S1.86: pay components, salary structures and one-time pay inputs, loaded with their routes.
const SalaryComponentsScreen = lazy(() => import('./payroll/salary-components'));
const SalaryBandsScreen = lazy(() => import('./payroll/salary-bands')); // S1.97 (FR-HRM-CMP-01)
const SalaryStructuresScreen = lazy(() => import('./payroll/salary-structures'));
const PayInputsScreen = lazy(() => import('./payroll/salary-inputs'));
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
const LeaverScreen = lazy(() => import('./payroll/payslips-leaver')); // G24: the page of somebody who left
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
// S1.75d: travel requests with their approval card, and corporate card statements.
const TripsScreen = lazy(() => import('./hrm/trips'));
const CardStatementsScreen = lazy(() => import('./hrm/card-statements'));
registerApprovalCard('hrm.travel_request', lazy(() => import('./hrm/trip-approval-card')));
// S1.90: project timesheets (my week, sent weeks, reports, projects) and the week in the approvals inbox.
const TimesheetsScreen = lazy(() => import('./hrm/timesheets'));
registerApprovalCard('hrm.timesheet', lazy(() => import('./hrm/timesheets-approval-card')));
// S1.73e: calibration with the 9-box grid, feedback, one-on-ones, improvement plans, headcount plans and succession, loaded with their routes.
const CalibrationScreen = lazy(() => import('./hrm/calibration'));
const FeedbackScreen = lazy(() => import('./hrm/feedback'));
const CheckInsScreen = lazy(() => import('./hrm/check-ins'));
const ImprovementPlansScreen = lazy(() => import('./hrm/improvement-plans'));
const HeadcountPlansScreen = lazy(() => import('./hrm/headcount-plans'));
const SuccessionScreen = lazy(() => import('./hrm/succession'));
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

/** The components of the screens the server declares for this module (its Access/menu.json), by screen id. */
export const hrmComponents: ScreenComponents = {
  // S1.21a (FR-HRM-EMP-01 to -07; slice S1.21 Build items 1 to 5, ruling Q1): the employee list (hire form and profile under it) and the person's own unfinished hires.
  employees: EmployeesScreen,
  // S1.51b (FR-HRM-RPT-01, RPT-02, RPT-04): the HR dashboard and the standard HR reports; the reports screen also routes /people/reports/:code (the runner).
  'hr-dashboard': HrDashboardScreen,
  // S1.69c (FR-HRM-WSP-27 to -33): the executive dashboard; /people/executive/definitions explains every figure.
  executive: ExecutiveScreen,
  'hr-reports': HrReportsScreen,
  'mobile-reports': MobileReportsScreen,
  'unfinished-hires': UnfinishedHiresScreen,
  // S1.21b (FR-HRM-EMP-07, -18; slice S1.21 Build items 9 and 10, ruling Q1): importing employees and the possible duplicates to review.
  'import-employees': ImportEmployeesScreen,
  'possible-duplicates': DuplicatesScreen,
  // S1.22b (FR-HRM-POS-01 to -04, -06; ruling Q1): the People group; each entry needs the permission to read its main table.
  // S1.24a (FR-HRM-DOC-01 to DOC-03; slice S1.24 Build items 2 to 4, ruling Q1, Q5): HR's vault and the employee's own page.
  documents: DocumentsScreen,
  // S1.25a (FR-HRM-ONB-01, ONB-04; slice S1.25 Build items 1 to 3, ruling Q1): HR's checklists and templates, and "My checklist tasks" for every owner.
  onboarding: OnboardingScreen,
  'checklist-templates': ChecklistTemplatesScreen,
  'my-tasks': MyTasksScreen,
  // S1.73b (FR-HRM-ONB-02, ONB-10): the new hire's tasks before day one and the buddy's new colleagues; reached by the notification link and from My checklist tasks (no menu entry of its own).
  preboarding: PreboardingScreen,
  // S1.25b (FR-HRM-ONB-03, -12, -13, -14): the employee's resignation (under Me), HR's separations with the clearance, the alumni and the probation reviews; the detail page is /people/separations/:id.
  resign: ResignScreen,
  separations: SeparationsScreen,
  alumni: AlumniScreen,
  probations: ProbationsScreen,
  // S1.26a: the employee portal under Me.
  'my-profile': MyProfileScreen,
  'my-requests': MyRequestsScreen,
  'internal-jobs': InternalJobsScreen,
  'my-delegation': MyDelegationScreen,
  'my-team': ManagerScreen,
  'hr-workspace': HrWorkspaceScreen,
  'payroll-workspace': PayrollWorkspaceScreen,
  'my-documents': MyDocumentsScreen,
  // S1.24b (FR-HRM-DOC-04, DOC-05, DOC-07; slice S1.24 Build items 5 to 8): HR's letters and the employee's page of letters to acknowledge.
  letters: LettersScreen,
  'my-letters': MyLettersScreen,
  // S1.24c (FR-HRM-DOC-06; slice S1.24 Build items 9 and 10): HR publishes policies to an audience and sees who accepted.
  publications: PublicationsScreen,
  // S1.66a (REC-01, REC-02): recruitment.
  recruitment: RecruitmentScreen,
  // S1.66b (REC-06, REC-07, BR-13): my interviews and scorecards.
  'my-interviews': MyInterviewsScreen,
  positions: PositionsScreen,
  headcount: BudgetsScreen,
  grades: GradesScreen,
  'strength-report': StrengthScreen,
  'position-chart': PositionChartScreen,
  // S1.30a (FR-HRM-ATT-11, ATT-14; slice S1.30 Build item 4): the more specific routes win over the attendance placeholder above, which S1.30b replaces.
  'attendance-exceptions': ExceptionsScreen,
  attendance: AttendanceDaysScreen,
  'attendance-overtime': OvertimeScreen,
  'attendance-penalties': PenaltiesScreen,
  // S1.30b (FR-HRM-ATT-18, ATT-19, SSP-02, RPT-05): live attendance, reports and the team view.
  'attendance-dashboard': DashboardScreen,
  'attendance-team': TeamScreen,
  'attendance-reports': ReportsScreen,
  // S1.31 (FR-XM-26, FR-HRM-ATT-17, ATT-21, GHR-04): the lock console and the adjustments of locked days.
  'attendance-periods': PeriodsScreen,
  'attendance-adjustments': AdjustmentsScreen,
  'attendance-requests': RequestsScreen,
  punch: PunchScreen,
  'my-locations': MyLocationsScreen,
  'my-shifts': MyShiftsScreen,
  kiosk: KioskScreen,
  qr: QrScreen,
  devices: DevicesScreen,
  sites: SitesScreen,
  'location-map': LocationMapScreen,
  'field-journeys': FieldJourneysScreen,
  'field-duty': FieldDutyScreen,
  trails: TrailsScreen,
  'my-trails': MyTrailsScreen,
  'location-purposes': LocationPurposesScreen,
  'location-notices': LocationNoticesScreen,
  shifts: ShiftsScreen,
  rosters: RostersScreen,
  'optional-holidays': OptionalHolidaysScreen,
  timesheets: TimesheetsScreen,
  leave: LeaveScreen,
  'leave-team': LeaveTeamScreen,
  // S1.33b (FR-HRM-LVE-01, -03, -10, -11, -14): HR's leave screens; each needs the permission to read what it shows.
  'leave-types': LeaveTypesScreen,
  // S1.73b (FR-HRM-LVE-09): blackout periods and the most people of one team on leave on one day.
  'leave-restrictions': LeaveRestrictionsScreen,
  'leave-rules': LeaveRulesScreen,
  'leave-ledger': LeaveLedgerScreen,
  'leave-year-end': LeaveYearEndScreen,
  'leave-reports': LeaveReportsScreen,
  // S1.23a (FR-HRM-POL-02, -03; ruling Q1): HR administrators manage policies; both entries need the permission to read policies.
  policies: PoliciesScreen,
  'policy-resolution': ResolutionScreen,
  // S1.34a (FR-HRM-PAY-01, FR-HRM-PAY-38): the more specific routes win over the placeholder below, which S1.35 replaces.
  'pay-groups': PayGroupsScreen,
  'pay-calendar': PayCalendarScreen,
  'pay-components': SalaryComponentsScreen, // S1.86
  'salary-structures': SalaryStructuresScreen,
  'salary-bands': SalaryBandsScreen,
  'pay-inputs': PayInputsScreen,
  'pay-companies': PayCompaniesScreen, // S1.75b
  // S1.42 (FR-HRM-EXP-01 to -03, -05): claims, payments and the master data behind them; the more specific routes win over the placeholder below.
  expenses: ExpensesScreen,
  'expense-payments': ExpenseFinanceScreen,
  trips: TripsScreen,
  'card-statements': CardStatementsScreen,
  'expense-categories': ExpenseCategoriesScreen,
  'exchange-rates': ExchangeRatesScreen,
  // S1.50a (FR-HRM-LND-01 to LND-03, GHR-09): learning; each entry needs the read permission of what it shows.
  'learning-catalogue': LearningCatalogueScreen,
  'learning-my': MyLearningScreen,
  'learning-team': LearningTeamScreen,
  'learning-sessions': LearningSessionsScreen,
  // S1.50b (FR-HRM-LND-04 to LND-07): required training, certifications and learning reports.
  'learning-compliance': TrainingComplianceScreen,
  // Approval requests linked an enrolment to /learning/enrolments/<id> before S1.74d (R-2694); notices already sent still do, so it opens the person's own learning (not in the menu).
  'learning-enrolment': MyLearningScreen,
  'learning-courses': LearningCoursesScreen,
  // S1.49a (FR-HRM-PRF-01, FR-HRM-PRF-02): performance; each entry needs the read permission of what it shows. The approvals inbox links a goal to /performance/goals/<id>.
  // S1.73e (FR-HRM-PRF-05 to PRF-08, WFP-01, WFP-02): the approvals inbox links a calibration to /performance/calibration/<id>.
  calibration: CalibrationScreen,
  feedback: FeedbackScreen,
  'check-ins': CheckInsScreen,
  'improvement-plans': ImprovementPlansScreen,
  'headcount-plans': HeadcountPlansScreen,
  succession: SuccessionScreen,
  'performance-cycles': PerformanceCyclesScreen,
  'performance-goals': PerformanceGoalsScreen,
  'performance-team': PerformanceTeamScreen,
  'performance-tree': PerformanceTreeScreen,
  // S1.49b (FR-HRM-PRF-04, FR-HRM-PRF-09, GHR-02): reviews; the approvals inbox links a review sign-off to /performance/reviews/<participant id>.
  'performance-reviews': ReviewsScreen,
  // S1.48b (FR-HRM-PRF-03, FR-HRM-ONB-12): a person's reviews, and HR's forms with the builder.
  forms: FormsScreen,
  // S1.41 (FR-HRM-LON-01 to -03, -05, -07): the more specific routes win over the placeholder below.
  compliance: ComplianceScreen,
  contributions: ContributionsScreen, // S1.37b
  'what-if': WhatIfScreen, // S1.75a
  // S1.54d (FR-HRM-PAY-17 to -20): company-level funds (never an employee deduction), and tax elections with the recorded taxpayer class.
  'company-funds': CompanyFundsScreen,
  'tax-elections': TaxElectionsScreen,
  loans: LoansScreen,
  'loan-types': LoanTypesScreen,
  'loan-reports': LoanReportsScreen,
  // S1.36b (FR-HRM-PAY-19 to PAY-22): the employee's tax declarations and payroll's income tax screen; the approval of a declaration links to /payroll/tax/declarations/<id>.
  'my-tax': MyTaxScreen,
  tax: TaxScreen,
  'my-payslips': MyPayslipsScreen,
  'payroll-reports': PayrollReportsScreen,
  'run-payslips': RunPayslipsScreen,
  // S1.45 (FR-XM-27): the payroll journal export; the more specific route wins over the placeholder below.
  journals: JournalsScreen,
  // S1.44a (FR-HRM-CMP-02): increment cycles.
  increments: IncrementsScreen,
  // S1.62a (FR-HRM-PAY-35): the parallel-run comparison.
  parallel: ParallelScreen,
  // S1.44a (FR-HRM-CMP-05, CMP-03): benefits, my benefits, the allowances report.
  benefits: BenefitsScreen,
  allowances: AllowancesScreen,
  'my-benefits': MyBenefitsScreen,
  // S1.44b (FR-HRM-CMP-04, CMP-06, CMP-07): the provident fund, liabilities and total rewards, and a person's own fund and rewards.
  fund: FundScreen,
  liabilities: LiabilitiesScreen,
  rewards: RewardsScreen,
  'my-fund': MyFundScreen,
  'my-rewards': MyRewardsScreen,
  'off-cycle': OffCycleScreen, // S1.39b
  settlements: SettlementsScreen, // S1.43
  'my-settlement': MySettlementScreen, // S1.43
  'leaver-home': LeaverScreen, // G24
  'run-payments': RunPaymentsScreen,
  'payment-batch': PaymentBatchScreen,
  'payments-failed': FailedPaymentsScreen,
  // S1.67c (FR-HRM-TFA-01 to -70): field tasks. The task page and the forms are reached by links (the server answers who may see a task); the licence key is hrm.tasks (R-990).
  // S1.72e: the case list and page have no permission of their own: the server answers who reads a case, and the menu shows everybody the same entry (R-1684).
  'my-cases': MyCasesScreen,
  cases: CasesScreen,
  'case-page': CasePageScreen,
  'case-types': CaseTypesScreen,
  'case-type': CaseTypeScreen,
  announcements: AnnouncementsScreen,
  'announcement-page': AnnouncementsScreen,
  polls: PollsScreen,
  'poll-page': PollsScreen,
  surveys: SurveysScreen,
  'survey-page': SurveysScreen,
  directory: DirectoryScreen,
  assets: AssetsScreen,
  'my-assets': MyAssetsScreen,
  privacy: PrivacyScreen,
  'my-data': MyDataScreen,
  'my-phones': MyPhonesScreen,
  helpdesk: HelpdeskScreen,
  'helpdesk-queue': HelpdeskQueueScreen,
  'helpdesk-ticket': HelpdeskTicketScreen,
  'my-field-tasks': MyFieldTasksScreen,
  tasks: TasksScreen,
  'task-new': TaskFormScreen,
  'task-edit': TaskFormScreen,
  'task-assign': TaskAssignScreen,
  'task-map': TaskMapScreen,
  'task-reports': TaskReportsScreen,
  'task-setup': TaskSetupScreen,
  'task-page': TaskPageScreen,
  payroll: PayRunsScreen,
};

// G14 (R-379): on the pages of My space every date shows the Hijri date too, when the person switched it on.
for (const screen of menu.screens) {
  const own = screen.group === 'my' ? hrmComponents[screen.id] : undefined;
  if (own) (hrmComponents as Record<string, ComponentType>)[screen.id] = withOwnDates(own);
}

/** The declarations with their components, for tests and the labels editor; the running shell gets the declarations from the server. */
export const hrmScreens = /* @__PURE__ */ declareScreens(menu.screens, hrmComponents);
