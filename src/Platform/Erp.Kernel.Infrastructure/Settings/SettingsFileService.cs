using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Settings;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Domain.Settings;

namespace Erp.Kernel.Infrastructure.Settings;

/// <summary>
/// Settings beside each other and settings as a file (slice S1.74d2; FR-ADM-SET-05, FR-ADM-SET-09, R-2083, R-2190): two companies, or this environment and a file another one made. It only reads: a value is copied
/// by the ordinary change of that one setting, with its permission, its reason, its history and its second person. What a person chose for themselves is never in it. No setting is meant for a secret; the one address that may carry an access key, the map's, stays here.
/// </summary>
public sealed class SettingsFileService(ISettingsAdministration settings, IClock clock, ITenantContext tenant) : ISettingsFileService
{
    private const int MostSettings = 2000;

    /// <summary>
    /// Values that mean something only where they were given (R-2190, R-2196): the id of a file in this file store, a customer's consent to the vendor, the statement that a lawyer looked at this installation's use
    /// of trails, the map's address (it may carry an access key), the address printed on ID cards, and the name and answer address of this environment's mail. They are neither written into a file nor offered for copying.
    /// </summary>
    private static readonly HashSet<string> StaysHere = new(StringComparer.Ordinal)
    {
        "cfg.branding.logo_file_id", "cfg.licence.online_activation", "cfg.licence.usage_reporting", "cfg.map.tile_url", "hrm.idcard.verify_base_url", "hrm.trail.legal_review_by", "hrm.trail.legal_review_on",
        "ntf.email.reply_to", "ntf.email.sender_name",
    };

    public async Task<SettingsFile> ExportAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var values = (await settings.ListAsync(null, null, null, companyId, cancellationToken).ConfigureAwait(false))
            .Where(s => !StaysHere.Contains(s.Key)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => new SettingsFileValue(s.Key, s.Value)).ToList();
        return new SettingsFile(SettingsFile.Name, clock.UtcNow, tenant.EnvironmentType, values, Checksum(values));
    }

    public async Task<IReadOnlyList<SettingComparison>> CompareAsync(SettingsCompareRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.File is null == request.OtherCompanyId is null || (request.OtherCompanyId is not null && request.OtherCompanyId == request.CompanyId))
        {
            throw new SettingsFileException(SettingsErrors.CompareInvalid);
        }

        Dictionary<string, JsonElement> others;
        if (request.File is { } file)
        {
            if (file.Format != SettingsFile.Name || file.Settings is not { Count: > 0 and <= MostSettings } values || values.Any(v => v is null || string.IsNullOrEmpty(v.Key) || v.Value.ValueKind == JsonValueKind.Undefined)
                || values.DistinctBy(v => v.Key, StringComparer.Ordinal).Count() != values.Count)
            {
                throw new SettingsFileException(SettingsErrors.FileInvalid);
            }

            string sum;
            try
            {
                sum = Checksum(values);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                throw new SettingsFileException(SettingsErrors.FileInvalid); // half a character ("\ud800") cannot be written again: no file of ours has one
            }

            if (!string.Equals(sum, file.Checksum, StringComparison.OrdinalIgnoreCase))
            {
                throw new SettingsFileException(SettingsErrors.FileChanged); // damaged or edited: nobody can tell what it was meant to say
            }

            others = values.ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);
        }
        else
        {
            others = (await settings.ListAsync(null, null, null, request.OtherCompanyId, cancellationToken).ConfigureAwait(false)).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal);
        }

        var here = (await settings.ListAsync(null, null, null, request.CompanyId, cancellationToken).ConfigureAwait(false)).ToDictionary(s => s.Key, StringComparer.Ordinal);
        var layer = request.CompanyId is null ? SettingLayers.Tenant : SettingLayers.Company;
        var rows = new List<SettingComparison>();
        foreach (var (key, other) in others.OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            if (!here.TryGetValue(key, out var own))
            {
                rows.Add(new SettingComparison(key, null, other, false, "unknown")); // another version, or a module that is not licensed here
            }
            else if (!JsonElement.DeepEquals(own.Value, other))
            {
                var blocked = StaysHere.Contains(key) ? "stays" : !own.Layers.Contains(layer) ? "layer" : null;
                rows.Add(new SettingComparison(key, own.Value, other, blocked is null, blocked));
            }
        }

        return rows;
    }

    /// <summary>
    /// SHA-256 over the settings alone, written without spaces and with numbers in one form (7.50 and 7.5 are the same number, and programs write it either way): it says whether the file is whole and unedited, not
    /// who made it.
    /// </summary>
    internal static string Checksum(IReadOnlyList<SettingsFileValue> values)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var value in values.OrderBy(v => v.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(value.Key);
                Write(writer, value.Value);
            }

            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }

    private static void Write(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    Write(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.Number when value.TryGetDecimal(out var number):
                writer.WriteRawValue(number.ToString("0.############################", CultureInfo.InvariantCulture));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
