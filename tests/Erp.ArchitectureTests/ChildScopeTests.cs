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

    /// <summary>Tables found by a user alone whose generated reads answer more than the caller's own rows, with the reason. A new one is a decision (G34).</summary>
    private static readonly Dictionary<string, string> ReadForOthers = new(StringComparer.Ordinal)
    {
        ["iam.users"] = "the accounts of the customer: administration works with everybody's",
        ["iam.delegations"] = "who acts for whom: administration sees and ends them",
        ["iam.maker_checker_requests"] = "changes that wait for a second person: the second person has to find them",
        ["wf.workflow_tasks"] = "who has to decide what: administration moves a task on when somebody is away",
    };

    /// <summary>What belongs to one person (their notices, their drafts) is answered to that person only, whatever a role's reach: design key <c>own_only</c>, or a reason here.</summary>
    [Fact]
    public void G34_FR_KRN_IAM_12_a_table_found_by_a_user_alone_is_the_persons_own_or_has_a_reason()
    {
        var model = DesignLoader.Load(Path.Combine(RepositoryLayout.Root, "docs", "data-design"), Path.Combine(RepositoryLayout.Root, "tools", "Erp.CodeGen"));
        var generated = Directory.EnumerateFiles(Path.Combine(RepositoryLayout.Root, "src"), "*Endpoints.g.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(f => System.Text.RegularExpressions.Regex.Match(File.ReadAllText(f), "Resource = \"([a-z_.]+)\"").Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        var byUser = model.DesignTables.Where(t => t.Database == DatabaseKind.Tenant && generated.Contains(t.FullName) && t.ScopeLocators.Count == 1 && t.ScopeLocators.ContainsKey("user")).ToList();
        Assert.Contains(byUser, t => t.FullName == "ntf.in_app_items" && t.OwnOnly == "user_id");
        var open = byUser.Where(t => t.OwnOnly is null).Select(t => t.FullName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(ReadForOthers.Keys.Order(StringComparer.Ordinal), open);
    }
}
