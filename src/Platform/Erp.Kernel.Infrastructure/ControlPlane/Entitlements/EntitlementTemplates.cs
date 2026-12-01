using System.Text.Json.Nodes;

namespace Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

/// <summary>
/// The three edition templates (D-26; every value a placeholder for the product owner) as the console's wizard reads them: the same files the
/// migrator's <c>entitlement draft</c> uses, embedded so the API host has them too. A template pre-fills a payload; behaviour follows keys and limits only.
/// </summary>
public static class EntitlementTemplates
{
    public static readonly IReadOnlyList<string> Editions = ["starter", "business", "enterprise"];

    public static JsonObject Load(string edition)
    {
        if (!Editions.Contains(edition, StringComparer.Ordinal))
        {
            throw new ArgumentException("The edition is starter, business or enterprise.", nameof(edition));
        }

        using var stream = typeof(EntitlementTemplates).Assembly.GetManifestResourceStream($"Erp.Kernel.EntitlementTemplates.{edition}.json")
            ?? throw new InvalidOperationException($"The {edition} template is not embedded.");
        return JsonNode.Parse(stream) as JsonObject ?? throw new InvalidDataException("The template is not a JSON object.");
    }
}
