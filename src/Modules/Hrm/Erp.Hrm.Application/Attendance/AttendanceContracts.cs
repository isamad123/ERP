using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Attendance;

/// <summary>One punch of an HR entry or import batch (slice S1.27a Build item 1). Sources other than <c>hr_entry</c> and <c>import</c> have their own paths.</summary>
public sealed class AppendEventItem
{
    public Guid? EmploymentId { get; init; }

    /// <summary>When the person punched, with its offset (stored as an instant).</summary>
    public DateTimeOffset? EventAt { get; init; }

    public string? Direction { get; init; }

    /// <summary><c>hr_entry</c> or <c>import</c>.</summary>
    public string? Source { get; init; }

    public string? IdempotencyKey { get; init; }

    /// <summary>A correction: the earlier punch of the same employment this one replaces (the earlier one stays, never counted twice by the day engine).</summary>
    public Guid? SupersedesEventId { get; init; }
}

public sealed class AppendEventsRequest
{
    public IReadOnlyList<AppendEventItem>? Events { get; init; }
}

/// <summary>A web check-in or check-out: the employee is the signed-in user's own employment, never taken from the request.</summary>
public sealed class PunchRequest
{
    /// <summary><c>in</c> or <c>out</c>.</summary>
    public string? Direction { get; init; }

    /// <summary>A client-made key, so a retried request punches once.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>Only to choose among the signed-in user's own employments (one per company); it never names another person.</summary>
    public Guid? CompanyId { get; init; }

    /// <summary>Why the person checks in here, when their location rules ask for a reason (X1, R-3330).</summary>
    public string? Reason { get; init; }
}

/// <summary>A punch by scanning the QR code shown at a gate: the code, the direction, and the signed-in session (Q5).</summary>
public sealed class QrPunchRequest
{
    public string? Code { get; init; }

    public string? Direction { get; init; }

    public string? IdempotencyKey { get; init; }
}

/// <summary>A punch at a shared kiosk station: the station's signed-in user and the badge or PIN number the employee typed.</summary>
public sealed class KioskPunchRequest
{
    public Guid? CompanyId { get; init; }

    /// <summary>The badge or PIN number as mapped in <c>hrm.device_user_maps</c> for all devices of the company.</summary>
    public string? BadgeNo { get; init; }

    /// <summary>The person's own PIN, asked while the company has switched it on (G21, R-3403); ignored otherwise.</summary>
    public string? Pin { get; init; }

    public string? Direction { get; init; }

    public string? IdempotencyKey { get; init; }
}

/// <summary>Choosing a PIN at the shared screen: the person's number, the start code HR gave them and the new PIN (G21, R-3403).</summary>
public sealed class KioskPinChoiceRequest
{
    public Guid? CompanyId { get; init; }

    public string? BadgeNo { get; init; }

    public string? StartCode { get; init; }

    public string? Pin { get; init; }
}

/// <summary>Choosing one's own PIN on one's own page; the company only picks among the signed-in user's own employments.</summary>
public sealed class OwnKioskPinRequest
{
    public Guid? CompanyId { get; init; }

    public string? Pin { get; init; }
}

/// <summary>The people HR gives a start code to, at most 200 at once; an earlier PIN of theirs ends.</summary>
public sealed class KioskStartCodesRequest
{
    public IReadOnlyList<Guid>? EmploymentIds { get; init; }
}

/// <summary>The PINs of the shared check-in screen (G21): choosing one at the screen or on one's own page, and HR's list. No member ever answers a PIN.</summary>
public interface IKioskPinService
{
    /// <summary>What the shared screen needs to know: whether a PIN is asked, from which day everybody needs one, and the shortest length (G21, R-3407).</summary>
    Task<PeopleResult> KioskAsync(Guid companyId, CancellationToken cancellationToken);

    /// <summary>A person chooses their PIN at the shared screen with a start code from HR (G21, R-3403). It registers no time.</summary>
    Task<PeopleResult> KioskChoosePinAsync(KioskPinChoiceRequest request, CancellationToken cancellationToken);

    /// <summary>Whether the signed-in user needs a PIN at the shared screen, has one, and from which day it is needed.</summary>
    Task<PeopleResult> OwnAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> ChooseOwnAsync(OwnKioskPinRequest request, CancellationToken cancellationToken);

    /// <summary>For HR: everybody whose number works at the shared screens of a company, with "has a PIN", "start code given" or "none yet" (R-3408).</summary>
    Task<PeopleResult> ListAsync(Guid companyId, string? state, string? search, int? limit, int? offset, CancellationToken cancellationToken);

    /// <summary>Hands out start codes, each shown once in this answer; what cannot be given is named per person.</summary>
    Task<PeopleResult> GiveStartCodesAsync(KioskStartCodesRequest request, CancellationToken cancellationToken);
}

/// <summary>Capture services of slice S1.27a: web, QR and kiosk punches, the employee's own day, and the rotating QR code of a location.</summary>
public interface IAttendanceCaptureService
{
    Task<PeopleResult> PunchAsync(PunchRequest request, string? ipAddress, CancellationToken cancellationToken);

    Task<PeopleResult> QrPunchAsync(QrPunchRequest request, string? ipAddress, CancellationToken cancellationToken);

    Task<PeopleResult> KioskPunchAsync(KioskPunchRequest request, string? ipAddress, CancellationToken cancellationToken);

    /// <summary>The signed-in user's employments and punches of today (answers 200 with no employments when the user has none).</summary>
    Task<PeopleResult> MyDayAsync(Guid? companyId, CancellationToken cancellationToken);

    /// <summary>The current QR code of a location (to show at the gate) and when it changes.</summary>
    Task<PeopleResult> QrCodeAsync(Guid companyId, Guid locationId, CancellationToken cancellationToken);

    /// <summary>The locations a gate screen may show a code for (G1, R-3269): id, code and name only, so the account of a screen reads nothing else of the organisation.</summary>
    Task<PeopleResult> QrLocationsAsync(Guid companyId, CancellationToken cancellationToken);

    /// <summary>HR entry and imports: appends a batch through the event store (internal ingestion contract).</summary>
    Task<PeopleResult> AppendAsync(AppendEventsRequest request, CancellationToken cancellationToken);
}
