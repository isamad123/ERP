using System.Text.Json;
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
    private const string Listed = "its addresses are on the list PlainTables";
    private const string Asks = "its addresses ask the check of pay by their own design (PayGateTests)";
    private const string Works = "works with the figure or stores it; what it answers does not hold it";

    private static readonly Dictionary<string, string> Reviewed = new(StringComparer.Ordinal)
    {
        // Posts, people in them and requests for more
        ["RestructureRules.cs"] = Listed, ["RestructureService.cs"] = Listed, ["JobService.cs"] = Listed, ["OrgChartService.cs"] = Listed, ["PositionService.cs"] = Listed, ["StrengthData.cs"] = Listed,
        ["StrengthReportService.cs"] = Listed, ["RequisitionService.cs"] = Listed, ["PlanningService.cs"] = Listed, ["BulkUpdateService.cs"] = Listed,
        ["StrengthGuard.cs"] = "leaves the figures out of its refusal",
        ["EmploymentApplier.cs"] = Works,

        // Courses and goals
        ["LearningService.Enrolment.cs"] = Listed, ["LearningService.Records.cs"] = Listed, ["LearningService.Sessions.cs"] = Listed, ["TrainingService.BudgetActual.cs"] = Listed, ["TrainingService.Reports.cs"] = Listed,
        ["GoalHandler.cs"] = Works, ["PerformanceService.Goals.cs"] = Listed, ["PerformanceService.Progress.cs"] = Listed,

        // Leave in days and hours, and the time the attendance engine works with
        ["LeaveCalendarService.cs"] = Listed, ["LeaveEntitlements.cs"] = Listed, ["LeaveLedgerService.cs"] = Listed, ["LeaveRecomputeService.cs"] = Listed, ["LeaveRequestPlanner.cs"] = Listed,
        ["LeaveRequestService.cs"] = Listed, ["LeaveTransfers.cs"] = Listed, ["MyLeaveService.cs"] = Listed,
        ["EntitlementPlanner.cs"] = Works, ["LeaveFeeds.cs"] = Works, ["LeaveLedgerStore.cs"] = Works, ["LeavePenaltyUsage.cs"] = Works, ["LeaveRequestHandlers.cs"] = Works, ["LeaveRequestStore.cs"] = Works,
        ["LeaveRestrictionChecker.cs"] = Works, ["LeaveYearEnd.cs"] = Works,
        ["LeaveLiabilityCalculator.cs"] = Asks,
        ["AttendanceConsequenceHandlers.cs"] = Works, ["AttendanceConsequences.cs"] = Works, ["AttendanceEngineReaders.cs"] = Works, ["AttendanceAdjustments.cs"] = Listed,

        // Pay
        ["PayPeriodRateService.cs"] = Listed, ["TaxTables.cs"] = Listed,
        ["IncrementService.cs"] = "works the position in the band out; the ratio itself has the class salary", ["ExpenseClaimService.Lines.cs"] = Asks, ["ExpenseClaimService.Read.cs"] = Asks, ["CompanyFundService.cs"] = Asks, ["OffCycleRunService.cs"] = Asks, ["PayCompaniesService.cs"] = Asks,
        ["PaymentBatchService.cs"] = Asks, ["PayslipFiles.cs"] = Asks, ["PayRunStageService.cs"] = Asks, ["LoanChangeHandler.cs"] = Asks, ["LoanTransfers.cs"] = Asks, ["SettlementCalculators.cs"] = Asks,
        ["BankAccountPlanner.cs"] = Works, ["ExpensePayroll.cs"] = Works, ["CompensationPlanner.cs"] = Works, ["PayCalculator.cs"] = Works, ["PayInputProviders.cs"] = Works, ["PaySnapshotBuilder.cs"] = Works,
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
        ["ExecutiveIndicatorService.Sources.cs"] = "counts the people of each pay group (G33, R-3549); beside the pay totals it names the pay groups without a finished payroll, only from the smallest group up and only for who reads every amount added; never whose pay group it is",
        ["RosterService.Lines.cs"] = Job, ["AttendancePeriodLocks.cs"] = Job, ["MyAttendanceService.cs"] = Job, ["PolicyResolver.cs"] = Job, ["LoanFacts.cs"] = Job, ["LoanService.cs"] = Job, ["TravelRequestService.cs"] = Job,
        ["FundTransfers.cs"] = Job, ["LiabilityService.cs"] = Job, ["MovedLiability.cs"] = Job, ["ExpensePayrollInputs.cs"] = Job, ["EarlySalaryLedger.cs"] = Job, ["PayInputService.cs"] = Job, ["PaidMonths.cs"] = Job,
        ["PayReadiness.cs"] = Job, ["TaxElectionService.cs"] = Job, ["OffCycleRunCreator.cs"] = Job, ["OffCycleRunCreator.Payments.cs"] = Job, ["BonusBatchService.cs"] = Job, ["PayGroupService.cs"] = Job,
        ["BandService.cs"] = Asks, ["TaxCertificateGenerator.cs"] = Asks, ["PayrollReportService.cs"] = Asks, ["SettlementService.cs"] = Asks,
        ["ExpenseClaimService.cs"] = Other, ["PublicationService.cs"] = Other, ["TaskService.Assignment.cs"] = Other, ["TaskService.Insight.cs"] = Other,
    };

    private static readonly string[] Kinds = ["Money", "Rate", "Qty", "Pct"];

    [GeneratedRegex(@"class (\w+)Access\b[\s\S]{0,2500}?""(hrm\.[a-z_]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex AccessClass();

    private static IEnumerable<string> Sources(string folder) => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
        .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "obj" or "bin"));

    [Fact]
    public void FR_ADM_SEC_05_MOB_81_R3190_a_figure_without_a_class_is_read_past_the_field_rules_only_by_reviewed_files()
    {
        var hrm = Path.Combine(RepositoryLayout.Src, "Modules", "Hrm");
        var entities = Sources(hrm).Where(f => f.EndsWith(".g.cs", StringComparison.Ordinal)).SelectMany(f => AccessClass().Matches(File.ReadAllText(f)))
            .GroupBy(m => m.Groups[2].Value, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Groups[1].Value, StringComparer.Ordinal);
        var figures = new List<(string Entity, string Property)>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepositoryLayout.Src, "..", "web", "generated", "metadata"), "hrm.*.json"))
        {
            using var table = JsonDocument.Parse(File.ReadAllText(file));
            if (table.RootElement.TryGetProperty("table", out var name) && entities.TryGetValue(name.GetString()!, out var entity) && table.RootElement.TryGetProperty("fields", out var fields))
            {
                figures.AddRange(fields.EnumerateArray().Where(f => Kinds.Contains(f.GetProperty("kind").GetString(), StringComparer.Ordinal) && !f.TryGetProperty("fieldClass", out _))
                    .Select(f => f.GetProperty("field").GetString()!).Select(f => (entity, char.ToUpperInvariant(f[0]) + f[1..])));
            }
        }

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
}
