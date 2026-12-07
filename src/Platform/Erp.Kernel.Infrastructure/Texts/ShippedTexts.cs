using System.Text.Json;
using Erp.Kernel.Application.Texts;
using Microsoft.Extensions.Configuration;

namespace Erp.Kernel.Infrastructure.Texts;

/// <summary>
/// The product's own texts as they shipped (slice S1.19c Build items 10 and 11): web, server and label catalogues, English and Urdu, key to
/// text. The web build writes them once as <c>shipped-texts.json</c> next to <c>index.html</c> (<c>web/packages/i18n/scripts/shipped-texts.mjs</c>);
/// setting <c>Texts:ShippedPath</c> names another file (tests). A new build is picked up when the file's time changes. Never changed by a customer.
/// </summary>
public sealed class ShippedTexts(IConfiguration config)
{
    public const string FileName = "shipped-texts.json";

    private readonly object _gate = new();
    private Loaded? _loaded;

    public string? Path
    {
        get
        {
            var explicitPath = config["Texts:ShippedPath"];
            if (!string.IsNullOrWhiteSpace(explicitPath))
            {
                return explicitPath;
            }

            var root = config["Web:Root"];
            return string.IsNullOrWhiteSpace(root) ? null : System.IO.Path.Combine(root, FileName);
        }
    }

    /// <summary>The catalogue, or null when this server has no web build to read it from.</summary>
    public ShippedCatalogue? Catalogue()
    {
        var path = Path;
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        var stamp = File.GetLastWriteTimeUtc(path);
        lock (_gate)
        {
            if (_loaded is { } cached && cached.Path == path && cached.Stamp == stamp)
            {
                return cached.Catalogue;
            }

            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            var data = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>(StringComparer.Ordinal);
            foreach (var catalogue in TextCatalogues.All)
            {
                var languages = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
                foreach (var language in TextCatalogues.Languages)
                {
                    var texts = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (doc.RootElement.TryGetProperty(catalogue, out var c) && c.TryGetProperty(language, out var l) && l.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var p in l.EnumerateObject())
                        {
                            if (p.Value.ValueKind == JsonValueKind.String)
                            {
                                texts[p.Name] = p.Value.GetString()!;
                            }
                        }
                    }

                    languages[language] = texts;
                }

                data[catalogue] = languages;
            }

            var built = new ShippedCatalogue(data);
            _loaded = new Loaded(path, stamp, built);
            return built;
        }
    }

    private sealed record Loaded(string Path, DateTime Stamp, ShippedCatalogue Catalogue);
}

/// <summary>The loaded catalogues.</summary>
public sealed class ShippedCatalogue(Dictionary<string, Dictionary<string, Dictionary<string, string>>> data)
{
    /// <summary>The shipped text of a key in a language, or null.</summary>
    public string? Text(string catalogue, string language, string key) =>
        data.TryGetValue(catalogue, out var l) && l.TryGetValue(language, out var t) && t.TryGetValue(key, out var v) ? v : null;

    public bool Has(string catalogue, string key) => TextCatalogues.Languages.Any(language => Text(catalogue, language, key) is not null);

    /// <summary>Every key of a catalogue (either language), sorted.</summary>
    public IReadOnlyList<string> Keys(string catalogue) =>
        data.TryGetValue(catalogue, out var l) ? [.. l.Values.SelectMany(t => t.Keys).Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal)] : [];
}
