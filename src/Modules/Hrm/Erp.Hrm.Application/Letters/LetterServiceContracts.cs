using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Letters;
using Erp.Kernel.Contracts.Documents;

namespace Erp.Hrm.Application.Letters;

/// <summary>
/// The letter service behind the endpoints (slice S1.24b, CR-080 detail; FR-HRM-DOC-04, -05, -07, -08). Every answer is a <see cref="PeopleResult"/> the endpoints turn into HTTP.
/// Other modules and self-service use the narrower <see cref="IEmployeeLetters"/>.
/// </summary>
public interface ILetterService
{
    /// <summary>The letters the caller may see: read permission and data scope; a salary letter only with the salary right; an employee only their own issued letters.</summary>
    Task<PeopleResult> ListAsync(LetterQuery query, CancellationToken cancellationToken);

    /// <summary>One letter with its frozen values; a view of a salary letter, also one's own, is written to the access log before the answer.</summary>
    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Whether this is a letter the caller may see that states the salary: on a phone it is a view of the person's pay (S1.76b, FR-HRM-MSEC-09).</summary>
    Task<bool> ShowsSalaryAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>A PDF preview of a draft (the template with the frozen values; nothing is stored); of an issued letter its stored file, never one made again (R-3307).</summary>
    Task<PeopleResult> PreviewAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> DraftAsync(LetterDraftInput input, CancellationToken cancellationToken);

    Task<PeopleResult> ProposeForEventAsync(Guid employmentEventId, string? language, CancellationToken cancellationToken);

    Task<PeopleResult> RequestAsync(string letterType, string? language, CancellationToken cancellationToken);

    /// <summary>Changes the maker's own words in a draft (G9, B44, R-3306); nothing else of a draft is ever changed.</summary>
    Task<PeopleResult> ChangeTextAsync(Guid id, LetterTextEdit request, CancellationToken cancellationToken);

    Task<PeopleResult> SubmitAsync(Guid id, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> IssueAsync(Guid id, long? rowVersion, CancellationToken cancellationToken);

    Task<PeopleResult> CancelAsync(Guid id, LetterCancel request, CancellationToken cancellationToken);

    /// <summary>The employee's "I have read and accept" of an issued letter, recorded with the time.</summary>
    Task<PeopleResult> AcknowledgeAsync(Guid id, long? rowVersion, CancellationToken cancellationToken);

    /// <summary>The letter types (the items of the option list <c>hrm.letter_types</c>).</summary>
    Task<PeopleResult> TypesAsync(CancellationToken cancellationToken);

    Task<PeopleResult> SaveTypeAsync(string? code, LetterTypeWrite request, CancellationToken cancellationToken);
}

/// <summary>
/// What a module adds to the merge fields of letters (slice S1.24b; for example payroll's salary fields in S1.34 and S1.44). Register it in the module's services; the
/// letter service offers its fields to the templates of <c>hrm.employee_letters</c> and asks it for values when a draft is made. A field of class <c>salary</c> makes every
/// letter type that declares it a salary letter (FR-HRM-DOC-08).
/// </summary>
public interface ILetterFieldSource
{
    IReadOnlyList<TemplateFieldDefinition> Fields { get; }

    /// <summary>The values of the named fields, flat by path (a list by the path of the list); a path it does not know is left out.</summary>
    Task<IReadOnlyDictionary<string, object?>> ValuesAsync(LetterFieldRequest request, CancellationToken cancellationToken);
}

/// <summary>What a letter asks a <see cref="ILetterFieldSource"/>: the employment, the paths, the day of the letter, its language, and the employment event it belongs to, when there is one (G9: names follow the language, a raise its event). <c>ComingRaise</c>: whether the letter may tell of a raise that has not begun (R-3523).</summary>
public sealed record LetterFieldRequest(Guid EmploymentId, IReadOnlyCollection<string> Paths, DateOnly AsOf, string Language, Guid? SourceEventId, bool ComingRaise = false);
