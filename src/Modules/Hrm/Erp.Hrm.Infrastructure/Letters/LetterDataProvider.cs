using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Letters;
using Erp.Hrm.Contracts.Letters;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Letters;

/// <summary>
/// The template data of a letter (slice S1.24b; the entity type is the table <c>hrm.employee_letters</c>): the merge values frozen into the letter's <c>data</c> when it
/// was drafted, plus the letter's number and date (the number of an issued letter, today's date until then). Only a letter the caller may see (or the letter the service is
/// issuing for them) is loaded, so the template service never prints a letter the letter rules hide (salary letters, drafts of other people).
/// </summary>
internal sealed class LetterDataProvider(HrmDbContext db, LetterAccess access, LetterIssuing issuing, LetterMergeFields merge, LetterTypes types, EmploymentApplier applier, IClock clock) : ITemplateDataProvider, IDocumentRecipients, IPrintableDocuments
{
    public string EntityType => LetterEvents.OwnerType;

    public IReadOnlyList<TemplateFieldDefinition> Fields => merge.Fields;

    public async Task<TemplateData?> LoadAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var row = await db.Set<EmployeeLetter>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var allowed = issuing.Allows(row.Id)
            || (await access.InScopeAsync(row, "read", cancellationToken).ConfigureAwait(false) && await access.VisibleAsync(row, cancellationToken).ConfigureAwait(false));
        if (!allowed)
        {
            return null;
        }

        var date = row.IssuedAt is { } at
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, await applier.ZoneAsync(row.CompanyId, cancellationToken).ConfigureAwait(false)).DateTime)
            : await applier.TodayAsync(row.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var values = (Dictionary<string, object?>)Convert(await DataAsync(row, date, cancellationToken).ConfigureAwait(false))!;
        var letter = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["number"] = LetterRules.IsPlaceholder(row.LetterNo) ? string.Empty : row.LetterNo,
            ["date"] = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            ["text"] = LetterService.TextOf(row), // as typed: a text that looks like a date stays a text
        };
        values["letter"] = letter;
        // A template may name a field this letter keeps no value for (an offer without the salary, a field added since): it is there and empty, so the template's own "if" decides instead of an error.
        foreach (var field in merge.Fields)
        {
            var node = values;
            var path = field.Path.Split('.');
            for (var i = 0; i < path.Length; i++)
            {
                var list = path[i].EndsWith("[]", StringComparison.Ordinal);
                var name = list ? path[i][..^2] : path[i];
                if (!node.TryGetValue(name, out var there) || (there is null && i < path.Length - 1))
                {
                    node[name] = there = list ? new List<object?>() : i < path.Length - 1 ? new Dictionary<string, object?>(StringComparer.Ordinal) : null;
                }

                if (there is not Dictionary<string, object?> inner)
                {
                    break;
                }

                node = inner;
            }
        }

        // Until it is issued a letter's documents say draft; the issue render itself does not (review S1.74 part c2 M1).
        return new TemplateData(row.CompanyId, values, row.IssuedAt is null && !issuing.Allows(row.Id) ? DocumentMarks.Draft : null) { HoldsSalary = row.ContainsSalary };
    }

    /// <summary>The kept values without a raise the letter does not tell of (R-3523).</summary>
    private async Task<JsonElement> DataAsync(EmployeeLetter row, DateOnly day, CancellationToken ct)
    {
        if (!row.ContainsSalary)
        {
            return row.Data.RootElement;
        }

        var data = JsonNode.Parse(row.Data.RootElement.GetRawText())!.AsObject();
        LetterRules.Show(data, null, await types.TellsComingRaiseAsync(row.LetterType, ct).ConfigureAwait(false), day);
        return JsonSerializer.SerializeToElement(data);
    }

    /// <summary>An issued letter may be sent to the employee it is about, and only to them.</summary>
    public async Task<DocumentRecipients?> RecipientsAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        if (await LoadAsync(ownerId, cancellationToken).ConfigureAwait(false) is null)
        {
            return null;
        }

        var user = await db.Set<EmployeeLetter>().AsNoTracking().Where(r => r.Id == ownerId && r.IssuedAt != null)
            .Join(db.Set<Employment>(), l => l.EmploymentId, e => e.Id, (l, e) => e.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return user is { } id ? new DocumentRecipients([id], "/me/letters") : null;
    }

    /// <summary>The JSON of a letter's frozen values as the objects the template sandbox reads (ISO dates become dates).</summary>
    internal static object? Convert(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => Convert(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => e.EnumerateArray().Select(Convert).ToList(),
        JsonValueKind.String => DateOnly.TryParseExact(e.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) : e.GetString(),
        JsonValueKind.Number => e.TryGetDecimal(out var n) ? n : e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };
}
