namespace Erp.IntegrationTests.Access;

/// <summary>Rights for one company beside rights for another (S1.84c, R-2600; FR-KRN-IAM-12), as an administrator of the customer gives them.</summary>
internal static class ElsewhereSupport
{
    /// <summary>Gives the person a role with these permissions for one company, or for all companies.</summary>
    public static async Task GiveAsync(this AccessHarness h, Guid user, Guid? company, CancellationToken ct, params string[] permissions) =>
        await h.AssignAsync(user, await h.RoleAsync(ct, permissions, [("*", "all")]), company, h.Today.AddDays(-1), null, ct);

    /// <summary>Gives the person a shipped role for a company they have nothing else to do with.</summary>
    public static async Task GiveElsewhereAsync(this AccessHarness h, Guid user, string role, CancellationToken ct) =>
        await h.AssignAsync(user, await h.RoleIdAsync(role, ct), await h.CompanyAsync(ct), h.Today.AddDays(-1), null, ct);
}
