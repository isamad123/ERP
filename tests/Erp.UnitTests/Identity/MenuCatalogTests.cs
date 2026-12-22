using Erp.Kernel.Application.Identity;

namespace Erp.UnitTests.Identity;

/// <summary>Slice S1.78b (FR-KRN-ENT-03, FR-UX-IA-01): the menu the server gives the web shell.</summary>
public sealed class MenuCatalogTests
{
    private static MenuSource Source(string module, string screens) => new($$"""{"module":"{{module}}","screens":[{{screens}}]}""");

    private const string Home = """{"id":"home","path":"/","labelKey":"nav.home","icon":"House","group":"home"}""";
    private const string Stock = """{"id":"stock","path":"/stock","labelKey":"nav.stock","icon":"Package","group":"administration","feature":"inv.core","permission":"inv.items.read"}""";

    [Fact]
    public void FR_UX_IA_01_S178b_a_module_registered_only_on_the_server_appears_in_the_menu_in_registration_order()
    {
        var catalog = new MenuCatalog([Source("kernel", Home), Source("inventory", Stock)]);

        Assert.Equal(["home", "stock"], catalog.For(["inv.core"]).Select(s => s.Id));
    }

    [Fact]
    public void FR_KRN_ENT_03_S178b_a_screen_of_an_unlicensed_module_is_not_served()
    {
        var catalog = new MenuCatalog([Source("kernel", Home), Source("inventory", Stock)]);

        Assert.Equal(["home"], catalog.For(["hrm.core"]).Select(s => s.Id));
    }

    [Theory]
    [InlineData(Home + "," + Home)]
    [InlineData("""{"id":"x","path":"/x","labelKey":"","icon":"House"}""")]
    public void S178b_a_manifest_with_a_repeated_or_incomplete_screen_is_refused(string screens) =>
        Assert.Throws<InvalidOperationException>(() => new MenuCatalog([Source("kernel", screens)]));
}
