using System.Reflection;
using System.Text.Json;

namespace Erp.Kernel.Application.Identity;

/// <summary>A module's menu manifest (its embedded <c>Access/menu.json</c>), registered by the API host.</summary>
public sealed record MenuSource(string Json);

/// <summary>One screen of a module as the web shell draws it (slice S1.78b). <paramref name="Setting"/> (S1.90, R-2736, additive): a yes/no setting; the screen is left out while it is off in all of
/// the person's companies. It decides what is shown, never what is allowed: the module's own addresses check the setting. The path, permission and licence feature of a screen are declarations, not secrets: the server checks every request again.</summary>
public sealed record MenuScreen(
    string Id,
    string Path,
    string LabelKey,
    string Icon,
    string? Group = null,
    string? Permission = null,
    IReadOnlyList<string>? OrPermissions = null,
    string? Feature = null,
    bool? AllowedWhenLocked = null,
    string? Setting = null)
{
    /// <summary>G24 (R-3861): <c>also</c>: a person who left and has the limited sign-in gets the screen too; <c>only</c>: nobody else does. Without it a leaver never sees it, and its addresses refuse them.</summary>
    public string? Leavers { get; init; }
}

/// <summary>
/// The screens of every module, in the order the modules are registered and, within one, the order of its manifest (which is the menu order).
/// A module adds its screens by shipping a manifest; the web shell needs no change.
/// </summary>
public sealed class MenuCatalog
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public MenuCatalog(IEnumerable<MenuSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var all = new List<MenuScreen>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            var manifest = JsonSerializer.Deserialize<Manifest>(source.Json, Options) ?? throw new InvalidOperationException("menu.json is empty");
            foreach (var screen in manifest.Screens ?? [])
            {
                if (string.IsNullOrEmpty(screen.Id) || string.IsNullOrEmpty(screen.Path) || string.IsNullOrEmpty(screen.LabelKey) || string.IsNullOrEmpty(screen.Icon) || !ids.Add(screen.Id))
                {
                    throw new InvalidOperationException($"menu.json of {manifest.Module}: screen '{screen.Id}' is incomplete or its id is used twice");
                }

                all.Add(screen);
            }
        }

        Screens = all;
    }

    public IReadOnlyList<MenuScreen> Screens { get; }

    /// <summary>The screens of licensed modules: an unlicensed one is left out, so its address is "not found" like any other (FR-KRN-ENT-03). <paramref name="leaver"/>: for a person who left (G24).</summary>
    public IReadOnlyList<MenuScreen> For(IEnumerable<string> features, bool leaver = false)
    {
        var licensed = features.ToHashSet(StringComparer.Ordinal);
        return Screens.Where(s => (s.Feature is null || licensed.Contains(s.Feature)) && (leaver ? s.Leavers is "also" or "only" : s.Leavers is not "only")).ToList();
    }

    /// <summary>
    /// The licensed screens, less those whose setting is off (S1.90, R-2736). <paramref name="isOn"/> is asked once per setting, and only when a licensed screen names one, so a customer
    /// without such a screen pays nothing for it.
    /// </summary>
    public async Task<IReadOnlyList<MenuScreen>> ForAsync(IEnumerable<string> features, Func<string, Task<bool>> isOn, bool leaver = false)
    {
        ArgumentNullException.ThrowIfNull(isOn);
        var screens = For(features, leaver);
        var off = new HashSet<string>(StringComparer.Ordinal);
        foreach (var setting in screens.Where(s => s.Setting is not null).Select(s => s.Setting!).Distinct(StringComparer.Ordinal))
        {
            if (!await isOn(setting).ConfigureAwait(false))
            {
                off.Add(setting);
            }
        }

        return off.Count == 0 ? screens : [.. screens.Where(s => s.Setting is null || !off.Contains(s.Setting))];
    }

    public static string Embedded(Assembly assembly, string name)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        using var stream = assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"{name} is not embedded in {assembly.GetName().Name}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed record Manifest(string Module, IReadOnlyList<MenuScreen>? Screens);
}
