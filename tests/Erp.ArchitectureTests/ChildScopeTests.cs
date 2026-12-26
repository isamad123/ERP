using Erp.ArchitectureTests.Rules;
using Erp.CodeGen.Design;

namespace Erp.ArchitectureTests;

/// <summary>
/// S1.84b (R-2294; FR-KRN-IAM-12, FR-HRM-POL-04): a table that belongs to a company, itself or through its parent, is located for data scopes in the data design. Without it a role
/// limited to one company read the rows of every company by id, in the list and in the change history (policy versions, found by the review of S1.74d part 2).
/// </summary>
public sealed class ChildScopeTests
{
    /// <summary>Tables of a company, or children of one, that stay without a data scope, with the reason. A new one is a decision.</summary>
    private static readonly Dictionary<string, string> Reviewed = new(StringComparer.Ordinal)
    {
        ["hrm.candidate_consents"] = "read only through the recruitment services, scoped by the application; a candidate has no company (S1.66a, R-690)",
        ["itg.file_exchanges"] = "read only through its service, which asks for the permission for all companies: a folder belongs to none (S1.74d, R-2070 to R-2089)",
        ["itg.file_exchange_runs"] = "as itg.file_exchanges",
    };

    [Fact]
    public void FR_KRN_IAM_12_R2294_a_table_of_a_company_or_of_a_parent_with_a_company_is_scoped()
    {
        var model = DesignLoader.Load(Path.Combine(RepositoryLayout.Root, "docs", "data-design"), Path.Combine(RepositoryLayout.Root, "tools", "Erp.CodeGen"));
        var open = model.DesignTables
            .Where(t => t.Database == DatabaseKind.Tenant && t.HasIdKey && !t.IsDataScoped && !t.IsOutboxOrInbox)
            .Where(t => t.IsCompanyScoped || t.ForeignKeys.Any(f => f.Columns.Count == 1 && !f.CrossesSchema(t.Schema) && model.TryGetTable(f.TargetTable, out var p) && p.ScopeLocators.ContainsKey("company")))
            .Select(t => t.FullName)
            .Order(StringComparer.Ordinal)
            .ToList();
        var missing = open.Except(Reviewed.Keys, StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0, "Give these tables a scope in the data design (their own company_id, or via the parent), or a reason here: " + string.Join(", ", missing));
        Assert.Empty(Reviewed.Keys.Except(open, StringComparer.Ordinal)); // a reason that is no longer needed
    }
}
