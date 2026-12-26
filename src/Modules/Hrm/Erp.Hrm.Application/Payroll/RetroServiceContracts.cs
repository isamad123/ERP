using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>A component amount of a proposed salary revision (S1.39a preview): the component and its amount, percent or units, as a compensation line.</summary>
public sealed record RetroProposalLine(Guid? ComponentId, decimal? Amount, decimal? Percent, decimal? Units);

/// <summary>A proposed salary revision (S1.39a preview, GHR-04): from its first day, on a structure (null: the structure in force), with its lines.</summary>
public sealed record RetroProposal(DateOnly? ValidFrom, Guid? StructureId, IReadOnlyList<RetroProposalLine>? Lines);

/// <summary>
/// The preview of retroactive differences of one employee (slice S1.39a Build item 5, GHR-04): the locked periods from <see cref="From"/> (default: the proposal's first
/// day, else every locked period up to <see cref="RetroService.MostPeriods"/>) worked out with the facts as they stand, or with <see cref="Proposal"/> in place of the
/// compensation from its first day. Nothing is written.
/// </summary>
public sealed record RetroPreviewInput(Guid? EmploymentId, DateOnly? From, RetroProposal? Proposal);

/// <summary>The retroactive-difference services of the API (slice S1.39a). Permission <c>hrm.pay.results.read</c>, the employee's results in scope, the salary class.</summary>
public interface IRetroService
{
    Task<PeopleResult> PreviewAsync(RetroPreviewInput input, CancellationToken cancellationToken);
}

/// <summary>Limits of the preview.</summary>
public static class RetroService
{
    /// <summary>The most locked periods one preview works out (the latest ones).</summary>
    public const int MostPeriods = 24;

    public const string EmploymentRequired = "errors.hrm.pay.retro.employment_required";
    public const string ValidFromRequired = "errors.hrm.pay.retro.valid_from_required";
    public const string ComponentRequired = "errors.hrm.pay.retro.component_required";
    public const string StructureUnknown = "errors.hrm.pay.retro.structure_unknown";
    public const string SalaryClass = "errors.hrm.pay.retro.salary_class_required";

    /// <summary>The impact notes of the payroll answer to a backdated change (GHR-04).</summary>
    public const string ImpactArrears = "hrm.pay.retro.impact.arrears_next_run";
    public const string ImpactRecalculate = "hrm.pay.retro.impact.recalculate";

    /// <summary>The open item of a move to another company (S1.82a, R-2179c): the person was paid early and the payment is not balanced, or an early salary run holds them.</summary>
    public const string OpenEarlyPayment = "hrm.pay.retro.impact.early_payment_open";

    public static IReadOnlyList<string> Keys { get; } = [EmploymentRequired, ValidFromRequired, ComponentRequired, StructureUnknown, SalaryClass, ImpactArrears, ImpactRecalculate, OpenEarlyPayment];
}
