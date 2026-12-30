using System.Text.Json;

namespace Erp.UnitTests.Sync;

/// <summary>
/// Every event that is pushed to phones has a title of its own on the phone in both languages (slice S1.76c, R-1814; FR-HRM-NTF-02, NTF-06): the push carries only the key
/// <c>notifications.push.&lt;event&gt;</c>, and an event the app has no text for shows "You have a new notification". An announcement and its reminder are pushed (slice S1.72 item 16).
/// </summary>
[Trait("Requirement", "FR-HRM-NTF-02")]
public sealed class PushEventTextTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Erp.sln not found");
    }

    private static List<string> PushEvents() =>
        [.. Directory.EnumerateFiles(Path.Combine(Root(), "src"), "notification-events.json", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .SelectMany(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement.GetProperty("events").EnumerateArray())
            .Where(e => e.TryGetProperty("push", out var push) && push.GetBoolean())
            .Select(e => e.GetProperty("code").GetString()!)];

    /// <summary>The title a phone is sent for an event: its general one (part G12, R-3642) or the event's own.</summary>
    private static List<string> PushTitles() =>
        [.. Directory.EnumerateFiles(Path.Combine(Root(), "src"), "notification-events.json", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .SelectMany(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement.GetProperty("events").EnumerateArray())
            .Where(e => e.TryGetProperty("push", out var push) && push.GetBoolean())
            .Select(e => e.TryGetProperty("push_title", out var title) ? title.GetString()! : e.GetProperty("code").GetString()!).Distinct()];

    [Fact]
    public void FR_HRM_NTF_02_S176c_announcements_and_their_reminders_are_pushed()
    {
        var events = PushEvents();
        Assert.Contains("hrm.announcement.published", events);
        Assert.Contains("hrm.announcement.reminder", events);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("ur")]
    public void FR_HRM_NTF_02_S176c_every_pushed_event_has_its_title_on_the_phone(string language)
    {
        var texts = Directory.EnumerateFiles(Path.Combine(Root(), "mobile", "packages", "i18n", "messages"), $"*.{language}.json")
            .SelectMany(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement.EnumerateObject()).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        Assert.All(PushTitles(), code => Assert.Contains("notifications.push." + code, texts));
    }
}
