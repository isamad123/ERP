using System.Reflection;
using System.Runtime.CompilerServices;
using Erp.ArchitectureTests.Rules;
using Erp.Kernel.Contracts.Itg;

namespace Erp.ArchitectureTests;

/// <summary>What the lists say about themselves holds for every one of them (S1.74d4; FR-ADM-INT-05, R-2570, review M1 and L4): a file that leaves by itself is limited to a company only where the list knows that filter.</summary>
public sealed class ExportReaderTests
{
    /// <summary>
    /// The lists a module builds itself. Before adding one here: does its filter read <c>companyId</c> and leave out every row of another company? Then true, and the reader says so in <c>LimitsToCompany</c>.
    /// </summary>
    private static readonly Dictionary<string, bool> Reviewed = new(StringComparer.Ordinal)
    {
        ["AllowanceExportReader"] = true, ["AttendanceReportExportReader"] = true, ["AuditExportReader"] = false, ["ExceptionExportReader"] = false, ["CandidateExportReader"] = true, ["CompanyFundExportReader"] = true, ["HelpdeskExportReader"] = true,
        ["HrReportExportReader"] = true, ["LeaveReportExportReader"] = true, ["LocationPointsExportReader"] = true, ["MobileReportExportReader"] = false, ["ParallelExportReader"] = false, ["PayrollReportExportReader"] = false,
        ["PublicationExportReader"] = false, ["RecruitmentReportExportReader"] = true, ["RegisterExportReader"] = true, ["SiteExportReader"] = true, ["SodConflictExportReader"] = false, ["TaskReportExportReader"] = true,
        ["TimesheetReportExportReader"] = true, ["TrailDayExportReader"] = false, ["UserExportReader"] = true, ["WhatIfExportReader"] = false,
    };

    private static List<Type> Readers() =>
        [.. ProductAssemblies.Product.Where(p => p.Name.StartsWith("Erp.", StringComparison.Ordinal)).Select(p => Assembly.Load(AssemblyName.GetAssemblyName(ProductAssemblies.PathOf(p)))).Distinct()
            .SelectMany(a => a.GetTypes()).Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IExportRowReader).IsAssignableFrom(t) && t.Name != "PlainExportReader")]; // the wrapper answers as the list it wraps (R-3204)

    // The three facts are constants of the type, so no reader has to be put together with its services.
    private static IExportRowReader Bare(Type t) => (IExportRowReader)RuntimeHelpers.GetUninitializedObject(t);

    [Fact]
    public void FR_ADM_INT_05_a_generated_list_says_exactly_whether_its_filter_knows_a_company_and_which_columns_it_never_returns()
    {
        var generated = Readers().Where(t => t.Name == "ExportReader").ToList();
        Assert.True(generated.Count > 150, $"{generated.Count} generated lists");
        var wrong = new List<string>();
        foreach (var type in generated)
        {
            var endpoints = type.DeclaringType!.FullName!;
            var stem = endpoints[..^"Endpoints".Length];
            var query = type.Assembly.GetType(stem + "ListQuery")!;
            var response = type.Assembly.GetType(stem + "Response")!;
            var reader = Bare(type);
            if (!reader.IsTable || reader.LimitsToCompany != (query.GetProperty("CompanyId") is not null))
            {
                wrong.Add($"{reader.Code}: company");
            }

            wrong.AddRange(reader.NeverReturned.Where(n => response.GetProperty(char.ToUpperInvariant(n[0]) + n[1..]) is not null).Select(n => $"{reader.Code}.{n}"));
        }

        Assert.True(wrong.Count == 0, string.Join(", ", wrong));
    }

    [Fact]
    public void FR_ADM_INT_05_every_list_a_module_builds_itself_is_reviewed_for_its_company_filter()
    {
        var own = Readers().Where(t => t.Name != "ExportReader").ToDictionary(t => t.Name, t => Bare(t).LimitsToCompany, StringComparer.Ordinal);
        Assert.Equal(Reviewed.OrderBy(r => r.Key, StringComparer.Ordinal), own.OrderBy(r => r.Key, StringComparer.Ordinal));
    }

    /// <summary>
    /// The lists a module builds itself that hold pay (R-2626): a salary, a net, a deduction, a tax, or what a payslip states. One list of a family can be the only one (the wage register, the worker list of a
    /// fund); the export centre asks a phone in any case for a list with a column of the class salary.
    /// </summary>
    private static readonly string[] BuiltWithPay = ["AllowanceExportReader", "AuditExportReader", "CompanyFundExportReader", "ParallelExportReader", "PayrollReportExportReader", "RegisterExportReader", "WhatIfExportReader"];

    [Fact]
    public void FR_HRM_MSEC_09_R2626_every_list_says_whether_it_holds_pay()
    {
        var salary = CodeGen.Design.DesignLoader.Load(Path.Combine(RepositoryLayout.Root, "docs", "data-design"), Path.Combine(RepositoryLayout.Root, "tools", "Erp.CodeGen")).DesignTables.Where(t => t.PayWithoutClass || t.Columns.Exists(c => c.FieldClass == "salary")).Select(t => t.FullName).ToHashSet(StringComparer.Ordinal);
        Assert.True(salary.Count > 20, $"{salary.Count} tables with a salary field");
        Assert.Superset(new HashSet<string> { "hrm.pay_runs", "itg.accounting_events" }, salary); // R-2683, R-2691
        Assert.Empty(Readers().Where(t => t.Name == "ExportReader").Select(Bare).Where(r => r.HoldsPay != salary.Contains(r.Code)).Select(r => r.Code));

        // A reader of a family decides by its kind, which the bare type does not have: here only what is said for all of them.
        var always = Readers().Where(t => t.Name != "ExportReader" && Bare(t).HoldsPay).Select(t => t.Name).ToList();
        Assert.Empty(always.Except(BuiltWithPay, StringComparer.Ordinal));
        Assert.Equal(["RegisterExportReader"], BuiltWithPay.Except(always, StringComparer.Ordinal).Order(StringComparer.Ordinal));
    }
}
