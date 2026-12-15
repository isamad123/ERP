using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Positions;

/// <summary>A new restructure draft (slice S1.73a instalment 2, FR-HRM-POS-05, R-959).</summary>
public sealed class RestructureCreateRequest
{
    public Guid? CompanyId { get; init; }

    public string? Name { get; init; }

    /// <summary>The day it takes effect: today or later.</summary>
    public DateOnly? EffectiveDate { get; init; }

    /// <summary>The transfer reason code of the employment catalogue used for the people it moves.</summary>
    public string? ReasonCode { get; init; }

    public string? Reason { get; init; }
}

/// <summary>One step of a restructure as sent: its kind (<c>move</c>, <c>merge</c>, <c>split</c> or <c>reassign</c>) and its plan.</summary>
public sealed class RestructureStepInput
{
    public string? Kind { get; init; }

    public JsonElement Plan { get; init; }
}

/// <summary>The steps of a draft, replacing the ones it had (the order sent is the order they run in).</summary>
public sealed class RestructureStepsRequest
{
    public IReadOnlyList<RestructureStepInput>? Steps { get; init; }
}

/// <summary>The restructure services (slice S1.73a instalment 2, FR-HRM-POS-05). Reads of the restructures and their steps stay the generated <c>/api/hrm/restructures</c> and <c>/api/hrm/restructure-steps</c>.</summary>
public interface IRestructureService
{
    Task<PeopleResult> CreateAsync(RestructureCreateRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> ReplaceStepsAsync(Guid id, RestructureStepsRequest request, CancellationToken cancellationToken);

    /// <summary>The impact of the steps on the effective date: strength before and after, broken reporting lines, people whose position ends; nothing is written.</summary>
    Task<PeopleResult> ImpactAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> SubmitAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CancelAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Publishes an approved restructure atomically: every step runs in one transaction, or nothing is written.</summary>
    Task<PeopleResult> PublishAsync(Guid id, CancellationToken cancellationToken);
}
