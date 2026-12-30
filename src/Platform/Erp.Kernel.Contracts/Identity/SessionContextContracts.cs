namespace Erp.Kernel.Contracts.Identity;

/// <summary>
/// Who is signed in (slice S1.12b, S1.12 ruling Q9; contract "Session context API"): what the web shell needs to show or
/// hide menus and buttons, choose the language, time zone and number style, and offer the company switcher. It is never an
/// authorization: the server checks every request again.
/// </summary>
/// <param name="UserId">The signed-in person (<c>iam.users.id</c>).</param>
/// <param name="DisplayName">The person's display name.</param>
/// <param name="Language">The person's language (<c>iam.users.language</c>, always set); the web starts every sign-in in it (ruling 2026-11-21).</param>
/// <param name="TimeZone">The person's time zone (<c>iam.users.time_zone</c>, always set).</param>
/// <param name="DefaultCompanyId">The person's default company when it is one of <paramref name="Companies"/>, else the oldest of them.</param>
/// <param name="Companies">Active companies where the person holds any role today (a role for all companies: every active company).</param>
/// <param name="Permissions">Permission codes held today, each with the companies it covers (null: all companies).</param>
/// <param name="Mfa">Second-factor state, worked out as sign-in does.</param>
/// <param name="Numbers">Digits and grouping on screens for the requested company (ruling Q6).</param>
/// <param name="Languages">The customer's enabled languages, default and fallback (S1.19a, additive).</param>
public sealed record SessionContextView(
    Guid UserId,
    string DisplayName,
    string Language,
    string TimeZone,
    Guid? DefaultCompanyId,
    IReadOnlyList<SessionCompanyView> Companies,
    IReadOnlyList<PermissionGrantView> Permissions,
    SessionMfaView Mfa,
    NumberFormatView Numbers,
    LanguageView Languages)
{
    /// <summary>
    /// Which environment this is (slice S1.63b, FR-ADM-NAV-05, additive): the web shows its banner on every page and, in production when the customer switched
    /// <c>cfg.confirm_production_edits</c> on, asks before saving.
    /// </summary>
    public EnvironmentView Environment { get; init; } = EnvironmentView.Production;

    /// <summary>A vendor person reading under a support grant (slice S1.63b): when it ends; null for the customer's own people.</summary>
    public SupportSessionView? Support { get; init; }

    /// <summary>The last day of the limited sign-in of a person who left (gap part G24, R-3861); null for everybody else.</summary>
    public DateOnly? LeaverUntil { get; init; }
}

/// <summary>
/// The environment of the database the request reached (slice S1.63b): <c>production</c>, <c>uat</c> or <c>sandbox</c>; a copy's production snapshot time and a
/// sandbox's end; whether saving in production is confirmed first.
/// </summary>
/// <summary>A partner's sandbox (S1.74b, FR-KRN-INT-08): the OAuth token path of the S1.27c API clients, how many active clients the sandbox has and how many test recipients its outbound list allows.</summary>
public sealed record SandboxView(string TokenPath, int ApiClients, int AllowedRecipients);

public sealed record EnvironmentView(string Type, DateTimeOffset? CopiedAt, DateTimeOffset? ExpiresAt, bool ConfirmEdits)
{
    /// <summary>S1.74b (FR-KRN-INT-08, R-1521): only in a sandbox copy, what a partner needs to connect: the token path, the machine clients and the recipients mail may reach. Never on production.</summary>
    public SandboxView? Sandbox { get; init; }

    public static EnvironmentView Production { get; } = new("production", null, null, false);
}

/// <summary>A support grant's session (slice S1.63b): read only, until <paramref name="ExpiresAt"/>, by the vendor person named.</summary>
public sealed record SupportSessionView(Guid GrantId, string VendorName, DateTimeOffset ExpiresAt, IReadOnlyList<string> Areas);

/// <summary>A company of the switcher: id, code and name per language (<c>org.companies.name_i18n</c>).</summary>
public sealed record SessionCompanyView(Guid Id, string Code, IReadOnlyDictionary<string, string> Name);

/// <summary>A permission held today and the companies it covers (null: all companies).</summary>
public sealed record PermissionGrantView(string Code, IReadOnlyList<Guid>? Companies);

/// <summary>Second-factor state: required by policy, methods in use, and the enrolment deadline while the grace period runs.</summary>
public sealed record SessionMfaView(bool Required, IReadOnlyList<string> Methods, DateTimeOffset? EnrolBy);

/// <summary>Settings <c>loc.number.digits</c> and <c>loc.number.grouping</c> in effect (S1.12 ruling Q6).</summary>
public sealed record NumberFormatView(string Digits, string Grouping);

/// <summary>Settings <c>loc.languages.enabled</c>, <c>loc.language.default</c> and <c>loc.language.fallback</c> in effect (S1.19a, ruling Q5).</summary>
public sealed record LanguageView(IReadOnlyList<string> Enabled, string Default, string Fallback);

/// <summary>The session context of the signed-in person (S1.12 ruling Q9).</summary>
public interface ISessionContextService
{
    /// <summary>
    /// The context (null when the signed-in id names no person); <paramref name="companyId"/> chooses the company layer of
    /// the number settings when it is one of the person's companies.
    /// </summary>
    Task<SessionContextView?> GetAsync(Guid? companyId, CancellationToken cancellationToken);
}
