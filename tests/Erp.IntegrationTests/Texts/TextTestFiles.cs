using System.Text.Json;

namespace Erp.IntegrationTests.Texts;

/// <summary>
/// The shipped texts of the test hosts (slice S1.19c): a small <c>shipped-texts.json</c> written once per run, so the text override service has a
/// catalogue to check against without a web build. Every test host points <c>Texts:ShippedPath</c> at it (<c>TenancyFixture.StartAppAsync</c>).
/// </summary>
public static class TextTestFiles
{
    public const string Plain = "test.plain";
    public const string Count = "test.count";
    public const string Greet = "test.greet";
    public const string Mode = "test.mode";
    public const string ServerTitle = "errors.test.title";
    public const string LabelName = "fields.test.name";

    /// <summary>A real menu text, so the browser scenario can see the wording take effect on a screen.</summary>
    public const string MenuText = "nav.languages";

    private static readonly Lazy<string> File = new(Write);

    public static string Path => File.Value;

    private static string Write()
    {
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "erp-shipped-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = System.IO.Path.Combine(folder, "shipped-texts.json");
        var data = new
        {
            web = new
            {
                en = new Dictionary<string, string> { [Plain] = "Home", [Count] = "{count, plural, one {# task} other {# tasks}}", [Greet] = "Hello {name}", [Mode] = "{kind, select, a {A} b {B} other {C}}", [MenuText] = "Languages" },
                ur = new Dictionary<string, string> { [Plain] = "ہوم", [Count] = "{count, plural, one {# کام} other {# کام}}", [Greet] = "ہیلو {name}", [Mode] = "{kind, select, a {ا} b {ب} other {ج}}", [MenuText] = "زبانیں" },
            },
            server = new
            {
                en = new Dictionary<string, string> { [ServerTitle] = "Problem {code}", ["errors.hrm.pay.input.own_pay"] = "You cannot enter inputs to your own pay." },
                ur = new Dictionary<string, string> { [ServerTitle] = "مسئلہ {code}" },
            },
            label = new
            {
                en = new Dictionary<string, string> { [LabelName] = "Name" },
                ur = new Dictionary<string, string> { [LabelName] = "نام" },
            },
        };
        System.IO.File.WriteAllText(path, JsonSerializer.Serialize(data));
        return path;
    }
}
