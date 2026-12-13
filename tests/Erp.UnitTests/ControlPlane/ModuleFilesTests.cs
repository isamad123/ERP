using Erp.Kernel.Infrastructure.ControlPlane.Migration;

namespace Erp.UnitTests.ControlPlane;

/// <summary>
/// Slice S1.63a review H1 (FR-KRN-TEN-11, FR-ADM-OPS-09): a module is pending when the database has not run every file of the release, decided by the set of
/// file names, never by the highest name (names sort by slice, not by time).
/// </summary>
public sealed class ModuleFilesTests
{
    private static MigrationScript S(string version, string module = "kernel", string slug = "design") =>
        new($"/m/V{version}__{module}__{slug}.sql", $"V{version}__{module}__{slug}.sql", module, version);

    [Fact]
    public void FR_KRN_TEN_11_a_new_file_named_below_the_highest_one_makes_the_module_pending()
    {
        var installed = ModuleFiles.Of([S("202611155508"), S("202611150100")])["kernel"];
        var release = ModuleFiles.Of([S("202611155508"), S("202611150100"), S("202611152316", slug: "design_s1_19c")])["kernel"];
        Assert.Equal(installed.Version, release.Version); // the highest name did not move
        Assert.True(ModuleFiles.Pending(release, installed.Count, installed.Digest));
    }

    [Fact]
    public void FR_KRN_TEN_11_the_same_set_in_any_order_is_not_pending_and_a_database_ahead_of_the_host_is_not_pending()
    {
        var a = ModuleFiles.Of([S("202611150100"), S("202611155508")])["kernel"];
        var b = ModuleFiles.Of([S("202611155508"), S("202611150100")])["kernel"];
        Assert.Equal(a, b);
        Assert.False(ModuleFiles.Pending(b, a.Count, a.Digest));
        var ahead = ModuleFiles.Of([S("202611150100"), S("202611155508"), S("202612010000")])["kernel"];
        Assert.False(ModuleFiles.Pending(b, ahead.Count, ahead.Digest)); // a newer release's database seen from an older host
    }

    [Fact]
    public void FR_KRN_TEN_11_a_module_with_nothing_recorded_is_pending_and_modules_are_kept_apart()
    {
        var files = ModuleFiles.Of([S("202611150100"), S("202611150200", module: "hrm")]);
        Assert.True(ModuleFiles.Pending(files["kernel"], null, null));
        Assert.Equal(1, files["kernel"].Count);
        Assert.Equal(1, files["hrm"].Count);
        Assert.NotEqual(files["kernel"].Digest, files["hrm"].Digest);
    }
}
