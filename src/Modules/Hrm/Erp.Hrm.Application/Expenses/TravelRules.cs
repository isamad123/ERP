using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Expenses;

/// <summary>One leg of an itinerary as sent (slice S1.75d, FR-HRM-EXP-04).</summary>
public sealed record TravelLegInput(string? FromPlace, string? ToPlace, DateOnly? TravelOn, string? Mode, string? Notes);

/// <summary>A travel request as sent: for the caller's own employment unless one is named and the data scope allows it.</summary>
public sealed record TravelRequestInput(Guid? EmploymentId, string? Purpose, DateOnly? StartDate, DateOnly? EndDate, decimal? EstimatedCost, decimal? AdvanceRequested, IReadOnlyList<TravelLegInput>? Legs, long? RowVersion, bool Submit = false);

/// <summary>What an approver allows of the advance asked for.</summary>
public sealed record TravelAdvanceDecision(decimal? Amount);

/// <summary>A payout or a return of an advance recorded by finance.</summary>
public sealed record TravelAdvanceInput(string? Kind, decimal? Amount, DateOnly? Date, string? Reference);

/// <summary>
/// Travel requests (slice S1.75d, FR-HRM-EXP-04, FR-XM-29, FR-XM-32, R-2052): draft, itinerary, estimate and advance, approval by the route <c>hrm.travel_request</c>, the payout and
/// return of the advance by finance, the settlement against the trip's claims (at the approval of a claim) and the end of the trip. Nothing is deducted from salary.
/// </summary>
public interface ITravelRequestService
{
    Task<PeopleResult> CreateAsync(TravelRequestInput input, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateAsync(Guid id, TravelRequestInput input, CancellationToken cancellationToken);

    Task<PeopleResult> SubmitAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Gives a draft up, or an approved trip that will not take place and has no advance open.</summary>
    Task<PeopleResult> CancelAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> DecideAdvanceAsync(Guid id, TravelAdvanceDecision input, CancellationToken cancellationToken);

    Task<PeopleResult> RecordAsync(Guid id, TravelAdvanceInput input, CancellationToken cancellationToken);

    Task<PeopleResult> CloseAsync(Guid id, CancellationToken cancellationToken);
}

/// <summary>Giving up what is left of a trip's advance (part G29, R-3936).</summary>
public sealed record TravelWriteOffInput(string? Reason);

/// <summary>The write-off of an open travel advance, held for a second person.</summary>
public interface ITravelAdvanceWriteOffs
{
    /// <summary>Asks for the whole rest to be written off, with the reason; 202 while it waits.</summary>
    Task<PeopleResult> AskAsync(Guid id, TravelWriteOffInput input, CancellationToken cancellationToken);
}

/// <summary>The checks of a travel request that need no database (slice S1.75d). Every answer is a localization key; no limit is built in.</summary>
public static class TravelRules
{
    private const string K = "errors.hrm.travel.";
    public const string Required = "errors.data.required";
    public const string DatesOrder = K + "dates_order";
    public const string LegOutside = K + "leg_outside";
    public const string ModeInvalid = K + "mode_invalid";
    public const string AmountInvalid = K + "amount_invalid";
    public const string AdvanceAboveEstimate = K + "advance_above_estimate";
    public const string AdvanceAboveAsked = K + "advance_above_asked";
    public const string NoAdvance = K + "no_advance";
    public const string TooManyLegs = K + "too_many_legs";
    public const string TextTooLong = K + "text_too_long";
    public const string NotDraft = K + "not_draft";
    public const string NotWaiting = K + "not_waiting";
    public const string NotApproved = K + "not_approved";
    public const string NotApprover = K + "not_approver";
    public const string OwnRequest = K + "own_request";
    public const string NotYourStep = K + "not_your_step";
    public const string ApproverPays = K + "approver_pays";
    public const string UseWithdraw = K + "use_withdraw";
    public const string AdvanceOpen = K + "advance_open";
    public const string ClaimsWaiting = K + "claims_waiting";
    public const string AdvanceBalance = K + "advance_balance";
    public const string KindInvalid = K + "kind_invalid";
    public const string DateInFuture = K + "date_in_future";
    public const string DateBeforeApproval = K + "date_before_approval";
    public const string NotUsable = K + "not_usable";
    public const string NothingOpen = K + "nothing_open";
    public const string WriteOffWaiting = K + "write_off_waiting";
    public const string RestChanged = K + "rest_changed";
    public const string ApproverCannotSee = K + "approver_cannot_see_amounts";

    public static IReadOnlyList<string> Keys { get; } =
        [DatesOrder, LegOutside, ModeInvalid, AmountInvalid, AdvanceAboveEstimate, AdvanceAboveAsked, NoAdvance, TooManyLegs, TextTooLong, NotDraft, NotWaiting, NotApproved, NotApprover,
         OwnRequest, NotYourStep, ApproverPays, UseWithdraw, AdvanceOpen, ClaimsWaiting, AdvanceBalance, KindInvalid, DateInFuture, DateBeforeApproval, NotUsable,
         NothingOpen, WriteOffWaiting, RestChanged, ApproverCannotSee];

    public static IReadOnlyList<string> Modes { get; } = ["air", "rail", "road", "sea", "other"];

    public const int MostLegs = 40;
    public const int PurposeLength = 500;
    public const int PlaceLength = 120;

    public static bool IsMoney(decimal? value) => value is >= 0m and < 1_000_000_000_000m && decimal.Round(value.Value, 4) == value;

    public static IReadOnlyDictionary<string, string[]> Check(TravelRequestInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        void Text(string field, string? value, int most, bool required)
        {
            if (required && string.IsNullOrWhiteSpace(value))
            {
                errors[field] = [Required];
            }
            else if (value?.Trim().Length > most)
            {
                errors[field] = [TextTooLong];
            }
        }

        Text("purpose", input.Purpose, PurposeLength, true);
        if (input.StartDate is null)
        {
            errors["startDate"] = [Required];
        }

        if (input.EndDate is null)
        {
            errors["endDate"] = [Required];
        }
        else if (input.EndDate < input.StartDate)
        {
            errors["endDate"] = [DatesOrder];
        }

        if (!IsMoney(input.EstimatedCost))
        {
            errors["estimatedCost"] = [input.EstimatedCost is null ? Required : AmountInvalid];
        }

        if (input.AdvanceRequested is { } advance)
        {
            if (!IsMoney(advance) || advance == 0m)
            {
                errors["advanceRequested"] = [AmountInvalid];
            }
            else if (advance > input.EstimatedCost)
            {
                errors["advanceRequested"] = [AdvanceAboveEstimate];
            }
        }

        var legs = input.Legs ?? [];
        if (legs.Count == 0)
        {
            errors["legs"] = [Required];
        }
        else if (legs.Count > MostLegs)
        {
            errors["legs"] = [TooManyLegs];
        }

        for (var i = 0; i < Math.Min(legs.Count, MostLegs); i++)
        {
            var leg = legs[i];
            var at = $"legs[{i}].";
            Text(at + "fromPlace", leg.FromPlace, PlaceLength, true);
            Text(at + "toPlace", leg.ToPlace, PlaceLength, true);
            Text(at + "notes", leg.Notes, PurposeLength, false);
            if (leg.TravelOn is null)
            {
                errors[at + "travelOn"] = [Required];
            }
            else if (leg.TravelOn < input.StartDate || leg.TravelOn > input.EndDate)
            {
                errors[at + "travelOn"] = [LegOutside];
            }

            if (leg.Mode is null || !Modes.Contains(leg.Mode, StringComparer.Ordinal))
            {
                errors[at + "mode"] = [leg.Mode is null ? Required : ModeInvalid];
            }
        }

        return errors;
    }
}
