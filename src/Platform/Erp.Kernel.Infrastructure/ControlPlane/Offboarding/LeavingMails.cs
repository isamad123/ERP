using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Infrastructure.Notifications.Email;

namespace Erp.Kernel.Infrastructure.ControlPlane.Offboarding;

/// <summary>
/// The two messages to the contact of a customer who leaves (slice G19): each holds the English and the Urdu text, because the vendor does not know which one the contact reads. The words are server texts
/// (<c>Erp.Kernel.Contracts/Platform/Localization/leaving.*.json</c>).
/// </summary>
internal static class LeavingMails
{
    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> Texts = new(() => new[] { "en", "ur" }.ToDictionary(l => l, Load, StringComparer.Ordinal));

    private static IReadOnlyDictionary<string, string> Load(string language)
    {
        using var stream = typeof(LeavingMails).Assembly.GetManifestResourceStream($"Erp.Kernel.Leaving.{language}.json") ?? throw new InvalidOperationException($"leaving.{language}.json is not embedded.");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }

    private static string Text(string language, string key, params (string Name, string Value)[] values) =>
        values.Aggregate(Texts.Value[language]["platform.leaving." + key], (text, v) => text.Replace("{" + v.Name + "}", v.Value, StringComparison.Ordinal));

    private static string Day(string language, DateOnly day) => day.ToString("d MMMM yyyy", CultureInfo.GetCultureInfo(language == "ur" ? "ur-PK" : "en-GB"));

    public static OutgoingEmail Closed(string from, string to, string name, string customer, DateOnly notBefore) =>
        Compose(from, to, "closed", customer, string.Empty, null, language => [Text(language, "greeting", ("name", name)), Text(language, "closed.body", ("customer", customer)), Text(language, "closed.when", ("day", Day(language, notBefore))),
            Text(language, "closed.stay")]);

    public static OutgoingEmail Deleted(string from, string to, string name, string customer, string number, DateTimeOffset at, DateOnly? outside, string certificate) =>
        Compose(from, to, "deleted", customer, number, certificate, language =>
        {
            var lines = new List<string> { Text(language, "greeting", ("name", name)), Text(language, "deleted.body", ("customer", customer), ("day", Day(language, DateOnly.FromDateTime(at.UtcDateTime)))) };
            if (outside is { } until)
            {
                lines.Add(Text(language, "deleted.outside", ("day", Day(language, until))));
            }

            lines.Add(Text(language, "deleted.keep"));
            return lines;
        });

    private static OutgoingEmail Compose(string from, string to, string kind, string customer, string number, string? attached, Func<string, List<string>> lines)
    {
        var text = new StringBuilder();
        var html = new StringBuilder();
        foreach (var language in new[] { "en", "ur" })
        {
            var own = lines(language);
            text.AppendJoin("\n\n", own).Append("\n\n");
            html.Append(CultureInfo.InvariantCulture, $"<div lang=\"{language}\" dir=\"{(language == "ur" ? "rtl" : "ltr")}\">").AppendJoin(string.Empty, own.Select(l => $"<p>{WebUtility.HtmlEncode(l)}</p>")).Append("</div>");
        }

        if (attached is not null)
        {
            text.Append("----------\n").Append(attached).Append("\n----------\n");
            html.Append(CultureInfo.InvariantCulture, $"<hr><pre dir=\"ltr\">{WebUtility.HtmlEncode(attached)}</pre><hr>");
        }

        var domain = from.Contains('@', StringComparison.Ordinal) ? from[(from.IndexOf('@', StringComparison.Ordinal) + 1)..] : "localhost";
        return new OutgoingEmail("Platform console", from, null, to, Text("en", kind + ".subject", ("customer", customer), ("number", number)), text.ToString(), html.ToString(), $"<leaving.{Guid.NewGuid():N}@{domain}>");
    }
}
