using System.Text.Json;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Letters;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Employments.IdCards;

/// <summary>
/// The values printed on an ID card (slice S1.73a, FR-HRM-EMP-14, R-957): the company, the employee's name, number, designation and unit (the standard letter merge fields, so
/// names follow the language), the card's number and dates, the text its QR code holds (the card's random reference or the customer's verify address, never a personal value) and
/// the person's photograph as a small data address when there is one and the caller may read it (the template decides whether to print it).
/// </summary>
internal sealed class IdCardPrinter(HrmDbContext db, LetterMergeFields merge, ISettings settings, IAttachmentReader files)
{
    private const int PhotoLimit = 1024 * 1024;
    private static readonly string[] Paths = ["company.name", "employee.full_name", "employee.employee_no", "employee.designation", "employee.unit"];
    private static readonly string[] PhotoTypes = ["image/jpeg", "image/png", "image/webp"];

    public async Task<TemplateData?> DataAsync(Guid employmentId, string cardNo, DateOnly issuedOn, DateOnly? validTo, string reference, string language, CancellationToken ct)
    {
        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, ct).ConfigureAwait(false);
        if (employment is null)
        {
            return null;
        }

        var values = await merge.ValuesAsync(employment, Paths, language, issuedOn, null, ct).ConfigureAwait(false);
        var baseUrl = (await settings.GetAsync(HrmSettingKeys.HrmIdcardVerifyBaseUrl, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        var card = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["number"] = cardNo,
            ["issued_on"] = issuedOn.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            ["valid_to"] = validTo?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            ["verify"] = IdCardRules.QrContent(baseUrl.ValueKind == JsonValueKind.String ? baseUrl.GetString() : null, reference),
            ["photo"] = await PhotoAsync(employment.PersonId, ct).ConfigureAwait(false),
        };
        var company = new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = values.GetValueOrDefault("company.name") };
        var employee = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["full_name"] = values.GetValueOrDefault("employee.full_name"),
            ["employee_no"] = values.GetValueOrDefault("employee.employee_no"),
            ["designation"] = values.GetValueOrDefault("employee.designation"),
            ["unit"] = values.GetValueOrDefault("employee.unit"),
        };
        return new TemplateData(employment.CompanyId, new Dictionary<string, object?>(StringComparer.Ordinal) { ["company"] = company, ["employee"] = employee, ["card"] = card });
    }

    /// <summary>The person's photograph as a data address, or null (no photograph, not readable by the caller, not a small picture).</summary>
    private async Task<string?> PhotoAsync(Guid personId, CancellationToken ct)
    {
        var photo = await db.Set<Person>().AsNoTracking().Where(p => p.Id == personId).Select(p => p.PhotoFileId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (photo is null)
        {
            return null;
        }

        try
        {
            var content = await files.ReadAsync(photo.Value, ct).ConfigureAwait(false);
            return content.Content.Length is > 0 and <= PhotoLimit && PhotoTypes.Contains(content.ContentType, StringComparer.OrdinalIgnoreCase)
                ? $"data:{content.ContentType.ToLowerInvariant()};base64,{Convert.ToBase64String(content.Content)}"
                : null;
        }
        catch (Exception ex) when (ex is AttachmentUploadException or InvalidOperationException or UnauthorizedAccessException or FileNotFoundException)
        {
            return null; // a photograph the caller may not read, or a file not yet scanned, is left off; the card is still printed
        }
    }
}
