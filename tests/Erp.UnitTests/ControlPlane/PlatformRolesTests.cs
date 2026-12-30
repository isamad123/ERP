using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;

namespace Erp.UnitTests.ControlPlane;

/// <summary>Slice S1.17a (FR-ADM-PLT-10, rulings Q3 and Q4): the fixed platform role matrix and the session rules.</summary>
public sealed class PlatformRolesTests
{
    [Fact]
    public void FR_ADM_PLT_10_provisioning_licensing_and_support_never_share_a_duty()
    {
        var duties = new Dictionary<string, string>
        {
            [PlatformPermissions.TenantsProvision] = PlatformRoles.Provisioning,
            [PlatformPermissions.TenantsLifecycle] = PlatformRoles.Provisioning,
            [PlatformPermissions.EntitlementsManage] = PlatformRoles.Licensing,
            [PlatformPermissions.Backups] = PlatformRoles.Support,
            [PlatformPermissions.UsersManage] = PlatformRoles.PlatformAdmin,
            [PlatformPermissions.TenantsLegalHold] = PlatformRoles.PlatformAdmin, // S1.17b, ruling Q8
            [PlatformPermissions.TenantsDelete] = PlatformRoles.PlatformAdmin, // G19 (R-3372): provisioning asks, a platform admin starts
        };
        foreach (var (permission, only) in duties)
        {
            Assert.Equal([only], PlatformRoles.All.Where(r => PlatformRoles.Allows(r, permission)));
        }

        Assert.All(PlatformRoles.All, r => Assert.True(PlatformRoles.Allows(r, PlatformPermissions.TenantsRead)));
        Assert.DoesNotContain(PlatformRoles.PermissionsOf(PlatformRoles.ReadOnly), p => p is not (PlatformPermissions.TenantsRead or PlatformPermissions.AuditRead));
        Assert.False(PlatformRoles.Allows("super_user", PlatformPermissions.TenantsRead));
        Assert.False(PlatformRoles.Allows(null, PlatformPermissions.TenantsRead));
        Assert.Empty(PlatformRoles.PermissionsOf("super_user"));
    }

    [Fact]
    public void FR_ADM_PLT_10_a_session_ends_idle_after_15_minutes_and_absolutely_after_8_hours()
    {
        var start = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var end = start.AddMinutes(PlatformSignInPolicy.AbsoluteMinutes);
        Assert.Null(PlatformSignInPolicy.EndReason(start.AddMinutes(14).AddSeconds(59), start, end, null));
        Assert.Equal("idle_timeout", PlatformSignInPolicy.EndReason(start.AddMinutes(15), start, end, null));
        Assert.Equal("absolute_timeout", PlatformSignInPolicy.EndReason(end, end.AddMinutes(-1), end, null));
        Assert.Equal("revoked", PlatformSignInPolicy.EndReason(start, start, end, start));
        Assert.Equal(480, PlatformSignInPolicy.AbsoluteMinutes);
        Assert.Equal(5, PlatformSignInPolicy.Password.LockoutThreshold);
        Assert.Equal(15, PlatformSignInPolicy.Password.LockoutMinutes);
    }

    [Theory]
    [InlineData("ops@vendor.example", true)]
    [InlineData("a.b@sub.vendor.example", true)]
    [InlineData("no-at-sign.example", false)]
    [InlineData("two@@vendor.example", false)]
    [InlineData("space @vendor.example", false)]
    [InlineData("ops@vendor", false)]
    [InlineData("ops@vendor.", false)]
    [InlineData("", false)]
    public void FR_ADM_PLT_10_a_platform_user_needs_a_plausible_email(string email, bool valid) =>
        Assert.Equal(valid, PlatformEmails.IsValid(email));
}
