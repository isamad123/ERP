using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// The box "needs an authenticator app" of a user (G28, CR-243; product owner's answer R-3417). Ticking tightens and is in force at once. Unticking loosens (R-1251): a second person decides, who may decide
/// changes and reset second steps for every company the account reaches; nobody unticks or decides about their own (FR-XM-32). The only person who could decide it unticks for somebody else alone, as for a
/// security setting (R-3343, R-3773).
/// </summary>
public sealed partial class AccessAdministrationService : IAuthenticatorBoxService
{
    public const string OwnBox = "errors.user.mfa_own_box";
    public const string BoxNotTicked = "errors.user.mfa_not_required";
    public const string BoxChanged = "errors.user.mfa_changed_meanwhile";
    public const string BoxWaiting = "errors.user.mfa_off_waiting";

    public Task<AccessResult> SetRequiredAsync(Guid userId, bool? required, string? reason, CancellationToken cancellationToken) =>
        RunAsync(IdentityPermissions.ResetMfa, async (c, tx, now, by) =>
        {
            if (required is not { } ticked)
            {
                return AccessResult.Invalid(InvalidRequest);
            }

            if (string.IsNullOrWhiteSpace(reason))
            {
                return AccessResult.Invalid(ReasonRequired);
            }

            var today = Today(now);
            if (!await LockUserAsync(c, tx, userId, cancellationToken).ConfigureAwait(false)
                || !await PeopleReach.SeesAsync(c, tx, caller, IdentityPermissions.ResetMfa, userId, by, today, cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.NotFound;
            }

            var reach = await AccountReach.OfAsync(c, tx, userId, today, cancellationToken).ConfigureAwait(false);
            if (!await reach.CoveredByAsync(caller, IdentityPermissions.ResetMfa, cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.Forbidden(AccountReach.NotCovered);
            }

            var state = (await AuthenticatorDemand.OfAsync(c, tx, userId, today, cancellationToken).ConfigureAwait(false))!;
            if (ticked)
            {
                if (!state.ByHand)
                {
                    await IdentityDb.ExecuteAsync(c, tx, """
                        update iam.users set mfa_required = true, mfa_waived_for = null, mfa_decided_at = $2, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1
                        """, cancellationToken, userId, now, by).ConfigureAwait(false);
                    await IdentityDb.RaiseAsync(c, tx, IdentityEvents.MfaDemandSet, userId, by, now, new { mfa_required = true, reason = reason.Trim() }, cancellationToken).ConfigureAwait(false);
                }

                return AccessResult.Done(userId);
            }

            if (userId == by)
            {
                return AccessResult.Forbidden(OwnBox);
            }

            if (!state.Required)
            {
                return AccessResult.Invalid(BoxNotTicked);
            }

            if (await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.maker_checker_requests where status = 'pending' and action_type = $1 and subject_id = $2 and created_at > $3)", cancellationToken,
                    AccessChange.AuthenticatorOff, userId, now.AddDays(-await AccessDb.SettingIntAsync(c, tx, IdentitySettings.MakerCheckerExpiryDays, 7, cancellationToken).ConfigureAwait(false))).ConfigureAwait(false))
            {
                return AccessResult.Invalid(BoxWaiting);
            }

            var change = new AccessChange { Kind = AccessChange.AuthenticatorOff, UserId = userId, WaivedFor = state.Reasons, BoxDecidedAt = state.DecidedAt, Reason = reason.Trim() };
            var alone = await MayDecideForAsync(c, tx, change, allCompanies: false, cancellationToken).ConfigureAwait(false)
                && !await SomebodyElseDecidesAsync(c, tx, userId, reach, by, now, cancellationToken).ConfigureAwait(false);
            return alone
                ? await ApplyAuthenticatorOffAsync(c, tx, change, now, by, cancellationToken).ConfigureAwait(false)
                : await SubmitAsync(c, tx, change, now, by, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Whether somebody else may decide it, or could until a short while ago (R-3773): for all companies; for every company the account reaches; for an account of ordinary roles only, for one of the
    /// companies the person belongs to.
    /// </summary>
    private static async Task<bool> SomebodyElseDecidesAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid user, AccountReach reach, Guid by, DateTimeOffset now, CancellationToken ct)
    {
        string[] rights = [AccessControlPermissions.ApproveChanges, IdentityPermissions.ResetMfa];
        var since = await SecondPerson.SinceAsync(c, tx, now, ct).ConfigureAwait(false);
        if ((await SecondPerson.OthersAsync(c, tx, by, rights, [user], now, ct, since).ConfigureAwait(false)).Count > 0)
        {
            return true;
        }

        if (reach.All)
        {
            return false;
        }

        IReadOnlyList<Guid> companies = reach.Companies;
        if (companies.Count == 0)
        {
            await using var command = IdentityDb.Command(c, tx, """
                select default_company_id from iam.users where id = $1 and default_company_id is not null
                union select company_id from iam.user_roles where user_id = $1 and company_id is not null
                union select gr.company_id from iam.user_group_members m join iam.user_group_roles gr on gr.group_id = m.group_id where m.user_id = $1 and gr.company_id is not null
                """, user);
            companies = await AccessDb.IdsAsync(command, ct).ConfigureAwait(false);
        }

        var deciders = new List<IReadOnlyList<Guid>>();
        foreach (var company in companies)
        {
            deciders.Add(await SecondPerson.OthersAsync(c, tx, by, rights, [user], now, ct, since, company).ConfigureAwait(false));
        }

        return reach.Companies.Count > 0
            ? deciders.Skip(1).Aggregate(deciders[0].AsEnumerable(), (some, next) => some.Intersect(next)).Any()
            : deciders.Any(d => d.Count > 0);
    }

    /// <summary>A held unticking is still what the approver sees: the box was not changed by hand since, it is ticked, and for no reason that came after the request.</summary>
    private async Task<AccessResult?> ValidateAuthenticatorOffAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, CancellationToken ct)
    {
        if (change.UserId is not { } user || change.WaivedFor is not { } against)
        {
            return AccessResult.Invalid(InvalidRequest);
        }

        if (!await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.users where id = $1 and not is_deleted and not is_system)", ct, user).ConfigureAwait(false)
            || await AuthenticatorDemand.OfAsync(c, tx, user, Today(clock.UtcNow), ct).ConfigureAwait(false) is not { } state)
        {
            return AccessResult.Invalid(UserNotFound);
        }

        return !state.Required ? AccessResult.Invalid(BoxNotTicked)
            : state.DecidedAt != change.BoxDecidedAt || state.Reasons.Except(against, StringComparer.Ordinal).Any() ? AccessResult.Invalid(BoxChanged)
            : null;
    }

    /// <summary>Unticks the box: against the reasons it was asked for, or, when only an administrator had ticked it, back to its start value. An app that is set up stays and is still asked for.</summary>
    private static async Task<AccessResult> ApplyAuthenticatorOffAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        var user = change.UserId!.Value;
        if (!await LockUserAsync(c, tx, user, ct).ConfigureAwait(false))
        {
            return AccessResult.Invalid(UserNotFound);
        }

        var against = change.WaivedFor!.ToArray();
        await IdentityDb.ExecuteAsync(c, tx, """
            update iam.users set mfa_required = case when cardinality($2::text[]) > 0 then false end, mfa_waived_for = case when cardinality($2::text[]) > 0 then $2::text[] end,
                mfa_decided_at = $3, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1
            """, ct, user, against, now, by).ConfigureAwait(false);
        await IdentityDb.RaiseAsync(c, tx, IdentityEvents.MfaDemandEnded, user, by, now, new { mfa_required = false, against, reason = change.Reason }, ct).ConfigureAwait(false);
        return AccessResult.Done(user);
    }

    private static async Task<bool> LockUserAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid user, CancellationToken ct) =>
        await IdentityDb.ScalarAsync<Guid?>(c, tx, "select id from iam.users where id = $1 and not is_deleted and not is_system for update", ct, user).ConfigureAwait(false) is not null;

    /// <summary>What the approver of an unticking sees: why the box is ticked, reason by reason.</summary>
    private static async Task<IReadOnlyList<ChangeDetail>> DescribeAuthenticatorOffAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid user, DateOnly today, CancellationToken ct)
    {
        const string label = "changes.detail.tickedFor";
        var details = new List<ChangeDetail>();
        if (await AuthenticatorDemand.OfAsync(c, tx, user, today, ct).ConfigureAwait(false) is not { } state)
        {
            return details;
        }

        if (state.ByHand)
        {
            details.Add(new ChangeDetail(label, "key", "changes.detail.tickedByHand"));
        }

        if (state.Everybody)
        {
            details.Add(new ChangeDetail(label, "key", "changes.detail.tickedForEverybody"));
        }

        foreach (var role in state.Roles)
        {
            details.Add(new ChangeDetail(label, "names", Names: await NamesAsync(c, tx, RoleName, role, ct).ConfigureAwait(false)));
        }

        return details;
    }
}
