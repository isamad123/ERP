using System.Text.Json;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Infrastructure.Settings;

/// <summary>
/// Keeps the language settings consistent (slice S1.19a, ruling Q5): English is always enabled (it is the language every text exists
/// in), and the default and fallback languages must be enabled ones. One guard per key; each reads the customer's current values of the
/// other keys, so the order of changes cannot leave a disabled language as the default.
/// </summary>
internal sealed class LanguageSettingGuard(string key, ISettings settings) : ISettingChangeGuard
{
    public const string EnglishRequired = "errors.cfg.language.english_required";
    public const string NotEnabled = "errors.cfg.language.not_enabled";
    public const string InUse = "errors.cfg.language.in_use";

    public string Key => key;

    public async Task<string?> ProblemAsync(Guid? companyId, JsonElement? newValue, CancellationToken cancellationToken)
    {
        if (key == KernelSettingKeys.LocLanguagesEnabled)
        {
            var enabled = Languages(newValue);
            if (enabled is not null && !enabled.Contains("en"))
            {
                return EnglishRequired;
            }

            if (enabled is null)
            {
                return null; // a reset goes back to the product default (en, ur)
            }

            var customerDefault = await Current(KernelSettingKeys.LocLanguageDefault, cancellationToken).ConfigureAwait(false);
            var fallback = await Current(KernelSettingKeys.LocLanguageFallback, cancellationToken).ConfigureAwait(false);
            return enabled.Contains(customerDefault) && enabled.Contains(fallback) ? null : InUse;
        }

        // default or fallback: the new value (null = reset to the inherited value) must be enabled.
        var wanted = newValue is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
        if (wanted is null)
        {
            return null;
        }

        var current = (await settings.GetAsync(KernelSettingKeys.LocLanguagesEnabled, SettingContext.Customer, cancellationToken).ConfigureAwait(false)).Value;
        var list = Languages(current) ?? ["en", "ur"];
        return list.Contains(wanted) ? null : NotEnabled;
    }

    private async Task<string> Current(string settingKey, CancellationToken cancellationToken) =>
        (await settings.GetAsync(settingKey, SettingContext.Customer, cancellationToken).ConfigureAwait(false)).Value.GetString() ?? "en";

    private static List<string>? Languages(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToList() : null;
}

/// <summary>Registers the guards of the three language settings (slice S1.19a).</summary>
public static class LanguageSettingGuards
{
    public static IServiceCollection AddLanguageSettingGuards(this IServiceCollection services)
    {
        foreach (var key in new[] { KernelSettingKeys.LocLanguagesEnabled, KernelSettingKeys.LocLanguageDefault, KernelSettingKeys.LocLanguageFallback })
        {
            services.AddScoped<ISettingChangeGuard>(sp => new LanguageSettingGuard(key, sp.GetRequiredService<ISettings>()));
        }

        return services;
    }
}

/// <summary>
/// S1.74a-r1 (FR-KRN-TEN-08, R-1254): the accent colours are refused below WCAG AA, against the shell background and against each other; each guard reads the
/// customer's current value of the other key, so the order of the two changes cannot leave an unreadable pair.
/// </summary>
internal sealed class BrandingColourGuard(string key, ISettings settings) : ISettingChangeGuard
{
    public string Key => key;

    public async Task<string?> ProblemAsync(Guid? companyId, JsonElement? newValue, CancellationToken cancellationToken)
    {
        var wanted = newValue is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
        var other = key == KernelSettingKeys.CfgBrandingAccentColour ? KernelSettingKeys.CfgBrandingAccentTextColour : KernelSettingKeys.CfgBrandingAccentColour;
        var current = (await settings.GetAsync(other, SettingContext.Customer, cancellationToken).ConfigureAwait(false)).Value.GetString();
        return key == KernelSettingKeys.CfgBrandingAccentColour
            ? Erp.Kernel.Application.Settings.BrandingColours.Problem(wanted, current)
            : Erp.Kernel.Application.Settings.BrandingColours.Problem(current, wanted);
    }
}

/// <summary>Registers the guards of the two accent colour settings (S1.74a-r1).</summary>
public static class BrandingColourGuards
{
    public static IServiceCollection AddBrandingColourGuards(this IServiceCollection services)
    {
        foreach (var key in new[] { KernelSettingKeys.CfgBrandingAccentColour, KernelSettingKeys.CfgBrandingAccentTextColour })
        {
            services.AddScoped<ISettingChangeGuard>(sp => new BrandingColourGuard(key, sp.GetRequiredService<ISettings>()));
        }

        return services;
    }
}
