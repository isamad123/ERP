using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// "One's own" is a question about the person, not about one sign-in (X4, CR-264, R-3893; FR-XM-32, FR-HRM-EMP-13): somebody may have several employments, of which one carries the sign-in. Whoever
/// refuses, hides or leaves out what is a person's own asks <c>OwnEmployment</c> or <c>OwnRows</c>; approval requests are asked by the engine through <c>IPersonAccounts</c>. This test finds code of HR that
/// compares the sign-in of one employment with a user. Every place that does stands in <see cref="Reviewed"/> with how many lines and why; a new one is changed to the helper, or added after a review.
/// </summary>
[Trait("Requirement", "FR-XM-32")]
public sealed partial class OwnEmploymentTests
{
    private static readonly Dictionary<string, Dictionary<string, int>> Reviewed = new(StringComparer.Ordinal)
    {
        ["what a sign-in opens for itself: the person's own pages, requests, tasks, letters and files (also of a record: who may add a proof), their company, or what they may read as somebody's manager, writer or reviewer. It opens something; it never says that somebody else may decide"] = new()
        {
            ["Attendance/AttendanceCaptureService.cs"] = 3,
            ["Attendance/AttendanceRequestHandlers.cs"] = 2,
            ["Attendance/KioskPinService.cs"] = 1,
            ["Attendance/Location/Journeys/FieldJourneyService.cs"] = 1,
            ["Attendance/Location/LocationCaptureService.cs"] = 1,
            ["Attendance/Location/LocationExceptionService.cs"] = 2,
            ["Attendance/Location/LocationExceptionReview.cs"] = 1,
            ["Attendance/Location/LocationNoticeService.cs"] = 1,
            ["Attendance/MyAttendanceService.cs"] = 1,
            ["Checklists/ChecklistService.cs"] = 5,
            ["Compensation/BenefitClaimFiles.cs"] = 1,
            ["Compensation/FundService.cs"] = 1,
            ["Compensation/RewardsService.cs"] = 2,
            ["Compliance/Returns/ReturnFiles.cs"] = 1,
            ["Compliance/Returns/TaxCertificateService.cs"] = 1,
            ["Documents/DocumentVaultService.cs"] = 3,
            ["Documents/VaultAccess.cs"] = 2,
            ["Employments/EmployeeBankAccountService.Own.cs"] = 2,
            ["Expenses/ExpenseClaimHandler.cs"] = 1,
            ["Expenses/ExpenseClaimService.cs"] = 1,
            ["Forms/FormResponseService.cs"] = 5,
            ["Forms/FormService.cs"] = 1,
            ["Forms/ProbationForms.cs"] = 2,
            ["Learning/LearningFiles.cs"] = 1,
            ["Learning/LearningService.Records.cs"] = 5,
            ["Learning/LearningService.cs"] = 1,
            ["Learning/Training/TrainingService.cs"] = 2,
            ["Leave/LeaveLedgerService.cs"] = 1,
            ["Leave/LeaveOwnAndAmounts.cs"] = 2,
            ["Leave/LeaveRequestHandlers.cs"] = 1,
            ["Leave/MyLeaveService.cs"] = 1,
            ["Letters/LetterAccess.cs"] = 1,
            ["Letters/LetterService.cs"] = 2,
            ["Onboarding/OnboardingService.cs"] = 3,
            ["Payroll/LoanChangeService.cs"] = 1,
            ["Payroll/Payslips/MyPayService.cs"] = 1,
            ["Payroll/Payslips/PayslipAccess.cs"] = 2,
            ["Payroll/Settlements/SettlementService.cs"] = 1,
            ["Payroll/Tax/TaxDeclarationHandler.cs"] = 1,
            ["Payroll/Tax/TaxDeclarationService.cs"] = 1,
            ["Performance/PerformanceFileOwner.cs"] = 1,
            ["Performance/PerformanceService.Goals.cs"] = 3,
            ["Performance/Reviews/ReviewService.Rater.cs"] = 1,
            ["Performance/Reviews/ReviewService.cs"] = 1,
            ["Performance/Talent/TalentService.Feedback.cs"] = 1,
            ["Performance/Talent/TalentService.cs"] = 1,
            ["Privacy/PrivacyCopyOwner.cs"] = 1,
            ["Privacy/PrivacyService.cs"] = 2,
            ["Publications/PublicationAttachmentOwner.cs"] = 1,
            ["Publications/PublicationService.cs"] = 2,
            ["Recruitment/InternalJobService.cs"] = 1,
            ["Recruitment/InterviewService.cs"] = 1,
            ["Recruitment/PostingService.cs"] = 1,
            ["Recruitment/ScorecardService.cs"] = 1,
            ["Relations/Assets/AssetService.cs"] = 1,
            ["Relations/CaseTypeService.cs"] = 1,
            ["Relations/Engagement/EngagementService.cs"] = 1,
            ["Relations/Helpdesk/KnowledgeBaseService.cs"] = 1,
            ["Reports/HrReportService.cs"] = 2,
            ["SelfService/MeService.Service.cs"] = 1,
            ["SelfService/MeService.cs"] = 2,
            ["SelfService/PersonPhotoAttachmentOwner.cs"] = 1,
            ["SelfService/RequestFileOwners.cs"] = 2,
            ["SelfService/Workspaces/WorkspaceService.cs"] = 1,
            ["Separations/ProbationReview.cs"] = 1,
            ["Tasks/Reports/TaskReportService.cs"] = 1,
            ["Tasks/TaskReview.cs"] = 1,
            ["Tasks/TaskService.Assignment.cs"] = 1,
            ["Tasks/TaskService.Reads.cs"] = 1,
            ["Tasks/TaskService.Work.cs"] = 1,
            ["Tasks/TaskService.cs"] = 6,
            ["Timesheets/MyTimesheets.cs"] = 2,
            ["Timesheets/TimesheetHistoryGate.cs"] = 2,
            ["Timesheets/TimesheetService.cs"] = 1,
            ["Trails/TrailIngestion.cs"] = 1,
            ["Trails/TrailNoticeService.cs"] = 1,
            ["Trails/TrailReporting.cs"] = 2,
        },
        ["whether a request was made for oneself or on behalf of somebody else: a word on the request, or whose own request it is when none is named. Who decides it is asked of the person by the approval engine"] = new()
        {
            ["Attendance/AttendanceConsequenceService.cs"] = 2,
            ["Attendance/AttendanceRequestService.cs"] = 2,
            ["Attendance/EffectiveShiftService.cs"] = 2,
            ["Expenses/ExpenseClaimService.Lines.cs"] = 2,
            ["Expenses/ExpenseClaimService.Read.cs"] = 2,
            ["Learning/LearningService.Enrolment.cs"] = 1,
            ["Leave/LeaveRequestService.cs"] = 9,
            ["Payroll/LoanService.cs"] = 3,
            ["Payroll/Settlements/SettlementService.Documents.cs"] = 1,
            ["SelfService/MeService.Changes.cs"] = 1,
            ["SelfService/MeService.Team.cs"] = 2,
        },
        ["already asks the person behind the sign-in, in one query with other conditions (of a case also whether a member still works here)"] = new()
        {
            ["Compensation/BenefitService.Claims.cs"] = 2,
            ["Payroll/PayPeriodRateService.cs"] = 1,
            ["Relations/Helpdesk/HelpdeskService.Tickets.cs"] = 1,
            ["Relations/CaseSupport.cs"] = 2,
        },
        ["about another user than the one who decides: a colleague a task is handed to, a sign-in that is given, looked up, disabled or ended, the recruiter whose manager is asked, the members of a case, whoever asked for a change of an account"] = new()
        {
            ["Employments/BankAccountChangeHandler.cs"] = 1,
            ["Employments/EmploymentService.List.cs"] = 1,
            ["Employments/EmploymentService.Reads.cs"] = 1,
            ["Recruitment/OfferService.cs"] = 1,
            ["Payroll/Settlements/SettlementService.Drafting.cs"] = 1,
            ["Relations/CaseService.cs"] = 4,
            ["Relations/Helpdesk/HelpdeskService.cs"] = 2,
            ["Separations/SeparationCompletionJob.cs"] = 2,
            ["Trails/TrailJobs.cs"] = 1,
        },
        ["follows the rule of R-3348 (part X3): one's own exit, main employment and trip"] = new()
        {
            ["Employments/PrimaryChange.cs"] = 1,
            ["Expenses/TravelRequestService.cs"] = 2,
            ["Separations/MyExitService.cs"] = 1,
            ["Separations/SeparationHandlers.cs"] = 1,
            ["Separations/SeparationHistoryGate.cs"] = 1,
            ["Separations/SeparationService.cs"] = 9,
        },
    };

    /// <summary>The two files whose work it is.</summary>
    private static readonly string[] Helpers = ["Employments/OwnEmployment.cs", "Access/OwnRows.cs"];

    [Fact]
    public void FR_XM_32_code_of_HR_asks_the_person_and_not_the_sign_in_of_one_employment()
    {
        var root = Path.Combine(RepositoryLayout.Src, "Modules", "Hrm", "Erp.Hrm.Infrastructure");
        var found = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(f => (Name: Path.GetRelativePath(root, f).Replace('\\', '/'), Path: f))
            .Where(f => !f.Name.EndsWith(".g.cs", StringComparison.Ordinal) && !f.Name.StartsWith("obj/", StringComparison.Ordinal) && !f.Name.StartsWith("bin/", StringComparison.Ordinal) && !Helpers.Contains(f.Name))
            .Select(f => (f.Name, Lines: AllLines(File.ReadAllLines(f.Path)))).Where(f => f.Lines.Count > 0).ToList();
        Assert.True(found.Count > 40, $"only {found.Count} files compare a sign-in: the pattern or the folders have changed");
        var allowed = Reviewed.Values.SelectMany(v => v).ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);
        var wrong = found.Where(f => f.Lines.Count > allowed.GetValueOrDefault(f.Name)).Select(f => $"{f.Name}: lines {string.Join(", ", f.Lines)}").ToList();
        Assert.True(wrong.Count == 0, "These compare the sign-in of one employment with a user. For a decision, a refusal or a list without one's own rows ask OwnEmployment or OwnRows (FR-XM-32); "
            + "for something a person opens for themselves add the line to the reviewed list:\n" + string.Join("\n", wrong));
        Assert.All(Reviewed.Keys, reason => Assert.True(reason.Length > 20));
    }

    /// <summary>A request says whom it is about by every sign-in of the person (R-3890): never by the one the employment carries, which may be none.</summary>
    [Fact]
    public void FR_XM_32_no_request_names_only_the_sign_in_of_one_employment()
    {
        var root = Path.Combine(RepositoryLayout.Src, "Modules", "Hrm");
        var files = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains("/obj/", StringComparison.Ordinal)).Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f))).ToList();
        Assert.True(files.Count(f => f.Text.Contains("new WorkflowStartRequest(", StringComparison.Ordinal)) > 25, "the requests of HR have moved");
        var wrong = files.Where(f => f.Name != "TaskNotices.cs" && OneSignIn().IsMatch(f.Text)).Select(f => f.Name).ToList(); // a notice goes to one sign-in
        Assert.True(wrong.Count == 0, "Name the people of a request with OwnEmployment.UsersAsync (FR-XM-32): " + string.Join(", ", wrong));
        Assert.Matches(OneSignIn(), "employment.UserRef is { } subject ? [subject] : []");
    }

    [GeneratedRegex(@"UserRef is \{ \} (\w+)\s*\?\s*\[\1\]\s*:\s*\[\]", RegexOptions.CultureInvariant)]
    private static partial Regex OneSignIn();

    [Theory]
    [InlineData("if (employment.UserRef == actor.UserId)", true)]
    [InlineData("if (employment.UserRef is { } own && own == actor.UserId)", true)]
    [InlineData("AnyAsync(e => ids.Contains(e.Id) && e.UserRef == approver, ct)", true)]
    [InlineData("if (actor.UserId == employment.UserRef)", true)]
    [InlineData("where e.UserRef != null && users.Contains(e.UserRef.Value)", false)]
    [InlineData("// e.UserRef == user", false)]
    [InlineData("if (await OwnEmployment.IsAsync(db, employment, actor.UserId, ct))", false)]
    public void FR_XM_32_the_check_sees_the_ways_it_is_written(string line, bool seen) => Assert.Equal(seen, Lines([line]).Count == 1);

    /// <summary>The way in two steps (R-3952): the sign-in is read into a name first and that name is compared below.</summary>
    [Theory]
    [InlineData("var employee = await db.Set<Employment>().Where(e => e.Id == id).Select(e => e.UserRef).FirstOrDefaultAsync(ct);", "if (employee == actor.UserId)", true)]
    [InlineData("var user = employment.UserRef;", "if (actor.UserId == user)", true)]
    [InlineData("var user = await db.Set<Employment>().Select(e => e.UserRef).FirstOrDefaultAsync(ct);", "if (user is { } known && known == actor.UserId)", true)]
    [InlineData("var user = await db.Set<Employment>().Select(e => e.UserRef).FirstOrDefaultAsync(ct);", "if (user == null)", false)]
    [InlineData("var user = await db.Set<Employment>().Select(e => e.UserRef).FirstOrDefaultAsync(ct);", "if (task.AssigneeUserId == other)", false)]
    public void FR_XM_32_the_check_sees_a_sign_in_that_is_read_first_and_compared_later(string read, string compared, bool seen) =>
        Assert.Equal(seen ? [3] : [], AllLines([read, string.Empty, compared]));

    /// <summary>The lines that compare a sign-in directly, and those within the next sixty lines that compare a name it was read into.</summary>
    private static List<int> AllLines(string[] text)
    {
        var found = new SortedSet<int>(Lines(text));
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i].TrimStart().StartsWith("//", StringComparison.Ordinal) || Read().Match(text[i]) is not { Success: true } read)
            {
                continue;
            }

            var name = Regex.Escape(read.Groups[1].Value);
            var later = new Regex($@"(?<![\w.]){name}\s*[=!]=\s*(?!null\b)[\w.]+|[\w.]+\s*[=!]=\s*{name}\b(?!\.)|(?<![\w.]){name} is (?:not )?\{{ \}} (\w+)\)? (?:&&|\|\|) \1 [=!]=", RegexOptions.CultureInvariant);
            for (var j = i + 1; j < Math.Min(text.Length, i + 61) && !text[j].StartsWith("    }", StringComparison.Ordinal); j++) // up to the end of the method
            {
                if (!text[j].TrimStart().StartsWith("//", StringComparison.Ordinal) && later.IsMatch(text[j]))
                {
                    found.Add(j + 1);
                }
            }
        }

        return [.. found];
    }

    /// <summary>A name that takes the sign-in of one employment: "var x = … UserRef" as what is read, not as a condition.</summary>
    [GeneratedRegex(@"\bvar (\w+) = .*(?:Select\(\w+ => \w+\.UserRef(?:!\.Value)?\)\.(?:First|Single)|\w[?!]?\.UserRef;)", RegexOptions.CultureInvariant)]
    private static partial Regex Read();

    private static List<int> Lines(string[] text) =>
        [.. text.Select((line, i) => (line, Number: i + 1)).Where(l => l.line.Contains("UserRef", StringComparison.Ordinal) && !l.line.TrimStart().StartsWith("//", StringComparison.Ordinal) && Compares().IsMatch(l.line)).Select(l => l.Number)];

    [GeneratedRegex(@"UserRef\s*[=!]=\s*(?!null\b)[\w.]+|[\w.]+\s*[=!]=\s*\w+[?!]?\.UserRef\b|UserRef is (?:not )?\{ \} (\w+)\)? (?:&&|\|\|) \1 [=!]=", RegexOptions.CultureInvariant)]
    private static partial Regex Compares();
}
