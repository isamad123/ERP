using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Domain.Entitlements;

namespace Erp.UnitTests.ControlPlane;

/// <summary>Slice S1.17b: who asks for and who approves each kind of platform request (FR-ADM-PLT-03, -10, -11; rulings Q7, Q8), and the customer health word (FR-ADM-PLT-01).</summary>
public sealed class PlatformRequestRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid Asker = Guid.NewGuid();
    private static readonly Guid Approver = Guid.NewGuid();

    [Fact]
    public void FR_ADM_PLT_10_only_adding_a_platform_admin_or_licensing_person_is_held()
    {
        Assert.True(PlatformRequestRules.IsHeldRole(PlatformRoles.PlatformAdmin));
        Assert.True(PlatformRequestRules.IsHeldRole(PlatformRoles.Licensing));
        Assert.All([PlatformRoles.Provisioning, PlatformRoles.Support, PlatformRoles.ReadOnly, "nonsense", null], r => Assert.False(PlatformRequestRules.IsHeldRole(r)));
    }

    [Theory]
    [InlineData(PlatformRequestKinds.UserCreate, PlatformRoles.PlatformAdmin, true)]
    [InlineData(PlatformRequestKinds.UserReset, PlatformRoles.Licensing, false)]
    [InlineData(PlatformRequestKinds.TenantSuspend, PlatformRoles.PlatformAdmin, true)]
    [InlineData(PlatformRequestKinds.TenantResume, PlatformRoles.Provisioning, false)]
    [InlineData(PlatformRequestKinds.EntitlementChange, PlatformRoles.Licensing, true)]
    [InlineData(PlatformRequestKinds.EntitlementChange, PlatformRoles.PlatformAdmin, true)]
    [InlineData(PlatformRequestKinds.EntitlementChange, PlatformRoles.Support, false)]
    [InlineData(PlatformRequestKinds.EntitlementChange, null, false)]
    public void FR_ADM_PLT_03_each_kind_is_approved_only_by_its_roles(string kind, string? role, bool may) =>
        Assert.Equal(may, PlatformRequestRules.MayApprove(kind, role));

    [Fact]
    public void FR_ADM_PLT_03_each_kind_is_asked_by_the_role_that_owns_the_duty()
    {
        Assert.Equal(PlatformPermissions.EntitlementsManage, PlatformRequestRules.AskPermission(PlatformRequestKinds.EntitlementChange));
        Assert.Equal(PlatformPermissions.TenantsLifecycle, PlatformRequestRules.AskPermission(PlatformRequestKinds.TenantSuspend));
        Assert.Equal(PlatformPermissions.UsersManage, PlatformRequestRules.AskPermission(PlatformRequestKinds.UserRole));
        Assert.All(PlatformRequestKinds.All, k => Assert.Contains(PlatformRoles.All, r => PlatformRoles.Allows(r, PlatformRequestRules.AskPermission(k)))); // every kind can be asked by somebody
        Assert.Throws<ArgumentOutOfRangeException>(() => PlatformRequestRules.AskPermission("delete_customer"));
    }

    [Fact]
    public void FR_XM_32_S117b_nobody_decides_their_own_request_nor_that_of_a_person_they_made_and_a_request_ends_after_seven_days()
    {
        var end = Now + PlatformRequestRules.Lifetime;
        Assert.Equal(TimeSpan.FromDays(7), PlatformRequestRules.Lifetime);
        string? Decide(string status = "pending", Guid? approver = null, string role = PlatformRoles.PlatformAdmin, bool touched = false, Guid? target = null, DateTimeOffset? at = null) =>
            PlatformRequestRules.Refusal(PlatformRequestKinds.UserCreate, status, Asker, target, end, approver ?? Approver, role, touched, at ?? Now);

        Assert.Null(Decide());
        Assert.Equal(PlatformRequestErrors.OwnRequest, Decide(approver: Asker));
        Assert.Equal(PlatformRequestErrors.OwnRequest, Decide(target: Approver)); // not the person it concerns either
        Assert.Equal(PlatformRequestErrors.AskerMadeApprover, Decide(touched: true));
        Assert.Equal(PlatformRequestErrors.MayNotApprove, Decide(role: PlatformRoles.Licensing));
        Assert.Equal(PlatformRequestErrors.NotPending, Decide(status: "applied"));
        Assert.Equal(PlatformRequestErrors.NotPending, Decide(status: "withdrawn"));
        Assert.Null(Decide(at: end.AddTicks(-1)));
        Assert.Equal(PlatformRequestErrors.Expired, Decide(at: end));
        Assert.Equal(PlatformRequestErrors.Expired, Decide(status: "expired"));
    }

    [Fact]
    public void G19_R_3723_an_approval_nobody_used_in_time_is_shown_as_expired_only_where_it_is_good_for_a_time()
    {
        string Shown(string kind, string status, double decidedDaysAgo) => PlatformRequestRules.ShownStatus(kind, status, Now, Now.AddDays(-decidedDaysAgo), Now);
        foreach (var kind in PlatformRequestKinds.All)
        {
            Assert.Equal(PlatformRequestStatuses.Approved, Shown(kind, "approved", 6.9));
            Assert.Equal(kind is PlatformRequestKinds.TenantMove or PlatformRequestKinds.TenantDelete or PlatformRequestKinds.LicenceClockReset ? "expired" : "approved", Shown(kind, "approved", 7));
            Assert.Equal("applied", Shown(kind, "applied", 30));
            Assert.Equal("expired", PlatformRequestRules.ShownStatus(kind, "pending", Now, null, Now));
        }
    }

    [Theory]
    [InlineData("active", "ready", LicenceStates.Active, 1, CustomerHealth.Healthy)]
    [InlineData("active", "ready", LicenceStates.Warning, 1, CustomerHealth.Attention)]
    [InlineData("active", "ready", LicenceStates.Grace, 1, CustomerHealth.Attention)]
    [InlineData("active", "ready", LicenceStates.ReadOnly, 1, CustomerHealth.Attention)]
    [InlineData("active", "ready", LicenceStates.Locked, 1, CustomerHealth.Critical)]
    [InlineData("active", "ready", null, 1, CustomerHealth.Attention)] // no licence installed
    [InlineData("active", "ready", LicenceStates.Active, 3, CustomerHealth.Healthy)]
    [InlineData("active", "ready", LicenceStates.Active, 4, CustomerHealth.Attention)] // the last backup is older than three days
    [InlineData("active", "ready", LicenceStates.Active, 0, CustomerHealth.Attention)] // none yet
    [InlineData("active", "maintenance", LicenceStates.Active, 1, CustomerHealth.Critical)]
    [InlineData("active", "retired", LicenceStates.Active, 1, CustomerHealth.Critical)]
    [InlineData("suspended", "ready", LicenceStates.Active, 1, CustomerHealth.Attention)]
    [InlineData("provisioning", "creating", null, 0, CustomerHealth.Attention)]
    public void FR_ADM_PLT_01_the_health_word_follows_the_state_licence_and_backup(string tenant, string database, string? licence, int backupDaysAgo, string expected) =>
        Assert.Equal(expected, CustomerHealth.Decide(tenant, database, licence, backupDaysAgo == 0 ? null : Now.AddDays(-backupDaysAgo), Now));
}
