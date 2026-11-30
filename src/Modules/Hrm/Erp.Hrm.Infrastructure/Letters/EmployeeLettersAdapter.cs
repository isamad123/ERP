using Erp.Hrm.Application.Letters;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Letters;

namespace Erp.Hrm.Infrastructure.Letters;

/// <summary>The contract <see cref="IEmployeeLetters"/> over the letter service: the same rules, answers as <see cref="LetterResult"/>.</summary>
internal sealed class EmployeeLettersAdapter(ILetterService service) : IEmployeeLetters
{
    public async Task<LetterResult> DraftAsync(LetterDraftInput input, CancellationToken cancellationToken) => Map(await service.DraftAsync(input, cancellationToken).ConfigureAwait(false));

    public async Task<LetterResult> ProposeForEventAsync(Guid employmentEventId, string? language, CancellationToken cancellationToken) => Map(await service.ProposeForEventAsync(employmentEventId, language, cancellationToken).ConfigureAwait(false));

    public async Task<LetterResult> RequestAsync(string letterType, string? language, CancellationToken cancellationToken) => Map(await service.RequestAsync(letterType, language, cancellationToken).ConfigureAwait(false));

    public async Task<LetterResult> SubmitAsync(Guid letterId, long? rowVersion, CancellationToken cancellationToken) => Map(await service.SubmitAsync(letterId, rowVersion, cancellationToken).ConfigureAwait(false));

    public async Task<LetterResult> IssueAsync(Guid letterId, long? rowVersion, CancellationToken cancellationToken) => Map(await service.IssueAsync(letterId, rowVersion, cancellationToken).ConfigureAwait(false));

    private static LetterResult Map(PeopleResult r)
    {
        if (r.Outcome is PeopleOutcome.Done or PeopleOutcome.Created or PeopleOutcome.Pending && r.Body is LetterEntry e)
        {
            return LetterResult.Ok(e.Id, e.Status);
        }

        return LetterResult.Refused(r.Error ?? "errors.data.invalid_request", r.FieldErrors?.Keys.ToList());
    }
}
