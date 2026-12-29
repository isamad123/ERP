using System.Globalization;
using Erp.Hrm.Application.Letters;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Letters;

/// <summary>
/// The merge fields of letters (slice S1.24b Build item 5; FR-HRM-DOC-04): the standard ones, filled from the employment, person, assignment, company and the source
/// event, and those of <see cref="ILetterFieldSource"/>s (the salary, G9; the final settlement, S1.43). The values of a draft are frozen into the letter.
/// </summary>
internal sealed class LetterMergeFields(HrmDbContext db, IOrgStructure org, IEnumerable<ILetterFieldSource> sources)
{
    /// <summary>The standard fields and every module's, each path once (the standard one wins).</summary>
    public IReadOnlyList<TemplateFieldDefinition> Fields { get; } = [.. LetterRules.StandardFields.Concat(sources.SelectMany(s => s.Fields)).GroupBy(f => f.Path, StringComparer.Ordinal).Select(g => g.First())];

    /// <summary>The values of the paths (flat by path); dates are ISO text, names follow the language.</summary>
    public async Task<Dictionary<string, object?>> ValuesAsync(Employment employment, IReadOnlyCollection<string> paths, string language, DateOnly asOf, Guid? sourceEventId, CancellationToken cancellationToken, bool comingRaise = false)
    {
        ArgumentNullException.ThrowIfNull(employment);
        ArgumentNullException.ThrowIfNull(paths);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var standard = paths.Where(p => LetterRules.StandardFields.Any(f => f.Path == p) && !LetterRules.IssueFields.Contains(p)).ToList();
        if (standard.Count > 0)
        {
            var person = await db.Set<Person>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == employment.PersonId, cancellationToken).ConfigureAwait(false);
            var assignment = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.EmploymentId == employment.Id && a.ValidFrom <= asOf).OrderByDescending(a => a.ValidFrom).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            var companies = await org.FindAsync(OrgRecordKind.Company, [employment.CompanyId], cancellationToken).ConfigureAwait(false);
            var company = companies.Count > 0 ? companies[0] : null;
            var units = assignment is null ? [] : await org.FindAsync(OrgRecordKind.OrgUnit, [assignment.OrgUnitId], cancellationToken).ConfigureAwait(false);
            var unit = units.Count > 0 ? units[0] : null;
            EmploymentEvent? source = sourceEventId is { } eventId ? await db.Set<EmploymentEvent>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == eventId && e.EmploymentId == employment.Id, cancellationToken).ConfigureAwait(false) : null;
            foreach (var path in standard)
            {
                values[path] = path switch
                {
                    "company.name" => Named(company?.Name, language),
                    "employee.full_name" => FullName(person, language),
                    "employee.employee_no" => employment.EmployeeNo,
                    "employee.father_or_spouse_name" => person?.FatherOrSpouseName,
                    "employee.designation" => assignment?.Title,
                    "employee.unit" => Named(unit?.Name, language),
                    "employee.employee_type" => employment.EmployeeType,
                    "employee.joining_date" => Iso(employment.JoiningDate),
                    "employee.confirmation_date" => employment.ConfirmationDate is { } c ? Iso(c) : null,
                    "employee.separation_date" => employment.SeparationDate is { } s ? Iso(s) : null,
                    "event.kind" => source?.Kind,
                    "event.effective_date" => source is null ? null : Iso(source.EffectiveDate),
                    "event.notes" => source?.Notes,
                    _ => null,
                };
            }
        }

        foreach (var source in sources)
        {
            var wanted = paths.Where(p => source.Fields.Any(f => f.Path == p) && LetterRules.StandardFields.All(f => f.Path != p)).ToList();
            if (wanted.Count == 0)
            {
                continue;
            }

            foreach (var (path, value) in await source.ValuesAsync(new LetterFieldRequest(employment.Id, wanted, asOf, language, sourceEventId, comingRaise), cancellationToken).ConfigureAwait(false))
            {
                values[path] = value;
            }
        }

        return values;
    }

    private static string? Named(IReadOnlyDictionary<string, string>? names, string language) =>
        names is null ? null : names.TryGetValue(language, out var own) && !string.IsNullOrWhiteSpace(own) ? own : names.TryGetValue("en", out var en) ? en : names.Values.FirstOrDefault();

    private static string FullName(Person? person, string language)
    {
        if (person is null)
        {
            return string.Empty;
        }

        if (language == LetterRules.Urdu && !string.IsNullOrWhiteSpace(person.NameLocal))
        {
            return person.NameLocal;
        }

        return string.Join(' ', new[] { person.FirstName, person.MiddleName, person.LastName }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    internal static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
