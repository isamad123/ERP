using System.Text.Json;

namespace Erp.Kernel.Application.ControlPlane.PlatformConsole;

/// <summary>What was said about the full copy of a customer who leaves (slice G19, R-3374). <paramref name="Via"/>: <c>customer</c> on their own page, <c>vendor</c> recorded in the console.</summary>
public sealed record PlatformCopyStatement(string State, string Via, string By, string? Statement, DateTimeOffset At, string? ManifestSha256);

/// <summary>One step of a deletion that is done.</summary>
public sealed record PlatformDeletionStep(string Step, DateTimeOffset At);

/// <summary>
/// A closing of a customer and what became of it. Kept after the customer's data is gone. <paramref name="Found"/>: what there was when the deletion began, by kind (counts only);
/// <paramref name="ErrorCode"/> and <paramref name="Places"/>: why it stopped and where to look (names of servers, databases or backup files, never a customer value).
/// <paramref name="OtherFiles"/>: files in the backup folder that are no backups of the product, so nobody looked into them. <paramref name="StatusBefore"/>: what the customer is again if they stay.
/// </summary>
public sealed record PlatformClosing(Guid Id, string Status, DateTimeOffset ClosedAt, string Reason, string ContactName, string ContactEmail, DateOnly? AgreedUntil, DateTimeOffset? NoticeSentAt,
    PlatformCopyStatement? Copy, DateOnly? OutsideCopiesUntil, string? OutsideCopiesNote, DateTimeOffset? OutsideConfirmedAt, string? OutsideConfirmedBy, DateTimeOffset? DeletionStartedAt, string? DeletionStartedBy,
    IReadOnlyList<PlatformDeletionStep> Steps, IReadOnlyDictionary<string, long> Found, string? ErrorCode, IReadOnlyList<string> Places, DateTimeOffset? DeletedAt, DateTimeOffset? CancelledAt, string? CertificateNo, string? RepeatsCertificateNo,
    IReadOnlyList<string> OtherFiles, string StatusBefore);

/// <summary>
/// Where a customer stands on the way out: the conditions of a deletion that are not met (<paramref name="Unmet"/>, error keys), the first possible day, the open request, the latest closing.
/// <paramref name="FilesHeld"/>: files the customer's own people put on hold, as last counted, null when nobody counted since the closing. <paramref name="Running"/>: the deletion runs in this host now.
/// </summary>
public sealed record PlatformOffboardingView(string Customer, string Name, string CustomerStatus, bool LegalHold, int FloorDays, int? LegalKeepDays, DateOnly? FirstDay, int? FilesHeld, DateTimeOffset? CountedAt,
    IReadOnlyList<string> Unmet, PlatformRequestRow? Request, bool Running, IReadOnlyList<string> Steps, PlatformClosing? Closing);

/// <param name="Reason">Why the customer leaves.</param>
/// <param name="ContactName">Who at the customer is told and gets the certificate.</param>
/// <param name="ContactEmail">Their address.</param>
/// <param name="AgreedUntil">A later day agreed with the customer before which nothing is deleted.</param>
/// <param name="EarlierCertificate">The file of the certificate of an earlier deletion that is repeated after a restore (R-3378); then no new waiting time runs.</param>
public sealed record PlatformCloseBody(string? Reason, string? ContactName, string? ContactEmail, DateOnly? AgreedUntil = null, string? EarlierCertificate = null);

/// <summary>The vendor records what the customer said about the copy: <paramref name="State"/> received or declined, and in words who said it, when and how.</summary>
public sealed record PlatformCopyBody(string? State, string? Statement);

/// <param name="Reason">Why now.</param>
/// <param name="FilesHeld">The number of files on hold the asker saw: settled with the customer. One more later stops the deletion.</param>
/// <param name="HoldsSettled">Said by the asker: the customer confirmed that nothing on hold is still needed.</param>
/// <param name="OutsideCopiesUntil">The last day on which a copy the product cannot reach still exists.</param>
/// <param name="NoOutsideCopies">There is no such copy.</param>
/// <param name="OutsideCopiesNote">What they are and where, or why there are none.</param>
public sealed record PlatformDeleteBody(string? Reason, int? FilesHeld, bool HoldsSettled, DateOnly? OutsideCopiesUntil, bool NoOutsideCopies, string? OutsideCopiesNote);

/// <summary>Starting an approved deletion: the customer's code, typed.</summary>
public sealed record PlatformStartDeletionBody(string? Code);

public sealed record PlatformNoteBody(string? Note);

public sealed record PlatformMoveBody(string? ToCluster, string? Reason);

/// <summary>
/// Where a move stands: the server the customer is on, the server an open approval names (<paramref name="ApprovedTo"/>), the move this host runs or ran (<paramref name="Run"/>), and whether one was cut off
/// (<paramref name="CutOff"/>: the registry says running, this host does not run it). The moves so far are <see cref="IPlatformCustomers.MovesAsync"/>.
/// </summary>
public sealed record PlatformMoveView(string? Cluster, string? ApprovedTo, bool CutOff, PlatformOperationState? Run);

/// <summary>The answer of an action on a leaving customer: the new state, or the refusals (error keys; the first one leads).</summary>
public sealed record PlatformOffboardingResult(bool Done, IReadOnlyList<string> Errors, PlatformOffboardingView? View = null, bool NotFound = false)
{
    public static readonly PlatformOffboardingResult Missing = new(false, [], null, true);

    public static PlatformOffboardingResult Refused(params IReadOnlyList<string> errors) => new(false, errors);
}

/// <summary>A certificate as it is kept and handed out: its words, the signature, the key that made it and <paramref name="SignedText"/>, the very bytes that were signed (base64), which openssl can check.</summary>
public sealed record PlatformCertificate(string Number, JsonElement Certificate, string Signature, string KeyId, string PublicKey, string SignedText, string Algorithm);

/// <summary>
/// A customer who leaves (slice G19; FR-ADM-PLT-11, FR-KRN-TEN-10): closing and deleting are asked for by one person and approved by another; an approved deletion is started by a platform admin and runs in the
/// background. The approvals themselves are <see cref="IPlatformRequests"/>.
/// </summary>
public interface IPlatformOffboarding
{
    Task<PlatformOffboardingView?> GetAsync(PlatformCaller caller, string code, CancellationToken cancellationToken);

    Task<PlatformOffboardingResult> AskCloseAsync(PlatformCaller caller, string code, PlatformCloseBody body, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformOffboardingResult> RecordCopyAsync(PlatformCaller caller, string code, PlatformCopyBody body, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformOffboardingResult> AskDeleteAsync(PlatformCaller caller, string code, PlatformDeleteBody body, PlatformRequestInfo request, CancellationToken cancellationToken);

    /// <summary>Starts an approved deletion, or goes on with one that stopped.</summary>
    Task<PlatformOffboardingResult> StartDeletionAsync(PlatformCaller caller, string code, PlatformStartDeletionBody body, PlatformRequestInfo request, CancellationToken cancellationToken);

    /// <summary>A person confirms that the copies outside the product's reach are gone.</summary>
    Task<PlatformOffboardingResult> ConfirmOutsideAsync(PlatformCaller caller, string code, PlatformNoteBody body, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformCertificate?> CertificateAsync(PlatformCaller caller, string code, PlatformRequestInfo request, CancellationToken cancellationToken);
}

/// <summary>Moving a customer to another database server from the console (slice G19, R-3379; the move itself is S1.74a's): asked, approved by a platform admin, then started.</summary>
public interface IPlatformMoves
{
    Task<PlatformRequestResult> AskAsync(PlatformCaller caller, string code, PlatformMoveBody body, PlatformRequestInfo request, CancellationToken cancellationToken);

    /// <summary>Starts the approved move in this host's background.</summary>
    Task<PlatformOperationResult> StartAsync(PlatformCaller caller, string code, PlatformMoveBody body, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformMoveView?> StateAsync(PlatformCaller caller, string code, CancellationToken cancellationToken);

    /// <summary>Ends a move whose host stopped in the middle: the customer goes on where the registry says they are.</summary>
    Task<PlatformOperationResult> AbortAsync(PlatformCaller caller, string code, PlatformMoveBody body, PlatformRequestInfo request, CancellationToken cancellationToken);
}
