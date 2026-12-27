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

    [Fact]
    public async Task FR_HRM_ATT_22_S190_a_screen_that_names_a_setting_is_left_out_while_it_is_off_and_the_setting_is_asked_once_and_only_when_a_licensed_screen_names_it()
    {
        const string sheets = """{"id":"sheets","path":"/sheets","labelKey":"nav.sheets","icon":"Clock","feature":"hrm.core","setting":"hrm.x"}""";
        const string more = """{"id":"more","path":"/more","labelKey":"nav.more","icon":"Clock","feature":"hrm.core","setting":"hrm.x"}""";
        var catalog = new MenuCatalog([Source("kernel", Home), Source("hrm", sheets + "," + more)]);
        var asked = new List<string>();
        Func<string, Task<bool>> Answer(bool on) => key =>
        {
            asked.Add(key);
            return Task.FromResult(on);
        };

        Assert.Equal(["home"], (await catalog.ForAsync(["hrm.core"], Answer(false))).Select(s => s.Id));
        Assert.Equal(["home", "sheets", "more"], (await catalog.ForAsync(["hrm.core"], Answer(true))).Select(s => s.Id));
        Assert.Equal(["hrm.x", "hrm.x"], asked);
        Assert.Equal(["home"], (await catalog.ForAsync(["inv.core"], Answer(true))).Select(s => s.Id));
        Assert.Equal(2, asked.Count);
    }

    [Theory]
    [InlineData(Home + "," + Home)]
    [InlineData("""{"id":"x","path":"/x","labelKey":"","icon":"House"}""")]
    public void S178b_a_manifest_with_a_repeated_or_incomplete_screen_is_refused(string screens) =>
        Assert.Throws<InvalidOperationException>(() => new MenuCatalog([Source("kernel", screens)]));
}
