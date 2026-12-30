using System.Reflection;
using System.Runtime.CompilerServices;
using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Contracts.Documents;

namespace Erp.ArchitectureTests;

/// <summary>
/// Who may open the files of each kind of record is a decision somebody made (slice S1.84a, R-2280; R-2002): a role that masks personal and hides restricted fields must not get the whole
/// file through a reading right. Every file owner of the product is on this list, either under the field rules (<c>RecordFileRules</c>) or with the reason why it needs none; a new one fails here
/// until it is decided. What the decision does is tried with the shipped roles in <c>FileOwnerRuleTests</c> (integration), which reads the same rules.
/// </summary>
[Trait("Requirement", "FR-KRN-DOC-01")]
[Trait("Requirement", "FR-KRN-IAM-13")]
public sealed class AttachmentOwnerTests
{
    /// <summary>Owner type → the rule of <c>RecordFileRules</c> its readers are asked.</summary>
    private static readonly Dictionary<string, string> UnderFieldRules = new(StringComparer.Ordinal)
    {
        ["hrm.benefit_claims"] = "BenefitClaims",
        ["hrm.leave_requests"] = "LeaveRequests",
        ["hrm.attendance_exceptions"] = "AttendanceExceptions",
        ["hrm.regularization_requests"] = "RegularizationRequests",
        ["hrm.duty_requests"] = "DutyRequests",
        ["hrm.tax_declarations"] = "TaxDeclarations",
        ["hrm.tax_elections"] = "TaxElections",
        ["hrm.previous_employer_income"] = "PreviousEmployerIncome",
        ["hrm.statutory_returns"] = "StatutoryReturns",
        ["hrm.checklist_items"] = "Checklists",
        ["hrm.goals"] = "Goals",
        ["hrm.learning_uploads"] = "LearningRecords",
        ["hrm.id_cards"] = "IdCards",
        ["hrm.person_photos"] = "PersonPhotos",
        ["hrm.applications"] = "Applications",
        ["hrm.assessments"] = "Assessments",
        ["hrm.reference_checks"] = "ReferenceChecks",
        ["hrm.parallel_runs"] = "ParallelRuns",
        ["hrm.expense_claims"] = "ExpenseClaims", // a receipt marked sensitive; an ordinary one is a paper of the company's spending
        ["hrm.change_requests"] = "ChangeRequests", // G14: the proof of a change of personal data
        ["hrm.compliance_tasks"] = "ComplianceTasks", // a filing marked sensitive; an ordinary one is the company's proof that it filed (S1.46a)
    };

    /// <summary>Owner type → why its readers are not asked the field rules of files.</summary>
    private static readonly Dictionary<string, string> Decided = new(StringComparer.Ordinal)
    {
        ["hrm.employee_documents"] = "judged by the field class of the paper's type, row by row (VaultAccess, S1.24a)",
        ["hrm.pay_results"] = "a payslip: the person's own, or read_all with the salary class, row by row (PayslipAccess, S1.40b)",
        ["hrm.employee_letters"] = "shown to HR (create or issue right) and to the person only (LetterAccess, S1.24b; review S1.81c M2)",
        ["hrm.cases"] = "members of the case only; no reading right opens it (S1.72a)",
        ["hrm.case_notes"] = "members of the case only (S1.72b)",
        ["hrm.case_exports"] = "the member who asked and the member who approves (S1.72b)",
        ["hrm.privacy_requests"] = "the person's own copy; HR only while making it (S1.53a)",
        ["wf.workflow_tasks"] = "the people of the request only, whatever their role (ruling Q23)",
        ["hrm.tasks"] = "the people of the task, and hrm.tasks.view_evidence, a right made for exactly these files (S1.67a)",
        ["hrm.payment_batches"] = "hrm.pay.bankfile.download, a right made for exactly this file (S1.40a)",
        ["hrm.company_contributions"] = "the company's figures behind a fund's base (S1.54d)",
        ["hrm.policy_publications"] = "a policy the company publishes to its people (S1.24c)",
        ["org.companies"] = "the company's logo (S1.14a)",
        ["cfg.branding"] = "the sign-in logo (S1.15a)",
        ["hrm.service_requests"] = "the person who asked, and hrm.service_requests.handle for that very request (G14)",
        ["hrm.helpdesk_tickets"] = "the requester and the agents of the ticket's queue only, as the ticket itself (G14)",
    };

    private static IReadOnlyList<Type> Owners() =>
        [.. new[] { typeof(Hrm.Infrastructure.Generated.HrmResourceCatalog).Assembly, typeof(Kernel.Infrastructure.Generated.KernelResourceCatalog).Assembly }
            .SelectMany(a => a.GetTypes()).Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IAttachmentOwner).IsAssignableFrom(t))];

    /// <summary>The owner type is a constant of the class: read without its services.</summary>
    private static string TypeOf(Type owner) => ((IAttachmentOwner)RuntimeHelpers.GetUninitializedObject(owner)).OwnerType;

    [Fact]
    public void R2002_S184a_every_file_owner_of_the_product_is_decided()
    {
        Assert.Empty(UnderFieldRules.Keys.Intersect(Decided.Keys, StringComparer.Ordinal));
        var decided = UnderFieldRules.Keys.Concat(Decided.Keys).ToHashSet(StringComparer.Ordinal);
        var found = Owners().Select(TypeOf).ToList();
        Assert.True(found.Count >= 30, $"{found.Count} file owners found");
        var undecided = found.Where(o => !decided.Contains(o)).ToList();
        Assert.True(undecided.Count == 0,
            "Who may open the files of these records is not decided. Ask RecordFileRules in the owner and name it under UnderFieldRules, or say in Decided why no field rule is needed: " + string.Join(", ", undecided));
        Assert.Empty(decided.Except(found, StringComparer.Ordinal)); // no entry outlives its owner
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-DAT-09")]
    public void G19_R_3370_whether_the_files_of_each_kind_of_record_may_leave_in_a_copy_of_all_data_is_decided()
    {
        var rules = (In: Kernel.Application.Itg.PortableExportRules.FileOwnersIn, Out: Kernel.Application.Itg.PortableExportRules.FileOwnersOut);
        Assert.Empty(rules.In.Intersect(rules.Out.Keys, StringComparer.Ordinal));
        var found = Owners().Select(TypeOf).ToHashSet(StringComparer.Ordinal);
        var undecided = found.Where(o => !rules.In.Contains(o) && !rules.Out.ContainsKey(o)).ToList();
        Assert.True(undecided.Count == 0, "Decide in PortableExportRules.Files.cs whether these files may leave in a copy of all data: " + string.Join(", ", undecided));
        Assert.Empty(rules.In.Except(found, StringComparer.Ordinal)); // a kind that may leave has a record that is asked

        // The kinds nobody may take out: read from the text of every OwnerType constant of the product, so that a store of files without an owner class is decided too.
        var constants = new[] { typeof(Hrm.Infrastructure.Generated.HrmResourceCatalog).Assembly, typeof(Kernel.Infrastructure.Generated.KernelResourceCatalog).Assembly, typeof(IAttachmentOwner).Assembly,
                typeof(Hrm.Contracts.Payroll.PayslipEvents).Assembly }
            .SelectMany(a => a.GetTypes()).SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name.EndsWith("OwnerType", StringComparison.Ordinal)).Select(f => (string)f.GetRawConstantValue()!).ToHashSet(StringComparer.Ordinal);
        Assert.True(constants.Count >= 30, $"{constants.Count} owner types found");
        var unknown = constants.Where(o => o != "hrm.offers" && !rules.In.Contains(o) && !rules.Out.ContainsKey(o)).ToList(); // an offer is text, it has no file (R-1172)
        Assert.True(unknown.Count == 0, "Decide in PortableExportRules.Files.cs: " + string.Join(", ", unknown));
    }

    [Fact]
    public void R2002_S184a_every_owner_under_the_field_rules_has_its_rule_with_a_class_and_every_rule_has_an_owner()
    {
        var rules = typeof(Hrm.Infrastructure.Generated.HrmResourceCatalog).Assembly.GetType("Erp.Hrm.Infrastructure.Documents.RecordFileRules", throwOnError: true)!
            .GetProperties(BindingFlags.Public | BindingFlags.Static).Where(p => p.PropertyType == typeof(FieldCatalog)).ToDictionary(p => p.Name, p => (FieldCatalog)p.GetValue(null)!, StringComparer.Ordinal);
        Assert.Equal(UnderFieldRules.Values.Order(StringComparer.Ordinal), rules.Keys.Order(StringComparer.Ordinal));
        var resources = Hrm.Infrastructure.Generated.HrmResourceCatalog.All.ToDictionary(r => r.Resource, StringComparer.Ordinal);
        foreach (var (name, rule) in rules)
        {
            var field = Assert.Single(rule.DesignFields);
            Assert.True(field.FieldClass is "personal" or "restricted", $"{name}: the class of the files is what the masked roles' rules reach");

            // An administrator can name the field in the role console, or reach it by its class on the resource.
            Assert.True(resources.TryGetValue(rule.Resource, out var resource), $"{name}: {rule.Resource} is no resource of the role console");
            Assert.True(field.Key == "files" || resource!.Fields.Find(field.Key) is not null, $"{name}: {rule.Resource} has no field {field.Key}");
        }
    }
}
