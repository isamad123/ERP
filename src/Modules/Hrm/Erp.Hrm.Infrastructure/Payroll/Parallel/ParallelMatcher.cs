using System.Text;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Parallel;

/// <summary>The customer's mappings in force on a day: legacy component code to a pay component (or to net pay) and employee key to an employment. Never guessed (slice S1.62a, finding 4).</summary>
internal sealed class MappingSet(IReadOnlyDictionary<string, (Guid? ComponentId, bool IsNet)> components, IReadOnlyDictionary<string, Guid> employees)
{
    public IReadOnlyDictionary<string, (Guid? ComponentId, bool IsNet)> Components { get; } = components;

    public IReadOnlyDictionary<string, Guid> Employees { get; } = employees;
}

/// <summary>
/// Finds the employment of a legacy employee key and the pay component of a legacy component code (slice S1.62a, Build items 1 and 2). An employee key matches, in this order, the
/// customer's employee mapping, the employee number, or a national identifier through the keyed hash of the HR identifiers (the same blind index the duplicate check uses); a key that
/// matches no employment, or an identifier shared by two employments, is not matched (reported, never guessed). Keys are compared ignoring case and surrounding spaces.
/// </summary>
internal sealed class ParallelMatcher(HrmDbContext db, IFieldEncryptorProvider keys)
{
    public static string Normal(string value) => value.Trim().ToUpperInvariant();

    public async Task<MappingSet> LoadAsync(Guid companyId, DateOnly day, CancellationToken cancellationToken)
    {
        var rows = await db.Set<ParallelRunMapping>().AsNoTracking().Where(m => m.CompanyId == companyId && m.ValidFrom <= day && (m.ValidTo == null || m.ValidTo > day)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var components = new Dictionary<string, (Guid?, bool)>(StringComparer.Ordinal);
        var employees = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var m in rows.OrderBy(m => m.ValidFrom))
        {
            if (m.Kind == "component")
            {
                components[Normal(m.LegacyCode)] = (m.ComponentId, m.IsNet);
            }
            else if (m.EmploymentId is { } e)
            {
                employees[Normal(m.LegacyCode)] = e;
            }
        }

        return new MappingSet(components, employees);
    }

    /// <summary>The employment of each distinct key (null when none or ambiguous).</summary>
    public async Task<Dictionary<string, Guid?>> EmploymentsAsync(Guid companyId, IReadOnlyCollection<string> legacyKeys, MappingSet mappings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(legacyKeys);
        ArgumentNullException.ThrowIfNull(mappings);
        var result = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        var open = new List<string>();
        foreach (var key in legacyKeys.Select(Normal).Distinct(StringComparer.Ordinal))
        {
            if (mappings.Employees.TryGetValue(key, out var mapped))
            {
                result[key] = mapped;
            }
            else
            {
                open.Add(key);
            }
        }

        if (open.Count == 0)
        {
            return result;
        }

        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == companyId).Select(e => new { e.Id, e.EmployeeNo }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var byNumber = numbers.GroupBy(n => Normal(n.EmployeeNo), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(n => n.Id).ToList(), StringComparer.Ordinal);
        var rest = new List<string>();
        foreach (var key in open)
        {
            if (byNumber.TryGetValue(key, out var ids))
            {
                result[key] = ids.Count == 1 ? ids[0] : null;
            }
            else
            {
                rest.Add(key);
            }
        }

        if (rest.Count > 0)
        {
            var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
            var hashes = rest.ToDictionary(k => k, k => enc.BlindIndex(Encoding.UTF8.GetBytes(PeopleCatalogue.Normalize(k)), PersonService.ValuePurpose), StringComparer.Ordinal);
            var wanted = hashes.Values.ToList();
            var found = await db.Set<PersonIdentifier>().AsNoTracking().Where(i => wanted.Contains(i.ValueHmac)).Select(i => new { i.PersonId, i.ValueHmac }).ToListAsync(cancellationToken).ConfigureAwait(false);
            var persons = found.Select(f => f.PersonId).Distinct().ToList();
            var employments = await db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == companyId && persons.Contains(e.PersonId)).Select(e => new { e.Id, e.PersonId }).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var key in rest)
            {
                var hash = hashes[key];
                var people = found.Where(f => f.ValueHmac.AsSpan().SequenceEqual(hash)).Select(f => f.PersonId).Distinct().ToList();
                var mine = employments.Where(e => people.Contains(e.PersonId)).Select(e => e.Id).Distinct().ToList();
                result[key] = mine.Count == 1 ? mine[0] : null;
            }
        }

        return result;
    }
}
