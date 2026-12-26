using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Application.Settings;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Releases;

namespace Erp.UnitTests.ControlPlane;

/// <summary>The pure rules of slice S1.74a2 (CR-164): licence service bodies and consent (ENT-11), accent colours (TEN-08), built-in trust (ENT-02), maintenance block (ENT-09), tenant move kind (TEN-06).</summary>
public sealed class S174a2UnitTests
{
    private static byte[] Body(object value) => JsonSerializer.SerializeToUtf8Bytes(value);

    [Fact]
    public void FR_KRN_ENT_11_an_activation_names_only_the_licence_id_and_version()
    {
        var id = Guid.CreateVersion7();
        var parsed = LicenceServiceProtocol.ParseActivation(LicenceServiceProtocol.ActivationBody(id, 3));
        Assert.Equal(new ActivationRequest(id, 3), parsed.Value);
        Assert.Equal(new ActivationRequest(null, 1), LicenceServiceProtocol.ParseActivation(LicenceServiceProtocol.ActivationBody(null, 1)).Value);
        foreach (var bad in new object[] { new { version = 0 }, new { licence_id = "x", version = 1 }, new { licence_id = id, version = 1, tenant = "acme" }, new[] { 1 } })
        {
            Assert.Equal(LicenceServiceErrors.BodyInvalid, LicenceServiceProtocol.ParseActivation(Body(bad)).Error);
        }

        Assert.Equal(LicenceServiceErrors.BodyInvalid, LicenceServiceProtocol.ParseActivation(Encoding.UTF8.GetBytes("not json")).Error);
    }

    [Fact]
    public void FR_KRN_ENT_11_a_usage_report_carries_whole_counts_of_known_meters_only()
    {
        var counts = new Dictionary<string, long> { ["active_users"] = 12, ["storage_bytes"] = 1_000_000 };
        var body = LicenceServiceProtocol.UsageBody("202612", counts);
        Assert.Equal(["period", "readings"], JsonNode.Parse(body)!.AsObject().Select(p => p.Key));
        var parsed = LicenceServiceProtocol.ParseUsage(body).Value!;
        Assert.Equal(("202612", 12L, 1_000_000L), (parsed.Period, parsed.Counts["active_users"], parsed.Counts["storage_bytes"]));
        foreach (var bad in new object[]
                 {
                     new { period = "202613", readings = new { active_users = 1 } },
                     new { period = "202612", readings = new { } },
                     new { period = "202612", readings = new { employee_names = 1 } },
                     new { period = "202612", readings = new { active_users = 1.5 } },
                     new { period = "202612", readings = new { active_users = -1 } },
                     new { period = "202612", readings = new { active_users = 1 }, note = "x" },
                 })
        {
            Assert.Equal(LicenceServiceErrors.BodyInvalid, LicenceServiceProtocol.ParseUsage(Body(bad)).Error);
        }
    }

    [Fact]
    public void FR_KRN_ENT_11_withdrawing_consent_is_immediate_and_giving_it_is_held()
    {
        var on = JsonDocument.Parse("true").RootElement;
        var off = JsonDocument.Parse("false").RootElement;
        Assert.False(LicenceConsent.IsWithdrawal(LicenceConsent.UsageReporting, on));
        Assert.True(LicenceConsent.IsWithdrawal(LicenceConsent.UsageReporting, off));
        Assert.True(LicenceConsent.IsWithdrawal(LicenceConsent.OnlineActivation, null)); // a reset goes back to the default, off
        Assert.False(LicenceConsent.IsWithdrawal("itg.export.watermark", off)); // other held settings are held both ways
        Assert.Equal(LicenceServiceStates.NotRegistered, LicenceServiceStates.Of(401));
        Assert.Equal(LicenceServiceStates.Reported, LicenceServiceStates.Of(200));
        Assert.Equal(LicenceServiceStates.NotConfigured, LicenceServiceStates.Of(503));
        Assert.Equal(LicenceServiceStates.Refused, LicenceServiceStates.Of(404));
    }

    [Fact]
    public void FR_KRN_TEN_08_accent_colours_must_reach_AA_contrast_and_the_rule_uses_the_light_theme_background_token()
    {
        var tokens = JsonNode.Parse(File.ReadAllText(Path.Combine(Root(), "web", "packages", "ui", "tokens", "tokens.json")))!;
        Assert.Equal(BrandingColours.ShellBackground, tokens["themes"]!["light"]!["color-bg"]!.GetValue<string>());
        Assert.Equal(21m, BrandingColours.Ratio("#000000", "#ffffff"));
        Assert.Null(BrandingColours.Problem("#1d4ed8", "#ffffff"));
        Assert.Equal(BrandingColours.TooLight, BrandingColours.Problem("#ffff00", null));
        Assert.Equal(BrandingColours.TextContrast, BrandingColours.Problem("#1d4ed8", "#2563eb"));
        Assert.Null(BrandingColours.Problem(string.Empty, string.Empty)); // empty keeps the standard colours
        Assert.False(BrandingColours.IsColour("#FFFFFF"));
    }

    [Fact]
    public void FR_KRN_TEN_08_S179d_a_new_colour_is_judged_against_the_page_and_a_saved_one_is_still_served()
    {
        // #767676 reaches 4.5 to 1 on a white card, not on the redesign's page colour.
        Assert.Equal(BrandingColours.TooLight, BrandingColours.Problem("#767676", "#ffffff"));
        Assert.Null(BrandingColours.Problem("#767676", "#ffffff", BrandingColours.CardSurface));
    }

    [Fact]
    public void FR_KRN_ENT_02_the_repository_builds_no_vendor_key_into_the_release_and_a_key_is_trusted_only_for_its_purpose()
    {
        Assert.Equal(0, EntitlementTrust.Embedded.Count);
        var trust = EntitlementTrust.Of([("k1", [1, 2, 3], "entitlement"), ("r1", [4, 5], "revocation")]);
        Assert.NotNull(trust.PublicKey("k1"));
        Assert.Null(trust.PublicKey("k1", "revocation"));
        Assert.NotNull(trust.PublicKey("r1", "revocation"));
        Assert.Null(trust.PublicKey("r1"));
        Assert.Throws<InvalidDataException>(() => EntitlementTrust.Parse("{}"));
    }

    [Fact]
    public void FR_KRN_ENT_02_review_H1_a_release_built_with_vendor_keys_starts_only_on_premises()
    {
        var builtIn = EntitlementTrust.Of([("vendor-1", [1, 2, 3], "entitlement")]);
        Assert.Equal(Erp.Kernel.Infrastructure.ControlPlane.DeploymentModes.OnPrem, Erp.Kernel.Infrastructure.ControlPlane.DeploymentModes.FromSetting("on_prem", builtIn));
        foreach (var setting in new[] { "saas", "", null })
        {
            Assert.Contains("on-premises", Assert.Throws<InvalidOperationException>(() => Erp.Kernel.Infrastructure.ControlPlane.DeploymentModes.FromSetting(setting, builtIn)).Message,
                StringComparison.Ordinal);
        }

        // The repository's build carries no vendor key: SaaS is the default there, and a typing mistake is refused in both.
        var none = EntitlementTrust.Of([]);
        Assert.Equal("saas", Erp.Kernel.Infrastructure.ControlPlane.DeploymentModes.FromSetting(null, none));
        Assert.Throws<InvalidOperationException>(() => Erp.Kernel.Infrastructure.ControlPlane.DeploymentModes.FromSetting("onprem", none));
    }

    [Fact]
    public void FR_KRN_ENT_09_a_release_newer_than_the_maintenance_end_is_blocked()
    {
        var released = new DateOnly(2027, 3, 1);
        Assert.False(ReleaseMaintenance.IsBlocked(null, released));
        Assert.False(ReleaseMaintenance.IsBlocked(released, released));
        Assert.True(ReleaseMaintenance.IsBlocked(released.AddDays(-1), released));
    }

    [Fact]
    public void FR_KRN_TEN_06_a_tenant_move_is_a_held_platform_request()
    {
        Assert.Contains(PlatformRequestKinds.TenantMove, PlatformRequestKinds.All);
        Assert.Equal(PlatformPermissions.TenantsLifecycle, PlatformRequestRules.AskPermission(PlatformRequestKinds.TenantMove));
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [Fact]
    public async Task FR_KRN_ENT_08_review_L8_a_licence_upload_in_a_test_copy_is_refused_with_its_own_reason()
    {
        var options = new Erp.Kernel.Infrastructure.ControlPlane.ControlPlaneOptions { ConnectionString = "Host=unused", DeploymentMode = Erp.Kernel.Infrastructure.ControlPlane.DeploymentModes.OnPrem };
        var upload = new Erp.Kernel.Infrastructure.Entitlements.LicenceUpload(options, null!, null!, null!, new CopyContext(), null!, null!, null!);
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => upload.UploadAsync("{}", TestContext.Current.CancellationToken));
        Assert.Equal("errors.licence.upload_in_copy", refused.Message);
    }

    private sealed class CopyContext : Erp.BuildingBlocks.Application.Tenancy.ITenantContext
    {
        public bool IsResolved => true;

        public string TenantCode => "acme-uat";

        public Erp.BuildingBlocks.Application.Tenancy.TenantAccessMode AccessMode => default;

        public IReadOnlySet<string> InstalledModules => new HashSet<string>();

        public string EnvironmentType => "uat";
    }
}
