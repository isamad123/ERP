using System.Text.Json;
using Erp.Kernel.Application.Settings;
using Erp.Kernel.Infrastructure.Settings;

namespace Erp.UnitTests.Settings;

/// <summary>Slice X2 (R-3343; floor rule R-1251, FR-ADM-SET-04): which way a security setting loosens. The list is complete: a new setting of a security area fails here until it is decided.</summary>
public sealed class SecurityFloorTests
{
    [Fact]
    public void X2_R3343_every_security_setting_says_which_way_it_loosens_or_why_it_is_no_floor()
    {
        var settings = SettingsManifest.Kernel.Settings;
        var security = settings.Where(s => s.Area.StartsWith("security", StringComparison.Ordinal)).Select(s => s.Key).ToList();
        Assert.True(security.Count > 30);
        var undecided = security.Except(SecurityFloors.Keys, StringComparer.Ordinal).Except(SecurityFloors.WithoutFloor.Keys, StringComparer.Ordinal).ToList();
        Assert.True(undecided.Count == 0, "Say in SecurityFloors which way these loosen, or why they protect nothing by themselves: " + string.Join(", ", undecided));
        Assert.Empty(SecurityFloors.Keys.Concat(SecurityFloors.WithoutFloor.Keys).Except(settings.Select(s => s.Key), StringComparer.Ordinal));
        Assert.Empty(SecurityFloors.Keys.Intersect(SecurityFloors.WithoutFloor.Keys, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("iam.password.min_length", "10", "8", true)]
    [InlineData("iam.password.min_length", "10", "12", false)]
    [InlineData("iam.password.expiry_days", "90", "0", true)] // 0: never
    [InlineData("iam.password.expiry_days", "0", "90", false)]
    [InlineData("iam.password.expiry_days", "90", "120", true)]
    [InlineData("iam.lockout.threshold", "5", "10", true)]
    [InlineData("iam.lockout.threshold", "5", "3", false)]
    [InlineData("iam.lockout.minutes", "15", "5", true)]
    [InlineData("iam.session.idle_minutes", "30", "31", true)]
    [InlineData("iam.session.idle_minutes", "30", "30", false)]
    [InlineData("iam.mfa.required", "true", "false", true)]
    [InlineData("iam.mfa.required", "false", "true", false)]
    [InlineData("iam.mfa.allowed_methods", "[\"totp\"]", "[\"totp\",\"email\"]", true)]
    [InlineData("iam.mfa.allowed_methods", "[\"totp\",\"email\"]", "[\"totp\"]", false)]
    [InlineData("iam.device.trusted_functions", "[\"payslip\"]", "[]", true)]
    [InlineData("iam.device.trusted_functions", "[]", "[\"payslip\"]", false)]
    [InlineData("iam.device.compromised_action", "\"block\"", "\"flag\"", true)]
    [InlineData("iam.device.compromised_action", "\"allow\"", "\"block\"", false)]
    [InlineData("iam.password.min_length", "null", "8", true)] // what cannot be compared waits
    [InlineData("hrm.att.location_enabled", "false", "true", false)] // no floor
    public void X2_R3343_a_change_loosens_in_one_direction(string key, string before, string after, bool loosens)
    {
        using var old = JsonDocument.Parse(before);
        using var next = JsonDocument.Parse(after);
        Assert.Equal(loosens, SecurityFloors.Loosens(key, old.RootElement, next.RootElement));
    }
}
