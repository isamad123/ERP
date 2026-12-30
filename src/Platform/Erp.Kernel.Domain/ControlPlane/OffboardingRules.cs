namespace Erp.Kernel.Domain.ControlPlane;

/// <summary>States of a customer who leaves (<c>cp.tenant_offboardings.status</c>; slice G19, CR-238).</summary>
public static class OffboardingStatuses
{
    /// <summary>Closed for the customer's people; nothing was deleted and everything can be taken back.</summary>
    public const string Closed = "closed";

    /// <summary>The deletion has begun: it can be stopped only by a failure or a legal hold, and never taken back.</summary>
    public const string Deleting = "deleting";

    public const string Deleted = "deleted";

    /// <summary>The customer stayed: the closing was taken back before anything was deleted.</summary>
    public const string Cancelled = "cancelled";
}

/// <summary>What was said about the full copy (R-3374).</summary>
public static class CopyStatements
{
    public const string Received = "received";
    public const string Declined = "declined";

    public const string ByCustomer = "customer";
    public const string ByVendor = "vendor";
}

/// <summary>The steps of a deletion in their order (R-3376). A step is done again from its start when the deletion was interrupted in it, so each may find that its work is already done.</summary>
public static class OffboardingSteps
{
    public const string Look = "look";
    public const string Addresses = "addresses";
    public const string Copies = "copies";
    public const string Databases = "databases";
    public const string Logins = "logins";
    public const string Files = "files";
    public const string Exchange = "exchange";
    public const string Backups = "backups";
    public const string Keys = "keys";
    public const string Registry = "registry";
    public const string Check = "check";

    public static readonly IReadOnlyList<string> All = [Look, Addresses, Copies, Databases, Logins, Files, Exchange, Backups, Keys, Registry, Check];
}

/// <summary>What a deletion counts before it begins (texts <c>pcl.found.&lt;code&gt;</c>).</summary>
public static class OffboardingFound
{
    public const string Databases = "databases";
    public const string Logins = "logins";
    public const string Addresses = "addresses";
    public const string Files = "files";
    public const string ExchangeFiles = "exchange_files";
    public const string Backups = "backups";
    public const string Secrets = "secrets";
}

/// <summary>What stays after a deletion, as the certificate names it (texts <c>pcl.kept.&lt;code&gt;</c>; the reasons stand in the slice file, R-3377).</summary>
public static class OffboardingKept
{
    public const string Identity = "identity";
    public const string Contract = "contract";
    public const string Anchors = "anchors";
    public const string VendorLog = "vendor_log";
    public const string Closing = "closing";

    public static IReadOnlyList<string> All { get; } = [Identity, Contract, Anchors, VendorLog, Closing];
}

/// <summary>Error keys (texts in the console's catalogues).</summary>
public static class OffboardingErrors
{
    public const string AtTheCustomers = "errors.platform.offboarding.on_prem";
    public const string NoDatabase = "errors.platform.offboarding.no_database";
    public const string NotClosed = "errors.platform.offboarding.not_closed";
    public const string Begun = "errors.platform.offboarding.begun";
    public const string KeepNotSet = "errors.platform.offboarding.keep_not_set";
    public const string TooEarly = "errors.platform.offboarding.too_early";
    public const string LegalHold = "errors.platform.offboarding.legal_hold";
    public const string CopyMissing = "errors.platform.offboarding.copy_missing";
    public const string HoldsNotCounted = "errors.platform.offboarding.holds_not_counted";
    public const string HoldsNotSettled = "errors.platform.offboarding.holds_not_settled";
    public const string MoreHolds = "errors.platform.offboarding.more_holds";
    public const string Busy = "errors.platform.offboarding.busy";
    public const string OutsideCopies = "errors.platform.offboarding.outside_copies";
    public const string Contact = "errors.platform.offboarding.contact";
    public const string AgreedDay = "errors.platform.offboarding.agreed_day";
    public const string TypeTheCode = "errors.platform.offboarding.type_the_code";
    public const string NoApproval = "errors.platform.offboarding.no_approval";
    public const string StatementChanged = "errors.platform.offboarding.statement_changed";
    public const string StatementInvalid = "errors.platform.offboarding.statement_invalid";
    public const string OutsideNotYet = "errors.platform.offboarding.outside_not_yet";
    public const string NotConfigured = "errors.platform.offboarding.not_configured";
    public const string CertificateInvalid = "errors.platform.offboarding.certificate_invalid";
}

/// <summary>Why a deletion stopped (<c>cp.tenant_offboardings.error_code</c>; texts <c>pcl.stop.&lt;code&gt;</c>). In <see cref="OffboardingSteps.Look"/> nothing was touched yet.</summary>
public static class OffboardingStops
{
    public const string ServerUnreachable = "server_unreachable";

    /// <summary>The console's login of a server may not remove what is there; the operator command <c>cluster credentials</c> gives it the customers' logins (R-3340).</summary>
    public const string ServerRights = "server_rights";
    public const string ForeignDatabase = "foreign_database";
    public const string FilesUnreachable = "files_unreachable";
    public const string SecretsUnreachable = "secrets_unreachable";
    public const string BackupsUnreachable = "backups_unreachable";
    public const string BackupUnreadable = "backup_unreadable";
    public const string ExchangeUnknown = "exchange_unknown";

    /// <summary>The file store, the backup folder or the exchange folder carries the mark of another installation: a customer there may have the same code (R-3721).</summary>
    public const string ForeignStore = "foreign_store";

    /// <summary>One of them carries no mark, so nobody can say whose it is.</summary>
    public const string UnmarkedStore = "unmarked_store";
    public const string MoreHolds = "more_holds";
    public const string ConditionsChanged = "conditions_changed";
    public const string LegalHold = "legal_hold";
    public const string LeftOver = "left_over";
    public const string Interrupted = "interrupted";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [ServerUnreachable, ForeignDatabase, FilesUnreachable, SecretsUnreachable, BackupsUnreachable, BackupUnreadable, ExchangeUnknown, ForeignStore, UnmarkedStore, MoreHolds, ConditionsChanged,
        LegalHold, LeftOver, Interrupted, Failed];
}

/// <summary>What decides whether a customer's data may be deleted, read at the same moment.</summary>
/// <param name="OnPremises">This installation stands at the customer.</param>
/// <param name="HasDatabase">The customer has (or had, once the deletion began) a production database here.</param>
/// <param name="Status">The state of the customer's leaving, null when they are not closed.</param>
/// <param name="ClosedAt">When the customer was closed.</param>
/// <param name="AgreedUntil">A later day agreed with the customer, if any.</param>
/// <param name="LegalKeepDays">The host setting; null while nobody set it.</param>
/// <param name="LegalHold">The customer is on legal hold.</param>
/// <param name="CopyState">Received or declined, null while nothing was said.</param>
/// <param name="FilesHeld">Files the customer's own people put on hold; null when they were not counted since the closing.</param>
/// <param name="Busy">A move, a release or the making of a test copy works on the customer.</param>
/// <param name="Repeats">The data was deleted before and came back with a backup from before that (R-3378): time, copy and the customer's holds were settled then, a signed certificate says so.</param>
public sealed record OffboardingFacts(bool OnPremises, bool HasDatabase, string? Status, DateTimeOffset? ClosedAt, DateOnly? AgreedUntil, int? LegalKeepDays, bool LegalHold, string? CopyState, int? FilesHeld, bool Busy, bool Repeats = false);

/// <summary>
/// When and under which conditions the data of a customer who leaves may be deleted (slice G19, R-3372 to R-3375; FR-ADM-PLT-11, FR-KRN-TEN-10). Pure: the services read the facts and ask here, at the
/// request, at the approval and again when the deletion is started.
/// </summary>
public static class OffboardingRules
{
    /// <summary>Full days between the closing and the first possible deletion. A rule of the platform: a floor nobody can lower, whatever the setting says.</summary>
    public const int FloorDays = 30;

    /// <summary>Fails closed: anything but a whole number of days from 0 to 100 years counts as not set, and then nothing can be deleted (R-3373).</summary>
    public static int? KeepDays(string? setting) =>
        int.TryParse(setting, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var days) && days <= 36_525 ? days : null;

    /// <summary>
    /// The first day (UTC) on which the deletion may begin: after the floor, after the legal period, and not before the day agreed with the customer. Null while the legal period is not set.
    /// Counted in full days: the day of the closing itself does not count.
    /// </summary>
    public static DateOnly? FirstDay(DateTimeOffset closedAt, int? legalKeepDays, DateOnly? agreedUntil)
    {
        if (legalKeepDays is not { } keep)
        {
            return null;
        }

        var first = DateOnly.FromDateTime(closedAt.UtcDateTime).AddDays(Math.Max(FloorDays, keep) + 1);
        return agreedUntil is { } agreed && agreed > first ? agreed : first;
    }

    /// <summary>Every condition that is not met, the one that takes longest first; empty when the data may be deleted.</summary>
    public static IReadOnlyList<string> Unmet(OffboardingFacts facts, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.OnPremises)
        {
            return [OffboardingErrors.AtTheCustomers];
        }

        if (!facts.HasDatabase)
        {
            return [OffboardingErrors.NoDatabase];
        }

        if (facts.Status != OffboardingStatuses.Closed || facts.ClosedAt is not { } closedAt)
        {
            return [facts.Status is OffboardingStatuses.Deleting or OffboardingStatuses.Deleted ? OffboardingErrors.Begun : OffboardingErrors.NotClosed];
        }

        var unmet = new List<string>();
        if (facts.LegalHold)
        {
            unmet.Add(OffboardingErrors.LegalHold);
        }

        if (!facts.Repeats)
        {
            if (FirstDay(closedAt, facts.LegalKeepDays, facts.AgreedUntil) is not { } first)
            {
                unmet.Add(OffboardingErrors.KeepNotSet);
            }
            else if (DateOnly.FromDateTime(now.UtcDateTime) < first)
            {
                unmet.Add(OffboardingErrors.TooEarly);
            }

            if (facts.CopyState is not (CopyStatements.Received or CopyStatements.Declined))
            {
                unmet.Add(OffboardingErrors.CopyMissing);
            }

            if (facts.FilesHeld is null)
            {
                unmet.Add(OffboardingErrors.HoldsNotCounted);
            }
        }

        if (facts.Busy)
        {
            unmet.Add(OffboardingErrors.Busy);
        }

        return unmet;
    }
}
