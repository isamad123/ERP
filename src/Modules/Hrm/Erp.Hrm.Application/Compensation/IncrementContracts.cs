using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Compensation;

/// <summary>Make or change an increment cycle (slice S1.44a Build item 2, FR-HRM-CMP-02). Only a draft cycle changes its rule, date and basis.</summary>
public sealed class IncrementCycleRequest
{
    public Guid? CompanyId { get; init; }

    public string? Name { get; init; }

    public DateOnly? EffectiveDate { get; init; }

    public decimal? BudgetAmount { get; init; }

    public string? CurrencyCode { get; init; }

    public JsonElement? EligibilityRule { get; init; }

    public JsonElement? Guidelines { get; init; }

    public Guid? ReviewCycleId { get; init; }

    /// <summary>The fixed-amount pay component the cycle raises (the one bands compare).</summary>
    public Guid? BasisComponentId { get; init; }
}

/// <summary>A manager's recommendation (and HR's adjustment): either an amount or a percentage, an optional promotion grade and a note.</summary>
public sealed class IncrementRecommendation
{
    public decimal? ProposedAmount { get; init; }

    public decimal? ProposedPercent { get; init; }

    public Guid? PromotionGradeId { get; init; }

    public string? Notes { get; init; }
}

/// <summary>HR's review of a recommended proposal: <c>send</c> (to the approval route, with the adjustment if any) or <c>return</c> (to the manager).</summary>
public sealed class IncrementReview
{
    public string? Decision { get; init; }

    public decimal? ProposedAmount { get; init; }

    public decimal? ProposedPercent { get; init; }

    public string? Notes { get; init; }
}

public sealed class BudgetOverrun
{
    public string? Reason { get; init; }
}

public interface IIncrementService
{
    Task<PeopleResult> ListCyclesAsync(Guid companyId, CancellationToken cancellationToken);

    /// <summary>One cycle with its budget position (committed, in approval, recommended, left, over) and the count of proposals by status.</summary>
    Task<PeopleResult> GetCycleAsync(Guid cycleId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateCycleAsync(IncrementCycleRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateCycleAsync(Guid cycleId, IncrementCycleRequest request, CancellationToken cancellationToken);

    /// <summary><c>open</c>, <c>review</c>, <c>reopen</c>, <c>finalize</c> or <c>close</c>.</summary>
    Task<PeopleResult> MoveCycleAsync(Guid cycleId, string action, CancellationToken cancellationToken);

    /// <summary>Makes (or previews) the proposals for everyone the eligibility rule picks who has pay in the basis component; people already in the cycle are left as they are.</summary>
    Task<PeopleResult> GenerateAsync(Guid cycleId, bool preview, CancellationToken cancellationToken);

    Task<PeopleResult> ProposalsAsync(Guid cycleId, string? status, CancellationToken cancellationToken);

    Task<PeopleResult> RecommendAsync(Guid proposalId, IncrementRecommendation request, CancellationToken cancellationToken);

    Task<PeopleResult> ReviewAsync(Guid proposalId, IncrementReview request, CancellationToken cancellationToken);

    /// <summary>Records the approval of a spend beyond the budget (by a person other than the cycle's maker).</summary>
    Task<PeopleResult> ExceptionAsync(Guid cycleId, BudgetOverrun request, CancellationToken cancellationToken);

    /// <summary>Applies every approved proposal as a compensation revision through the compensation service; one answer per person.</summary>
    Task<PeopleResult> ApplyAsync(Guid cycleId, CancellationToken cancellationToken);
}
