using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// R-3190 (FR-ADM-SEC-05, FR-HRM-MSEC-09, MOB-81): a customer may class any field without a class as pay. An HR file that reads an amount, a rate, a quantity or a percentage without a class and never asks the
/// field rules of its table would show it to a phone that has not passed the check of pay. So every such file stands here with the reason why it does not. <b>A new entry is a security decision</b>: ask the
/// table's field rules (<c>IFieldAccess</c>), or put the address into <c>PlainTables</c>, or show that the figure never leaves the server.
/// </summary>
public sealed partial class PlainFigureTests
{
    private const string Listed = "its addresses are on the list PlainTables, which names what they leave out (R-3202)";
    private const string Asks = "its addresses ask the check of pay by their own design (PayGateTests)";
    private const string Works = "works with the figure or stores it; what it answers does not hold it";

    private const string Place = "a place, a distance or an accuracy in degrees or metres: no amount, rate or quantity of pay, and what locates a person has a class of the product";

    private static readonly Dictionary<string, string> Reviewed = new(StringComparer.Ordinal)
    {
        // Recruitment and the parallel run
        ["ApplicationFlow.cs"] = Listed, ["CheckServices.cs"] = Listed, ["ScorecardService.cs"] = Listed, ["RequisitionCostService.cs"] = Listed,
        ["ParallelRunService.Compare.cs"] = Listed, ["ParallelRunService.Import.cs"] = Listed, ["ParallelSignoffHandler.cs"] = Works,

        // Places
        ["FenceService.cs"] = Place,
        ["FieldDuty.cs"] = Place,
        ["FieldJourneyService.cs"] = Place,
        ["LocationExceptionService.cs"] = Place,
        ["LocationSimulator.cs"] = Place,
        ["MyAttendanceService.cs"] = Place + "; and " + Job,
        ["SiteExportReader.cs"] = Place,
        ["SiteSupport.cs"] = Place,
        ["TaskLocationCapture.cs"] = Place,
        ["TaskService.Assignment.cs"] = Place,
        ["TaskService.Insight.cs"] = Place,
        ["TaskService.Reads.cs"] = Place,
        ["TrailIngestion.cs"] = Place,
        ["TrailViews.cs"] = Place,

        // Posts, people in them and requests for more
        ["RestructureRules.cs"] = Listed, ["RestructureService.cs"] = Listed, ["JobService.cs"] = Listed, ["OrgChartService.cs"] = Listed, ["PositionService.cs"] = Listed, ["StrengthData.cs"] = Listed,
        ["StrengthReportService.cs"] = Listed, ["RequisitionService.cs"] = Listed, ["PlanningService.cs"] = Listed,
        ["EmploymentApplier.cs"] = Works,

        // Courses and goals
        ["LearningService.Enrolment.cs"] = Listed, ["LearningService.Records.cs"] = Listed, ["LearningService.Sessions.cs"] = Listed, ["TrainingService.BudgetActual.cs"] = Listed, ["TrainingService.Reports.cs"] = Listed,
        ["GoalHandler.cs"] = Works, ["PerformanceService.Goals.cs"] = Listed, ["PerformanceService.Progress.cs"] = Listed,

        // Leave in days and hours, and the time the attendance engine works with
        ["LeaveCalendarService.cs"] = Listed, ["LeaveEntitlements.cs"] = Listed, ["LeaveLedgerService.cs"] = Listed, ["LeaveRecomputeService.cs"] = Listed, ["LeaveRequestPlanner.cs"] = Listed,
        ["LeaveRequestService.cs"] = Listed, ["LeaveTransfers.cs"] = Listed, ["MyLeaveService.cs"] = Listed,
        ["EntitlementPlanner.cs"] = Works, ["LeaveExpiries.cs"] = Works, ["LeaveFeeds.cs"] = Works, ["LeaveLedgerStore.cs"] = Works, ["LeavePenaltyUsage.cs"] = Works, ["LeaveRequestHandlers.cs"] = Works, ["LeaveRequestStore.cs"] = Works,
        ["LeaveRestrictionChecker.cs"] = Works, ["LeaveYearEnd.cs"] = Works,
        ["LeaveLiabilityCalculator.cs"] = Asks,
        ["AttendanceConsequenceHandlers.cs"] = Works, ["AttendanceConsequences.cs"] = Works, ["AttendanceEngineReaders.cs"] = Works, ["AttendanceAdjustments.cs"] = Listed,

        // Pay
        ["PayPeriodRateService.cs"] = Listed, ["TaxTables.cs"] = Listed, ["TaxTableCorrection.cs"] = Listed,
        ["IncrementService.cs"] = "works the position in the band out; the ratio itself has the class salary", ["ExpenseClaimService.Lines.cs"] = Asks, ["CompanyFundService.cs"] = Asks, ["OffCycleRunService.cs"] = Asks, ["PayCompaniesService.cs"] = Asks,
        ["PaymentBatchService.cs"] = Asks, ["PayslipFiles.cs"] = Asks, ["PayRunStageService.cs"] = Asks, ["LoanChangeHandler.cs"] = Asks, ["LoanTransfers.cs"] = Asks, ["SettlementCalculators.cs"] = Asks,
        ["BankAccountPlanner.cs"] = Works, ["ExpensePayroll.cs"] = Works, ["CompensationPlanner.cs"] = Works, ["PayCalculator.cs"] = Works, ["PayInputProviders.cs"] = Works, ["PaySnapshotBuilder.cs"] = Works,
        ["OfferService.Hire.cs"] = "asks of a job only whether its department is another one; title, grade and share of working time are those HR writes (G15, R-3573)",
        ["PeriodRates.cs"] = Works, ["StatutoryTableReader.cs"] = Works, ["TaxCalculator.cs"] = Works, ["LoanApplicationHandler.cs"] = Works, ["ParallelFacts.cs"] = Works, ["RetroTrueUp.cs"] = Works,
    };

    private const string Job = "works with the job (rules, rosters, pay periods); what it answers shows neither title, grade nor pay group";
    private const string Other = "another table's title or pay group; it shows none of the job's";

    /// <summary>
    /// R-3197: the same for the words of a person's job that say what somebody earns, the title, the grade and the pay group. Files that stand in the list above with the reason <see cref="Listed"/> or
    /// <see cref="Asks"/> are judged there.
    /// </summary>
    private static readonly Dictionary<string, string> ReviewedJob = new(StringComparer.Ordinal)
    {
        ["MeService.Mobile.cs"] = "the person's own job on the start page of the phone, by design; the address is on the list PlainTables",
        ["LetterMergeFields.cs"] = "a letter states the person's job title by design; the addresses of letters are on the list PlainTables",
        ["SalaryLetterFields.cs"] = "reads only how often the pay group pays, for a letter whose salary nobody gets who may not see it (G9, R-3302)",
        ["ExecutiveIndicatorService.Sources.cs"] = "counts the people of each pay group (G33, R-3549); beside the pay totals it names the pay groups without a finished payroll, only from the smallest group up and only for who reads every amount added; never whose pay group it is",
        ["AllowanceReportService.cs"] = "reads only how the pay group rounds, to show a part of the salary as payroll will pay it (G29, R-3938)",
        ["AttendancePeriodLocks.cs"] = Job, ["PolicyResolver.cs"] = Job, ["LoanFacts.cs"] = Job, ["LoanService.cs"] = Job, ["TravelRequestService.cs"] = Job,
        ["FundTransfers.cs"] = Job, ["LiabilityService.cs"] = Job, ["MovedLiability.cs"] = Job, ["ExpensePayrollInputs.cs"] = Job, ["EarlySalaryLedger.cs"] = Job, ["PayInputService.cs"] = Job, ["PaidMonths.cs"] = Job,
        ["PayReadiness.cs"] = Job, ["TaxElectionService.cs"] = Job, ["OffCycleRunCreator.cs"] = Job, ["OffCycleRunCreator.Payments.cs"] = Job, ["BonusBatchService.cs"] = Job, ["PayGroupService.cs"] = Job,
        ["AttendanceProcessJob.cs"] = Job, ["PayCutoffReminderJob.cs"] = Job, ["PayCalendarService.cs"] = Job, // G7: whose days wait for a period, and which pay groups have people
        ["BandService.cs"] = Asks, ["TaxCertificateGenerator.cs"] = Asks, ["PayrollReportService.cs"] = Asks, ["SettlementService.cs"] = Asks,
        ["ExpenseClaimService.cs"] = Other, ["PublicationService.cs"] = Other,
    };

    private static IEnumerable<string> Sources(string folder) => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
        .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "obj" or "bin"));

    [Fact]
    public void FR_ADM_SEC_05_MOB_81_R3190_a_figure_without_a_class_is_read_past_the_field_rules_only_by_reviewed_files()
    {
        var hrm = Path.Combine(RepositoryLayout.Src, "Modules", "Hrm");
        // Every table of the module, not only those with a generated page: the costs of a requisition have none (R-3199).
        var figures = new List<(string Entity, string Property)>();
        foreach (var table in Erp.Hrm.Infrastructure.Generated.HrmResourceCatalog.All)
        {
            var entity = Erp.Hrm.Infrastructure.Generated.HrmAuditCatalog.All.SingleOrDefault(t => t.Table == table.Resource)?.EntityType;
            Assert.True(entity is not null, table.Resource + " has no entity");
            figures.AddRange(table.Fields.DesignFields.Where(f => f.FieldClass is null && !f.IsCustom && Decimal(entity!.GetProperty(f.PropertyName)?.PropertyType)).Select(f => (entity!.Name, f.PropertyName)));
        }

        static bool Decimal(Type? type) => type == typeof(decimal) || type == typeof(decimal?);

        Assert.Contains(("RequisitionCost", "Amount"), figures);
        Assert.Contains(("EmploymentAssignment", "Fte"), figures);
        Assert.Contains(("SalaryBand", "Midpoint"), figures);
        var found = Sources(hrm).Where(f => !f.EndsWith(".g.cs", StringComparison.Ordinal)).Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f)))
            .Where(f => figures.Any(x => !f.Text.Contains(x.Entity + "Access.Fields", StringComparison.Ordinal) && Regex.IsMatch(f.Text, $@"\b{x.Entity}\b", RegexOptions.CultureInvariant)
                && Regex.IsMatch(f.Text, $@"\.{x.Property}\b", RegexOptions.CultureInvariant)))
            .Select(f => f.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var unknown = found.Except(Reviewed.Keys, StringComparer.Ordinal).ToList();
        Assert.True(unknown.Count == 0, "These read a figure a customer may class as pay and never ask its field rules. Ask them, or list the address in PlainTables, and say so here: " + string.Join(", ", unknown));
        Assert.Equal(Reviewed.Keys.Order(StringComparer.Ordinal), found); // a name that is not used any more goes
    }

    [Fact]
    public void FR_ADM_SEC_05_MOB_81_R3197_the_title_grade_and_pay_group_of_a_job_are_read_past_the_field_rules_only_by_reviewed_files()
    {
        var found = Sources(Path.Combine(RepositoryLayout.Src, "Modules", "Hrm")).Where(f => !f.EndsWith(".g.cs", StringComparison.Ordinal)).Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f)))
            .Where(f => !f.Text.Contains("EmploymentAssignmentAccess.Fields", StringComparison.Ordinal) && Regex.IsMatch(f.Text, @"\bEmploymentAssignment\b", RegexOptions.CultureInvariant)
                && Regex.IsMatch(f.Text, @"\.(Title|GradeId|PayGroupId)\b", RegexOptions.CultureInvariant))
            .Select(f => f.Name).Where(n => !Reviewed.ContainsKey(n)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var unknown = found.Except(ReviewedJob.Keys, StringComparer.Ordinal).ToList();
        Assert.True(unknown.Count == 0, "These read the title, the grade or the pay group of a person's job and never ask its field rules. Ask them, or list the address in PlainTables, and say so here: " + string.Join(", ", unknown));
        Assert.Equal(ReviewedJob.Keys.Order(StringComparer.Ordinal), found);
    }

    /// <summary>The rows of the HR reports come from views, which the test above cannot see: a row that shows the job is shaped by its field rules.</summary>
    [Fact]
    public void FR_ADM_SEC_05_R3197_every_report_page_that_shows_a_job_is_shaped_by_the_rules_of_the_job()
    {
        var reports = Path.Combine(RepositoryLayout.Src, "Modules", "Hrm", "Erp.Hrm.Infrastructure", "Reports");
        var rows = File.ReadAllText(Path.Combine(reports, "HrReportRows.cs"));
        var showing = RowClass().Matches(rows).Where(m => JobColumn().IsMatch(m.Groups["body"].Value)).Select(m => m.Groups["name"].Value).ToList();
        Assert.Equal(["EmployeeRow", "MovementRow"], showing.Order(StringComparer.Ordinal));
        var service = File.ReadAllText(Path.Combine(reports, "HrReportService.cs"));
        Assert.Equal(Count(service, "await ShapeNamesAsync("), Count(service, "await ShapeJobAsync("));

        static int Count(string text, string part) => text.Split(part).Length - 1;
    }

    [GeneratedRegex(@"class (?<name>\w+Row)\b(?<body>[\s\S]*?)\n}", RegexOptions.CultureInvariant)]
    private static partial Regex RowClass();

    [GeneratedRegex(@"Column\(""(?:title|grade_id|grade_code|grade_name|pay_group_id)""\)", RegexOptions.CultureInvariant)]
    private static partial Regex JobColumn();

    private const string NoFigure = "its rows hold no figure of a stored table: counts, dates, codes and names";
    private const string OwnClasses = "its columns carry the classes of the product, and the rows are shaped by them";

    /// <summary>R-3204: the lists for files whose reader shows every column to whoever may run it, with the reason why none of them is a stored figure that a customer may class.</summary>
    private static readonly Dictionary<string, string> ReviewedLists = new(StringComparer.Ordinal)
    {
        ["RegisterExportReader.cs"] = OwnClasses, ["HelpdeskExportReader.cs"] = NoFigure, ["PublicationExportReader.cs"] = NoFigure, ["HrReportExportReader.cs"] = "asks the field rules of the job and the person",
        ["MobileReportExportReader.cs"] = NoFigure, ["AttendanceReportExportReader.cs"] = "minutes and days worked out by the attendance engine; no figure of a stored table (the test above)",
        ["SiteExportReader.cs"] = NoFigure, ["LocationPointsExportReader.cs"] = "a position has the class restricted, and the reader asks for it", ["CandidateExportReader.cs"] = OwnClasses, ["AllowanceReportService.cs"] = "asks the field rules of the pay lines, row by row",
        ["PayrollReportService.cs"] = OwnClasses, ["WhatIfExportReader.cs"] = OwnClasses, ["ParallelExportReader.cs"] = OwnClasses, ["TimesheetReportService.cs"] = "minutes of a timesheet, stored as whole numbers",
        ["TaskReportExportReader.cs"] = NoFigure, ["TrailDayExportReader.cs"] = "a position has the class restricted, and the reader asks for it",
    };

    /// <summary>A list that shows a stored figure is registered with its tables (<c>AddPlainExport</c>) and then follows the field rules like its page.</summary>
    [Fact]
    public void FR_ADM_SEC_05_R3204_a_list_for_files_that_shows_every_column_is_reviewed_or_names_its_tables()
    {
        var sources = Sources(Path.Combine(RepositoryLayout.Src, "Modules", "Hrm")).Where(f => !f.EndsWith(".g.cs", StringComparison.Ordinal)).Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f))).ToList();
        var readers = sources.Where(f => f.Name != "PlainExportReader.cs").SelectMany(f => Reader().Matches(f.Text).Select(m => (f.Name, Class: m.Groups["name"].Value))).ToList();
        Assert.True(readers.Count > 12, "The readers are not found any more.");
        var named = readers.Where(r => sources.Any(f => Regex.IsMatch(f.Text, @"AddPlainExport\(sp => new (\w+\.)*" + r.Class + @"\(", RegexOptions.CultureInvariant))).Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Superset(new HashSet<string>(["LeaveReportExportReader.cs", "RecruitmentReportExportReader.cs", "CompanyFundService.cs"], StringComparer.Ordinal), named);
        var others = readers.Select(r => r.Name).Where(n => !named.Contains(n)).Distinct(StringComparer.Ordinal).ToList();
        var unknown = others.Except(ReviewedLists.Keys, StringComparer.Ordinal).ToList();
        Assert.True(unknown.Count == 0, "These build a list for files by hand. Register them with AddPlainExport and the tables they show, or say here why no column is a stored figure: " + string.Join(", ", unknown));
        Assert.Empty(ReviewedLists.Keys.Except(others, StringComparer.Ordinal));
    }

    [GeneratedRegex(@"class (?<name>\w+)\([^{]*\)\s*:\s*[^{]*\bIExportRowReader\b", RegexOptions.CultureInvariant)]
    private static partial Regex Reader();

    private const string First = "a first record: nothing stored is replaced by it";
    private const string Follows = "takes the place of a stored row: carries over what the person was not shown and refuses a change of it";
    private const string Engine = "written by the server from its own rules; nobody types the values";

    /// <summary>
    /// R-3198: every file that writes a new row of a table whose page leaves fields out. The save guard compares a changed row with itself; a new row that takes the place of a stored one it takes for a first one,
    /// so such a service says it (<c>KeepUnseenAsync</c>, <c>UnseenAsync</c>).
    /// </summary>
    private static readonly Dictionary<string, string> NewRows = new(StringComparer.Ordinal)
    {
        ["EmploymentApplier.cs"] = "a person's job: the employment service asks its field rules for every change",
        ["AttendanceAdjustments.cs"] = Engine,
        ["BulkUpdateService.cs"] = First,
        ["CheckServices.cs"] = First,
        ["CompanyFundService.cs"] = First,
        ["InterviewService.cs"] = First,
        ["JobService.cs"] = Follows,
        ["LearningService.Enrolment.cs"] = First,
        ["LearningService.Sessions.cs"] = First,
        ["LeaveLedgerService.cs"] = Engine,
        ["LeavePenaltyUsage.cs"] = Engine,
        ["LeaveRequestService.cs"] = Follows,
        ["LeaveRequestStore.cs"] = Engine,
        ["LoanService.cs"] = First,
        ["LoanTransfers.cs"] = Engine,
        ["ParallelRunService.Import.cs"] = Engine,
        ["ParallelRunService.cs"] = First,
        ["PayPeriodRateService.cs"] = Follows,
        ["PerformanceService.Goals.cs"] = Follows,
        ["PerformanceService.Progress.cs"] = First,
        ["PlanningService.cs"] = Follows,
        ["PositionService.cs"] = Follows,
        ["RequisitionCostService.cs"] = First,
        ["RequisitionService.cs"] = First,
        ["RestructureService.cs"] = Follows,
        ["ScorecardService.cs"] = First,
        ["ShiftService.cs"] = Follows,
        ["TaxElectionService.cs"] = Engine,
        ["TaxTables.cs"] = Follows,
    };

    [Fact]
    public void FR_ADM_SEC_05_R3198_a_new_row_that_takes_the_place_of_a_stored_one_keeps_what_the_person_was_not_shown()
    {
        var entities = Erp.Hrm.Infrastructure.Generated.HrmAuditCatalog.All.ToDictionary(t => t.Table, t => t.EntityType.Name, StringComparer.Ordinal);
        var tables = Erp.Hrm.Api.PlainTables.Pages.Where(p => !p.ByDesign).SelectMany(p => p.Tables).Select(t => t.Table).Distinct(StringComparer.Ordinal).Select(t => entities[t]).ToList();
        var writes = new Regex(@"new (?:Domain\.Generated\.)?(" + string.Join('|', tables) + @")\s*\{", RegexOptions.CultureInvariant);
        var found = Sources(Path.Combine(RepositoryLayout.Src, "Modules", "Hrm")).Where(f => !f.EndsWith(".g.cs", StringComparison.Ordinal)).Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f)))
            .Where(f => writes.Matches(f.Text).Any(m => IsRow(f.Text, m.Index + m.Length))).ToDictionary(f => f.Name, f => f.Text, StringComparer.Ordinal);
        var unknown = found.Keys.Except(NewRows.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        Assert.True(unknown.Count == 0, "These write a new row of a table whose page leaves fields out. Does it take the place of a stored row? Then keep what the person was not shown; say here which it is: " + string.Join(", ", unknown));
        Assert.Empty(NewRows.Keys.Except(found.Keys, StringComparer.Ordinal));
        foreach (var name in NewRows.Where(n => n.Value == Follows).Select(n => n.Key))
        {
            Assert.True(found[name].Contains("UnseenAsync(", StringComparison.Ordinal), name + " does not ask what the person was not shown");
        }

        // A row to be stored has its author; a probe for the data scope has only the columns that place it.
        static bool IsRow(string text, int start) => text[start..Math.Min(text.Length, start + 2500)].Split("};")[0].Contains("CreatedBy", StringComparison.Ordinal);
    }

    /// <summary>R-3199, R-3251: a page of the list asks who may read the table; without a read right to ask for, the answer would be nobody.</summary>
    [Fact]
    public void FR_ADM_SEC_05_R3199_every_table_of_the_list_names_a_read_right_that_exists()
    {
        var access = Path.Combine(RepositoryLayout.Src, "Modules", "Hrm", "Erp.Hrm.Infrastructure", "Access");
        var rights = Regex.Matches(File.ReadAllText(Path.Combine(access, "permissions.json")) + File.ReadAllText(Path.Combine(access, "permissions.g.json")), "\"code\": \"(?<code>[^\"]+)\"", RegexOptions.CultureInvariant)
            .Select(m => m.Groups["code"].Value).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("hrm.leave_requests.read", rights);
        var missing = Erp.Hrm.Api.PlainTables.Pages.Where(p => !p.ByDesign).SelectMany(p => p.Tables)
            .Where(t => !(t.ReadWith?.Permissions ?? [t.Table + ".read"]).All(rights.Contains)).Select(t => t.Table).Distinct(StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0, "These have no read right of their own: name the one their pages ask (PlainTable.ReadWith): " + string.Join(", ", missing));
    }
}
