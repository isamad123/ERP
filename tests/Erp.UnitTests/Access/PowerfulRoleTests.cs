using Erp.Kernel.Infrastructure.Access;

namespace Erp.UnitTests.Access;

/// <summary>
/// What counts as a powerful role, measured on the roles as shipped (G28, CR-243, R-3450; FR-ADM-ROL-04, FR-ADM-USR-20, -21): one that holds a sensitive right beyond what the role Employee gives everybody, or
/// the same right with a wider reach. The rule itself runs in the database (<c>AccessDb.PowerfulSql</c>, integration tests <c>AuthenticatorBoxTests</c>); here its measure and the shipped roles are looked at.
/// </summary>
public sealed class PowerfulRoleTests
{
    private static readonly string[] Sources =
    [
        Path.Combine("src", "Platform", "Erp.Kernel.Infrastructure"),
        Path.Combine("src", "Modules", "Hrm", "Erp.Hrm.Infrastructure"),
    ];

    private static readonly Lazy<List<AccessManifest>> Manifests = new(() => [.. Sources.Select(f => AccessManifest.Load(Path.Combine(Root(), f, "Access")))]);

    private static readonly Lazy<List<string>> Codes = new(() =>
        [.. AccessSetup.HandWritten.Concat(Manifests.Value.SelectMany(m => m.Permissions)).Select(p => p.Code).Distinct(StringComparer.Ordinal)]);

    private static readonly Lazy<HashSet<string>> Sensitive = new(() =>
        AccessSetup.HandWritten.Concat(Manifests.Value.SelectMany(m => m.Permissions)).Where(p => p.IsSensitive).Select(p => p.Code).ToHashSet(StringComparer.Ordinal));

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Erp.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Erp.sln not found.");
    }

    /// <summary>The sensitive rights a shipped role gives beyond the everyday ones.</summary>
    private static List<string> Beyond(string role)
    {
        var everyday = AccessSetup.EverydayReach(Manifests.Value, Codes.Value);
        var parts = Manifests.Value.SelectMany(m => m.Roles).Where(r => r.Code == role).ToList();
        Assert.NotEmpty(parts);
        var except = parts.SelectMany(r => r.Except ?? []).SelectMany(p => AccessSetup.Matching(p, Codes.Value)).ToHashSet(StringComparer.Ordinal);
        var scopes = parts.SelectMany(r => r.Scopes ?? new Dictionary<string, string>()).DistinctBy(s => s.Key).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal);
        string? Reach(string code) => scopes.GetValueOrDefault(code[..code.LastIndexOf('.')]) ?? scopes.GetValueOrDefault("*");
        return [.. parts.SelectMany(r => r.Permissions).SelectMany(p => AccessSetup.Matching(p, Codes.Value)).Distinct(StringComparer.Ordinal)
            .Where(c => Sensitive.Value.Contains(c) && !except.Contains(c) && everyday.GetValueOrDefault(c) is var usual && usual != "all" && usual != Reach(c))];
    }

    [Theory]
    [Trait("Requirement", "FR-ADM-ROL-04")]
    [InlineData("employee")]
    [InlineData("business_user")]
    [InlineData("approver")]
    [InlineData("executive")]
    [InlineData("attendance_screen")]
    public void G28_R3450_a_role_over_ones_own_records_alone_is_not_powerful(string role) => Assert.Empty(Beyond(role));

    [Theory]
    [Trait("Requirement", "FR-ADM-ROL-04")]
    [InlineData("tenant_admin")]
    [InlineData("company_admin")]
    [InlineData("system_admin")]
    [InlineData("auditor")]
    [InlineData("line_manager")]
    [InlineData("hr_admin")]
    [InlineData("recruiter")]
    [InlineData("payroll_officer")]
    [InlineData("payroll_manager")]
    [InlineData("payroll_approver")]
    [InlineData("finance_approver")]
    [InlineData("case_officer")]
    [InlineData("case_auditor")]
    public void G28_R3450_every_role_that_reaches_other_people_or_the_set_up_is_powerful(string role) => Assert.NotEmpty(Beyond(role));

    /// <summary>
    /// The everyday rights with the reach "all" are about no person: today the list of courses. A new sensitive right the role Employee gives for everybody's records would make every role with it ordinary, so somebody
    /// looks at it first and adds it here with the reason.
    /// </summary>
    [Fact]
    [Trait("Requirement", "FR-ADM-ROL-04")]
    public void G28_R3450_an_everyday_right_reaches_beyond_ones_own_records_only_when_somebody_looked_at_it()
    {
        var wide = AccessSetup.EverydayReach(Manifests.Value, Codes.Value).Where(e => e.Value == "all" && Sensitive.Value.Contains(e.Key)).Select(e => e.Key);
        Assert.Equal(["hrm.courses.read"], wide.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void G28_R3450_without_the_module_that_ships_the_role_Employee_nothing_is_everyday() =>
        Assert.Empty(AccessSetup.EverydayReach([Manifests.Value[0]], Codes.Value));
}
