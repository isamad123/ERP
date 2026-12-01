using Erp.Hrm.Application.People;
using Erp.Hrm.Domain.Generated;

namespace Erp.Hrm.Infrastructure.People;

/// <summary>The duplicate check of the employee import (slice S1.21b, FR-HRM-EMP-18), asked before a hire so a refused row takes no number from the series.</summary>
internal sealed partial class PersonService
{
    /// <summary>What <see cref="ProbeDuplicatesAsync"/> found: an exact identifier owner, or persons with the same name and date of birth.</summary>
    internal sealed record DuplicateProbe(bool ExactIdentifier, int PossibleMatches);

    /// <summary>The same two checks a person create makes (exact blind-index identifier match, then same normalized name and date of birth), without writing anything and without numbers. Field problems are the create's to report.</summary>
    internal async Task<DuplicateProbe> ProbeDuplicatesAsync(CreatePersonRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var errors = new FieldErrors();
        var person = new Person { Gender = string.Empty, FirstName = string.Empty, PersonNo = string.Empty };
        ApplyPersonFields(person, request, errors, creating: true);
        Stamp(person);
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (input, i) in (request.Identifiers ?? []).Select((x, i) => (x, i)))
        {
            var row = new PersonIdentifier { PersonId = person.Id, Kind = string.Empty, CountryCode = string.Empty, Value = [], ValueHmac = [] };
            if (ApplyIdentifier(row, input, enc, errors, $"identifiers[{i}].", creating: true) && await IdentifierOwnerAsync(row, cancellationToken).ConfigureAwait(false) is not null)
            {
                return new DuplicateProbe(true, 0);
            }
        }

        if (errors.Any)
        {
            return new DuplicateProbe(false, 0);
        }

        var similar = await SimilarPersonsAsync(person, cancellationToken).ConfigureAwait(false);
        return new DuplicateProbe(false, similar.Count);
    }
}
