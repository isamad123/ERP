using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.Notifications;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>
/// Who is signed in (slice S1.12b, S1.12 ruling Q9): the person's name, language and time zone, the companies where they
/// hold any role today, their permission codes with the companies each covers (from the one access engine), their
/// second-factor state (the same rule as sign-in) and the number style in force (ruling Q6). Read only; the web shell uses
/// it to show or hide things and the server keeps deciding every request.
/// </summary>
public sealed class SessionContextService(ITenantConnectionProvider tenant, ICurrentActor actor, AccessEngine access, ISettings settings, IClock clock, ITenantContext? tenantContext = null,
    Contracts.Access.SupportGrantContext? support = null)
    : ISessionContextService
{
    public async Task<SessionContextView?> GetAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var userId = actor.UserId;
        var now = clock.UtcNow;
        var grants = await access.GrantsAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        // Slice S1.63b: a vendor person under a support grant is no user of the customer; the shell shows their name and the grant's end, in the customer's own
        // language and time zone (those of its system account, set at provisioning; review L4), never a value built into the code.
        var supported = support is { IsBound: true };
        var user = (await NotificationConsumer.ReadAsync(connection, tx,
                "select display_name, btrim(language), time_zone, default_company_id, case when access_limit is not null then access_valid_to end, access_limit is not null from iam.users where id = $1",
                r => (Name: r.GetString(0), Language: r.GetString(1), TimeZone: r.GetString(2), DefaultCompany: r.IsDBNull(3) ? (Guid?)null : r.GetGuid(3), LeaverUntil: r.IsDBNull(4) ? (DateOnly?)null : r.GetFieldValue<DateOnly>(4), Limited: r.GetBoolean(5)),
                cancellationToken, supported ? ControlPlane.Provisioning.BaselineSeed.SystemUserId : userId).ConfigureAwait(false)).SingleOrDefault();
        if (supported && user.Name is not null)
        {
            user = (support!.VendorName, user.Language, user.TimeZone, null, null, false);
        }
        if (user.Name is null)
        {
            return null; // a token of a person who no longer exists (never issued in practice): nothing to show
        }

        // Companies where the person holds any permission today; a role for all companies opens every active company.
        var all = grants.Any(g => g.Companies is null);
        var named = grants.Where(g => g.Companies is not null).SelectMany(g => g.Companies!).Distinct().ToArray();
        var rows = await NotificationConsumer.ReadAsync(connection, tx, """
            select id, code, name_i18n::text, created_at from org.companies
            where not is_deleted and is_active and status = 'active' and ($1 or id = any($2))
            order by code
            """, r => (Company: new SessionCompanyView(r.GetGuid(0), r.GetString(1), Names(r.GetString(2))), Created: r.GetFieldValue<DateTimeOffset>(3)),
            cancellationToken, all, named).ConfigureAwait(false);
        var companies = rows.Select(r => r.Company).ToList();

        // The stored default company when it is still one of them, else the customer's oldest company among them.
        var defaultCompany = companies.FirstOrDefault(c => c.Id == user.DefaultCompany)?.Id
            ?? rows.OrderBy(r => r.Created).ThenBy(r => r.Company.Id).Select(r => (Guid?)r.Company.Id).FirstOrDefault();
        var mfa = support is { IsBound: true } ? new SessionMfaView(false, [], null) : await MfaAsync(connection, tx, userId, now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        // The number style follows the company in hand when it is one of the person's companies (deviation h of CR-063).
        var numbersCompany = companyId is { } asked && companies.Any(c => c.Id == asked) ? asked : defaultCompany;
        var context = new SettingContext(numbersCompany, userId);
        var digits = (await settings.GetAsync(KernelSettingKeys.LocNumberDigits, context, cancellationToken).ConfigureAwait(false)).Value.GetString() ?? "western";
        var grouping = (await settings.GetAsync(KernelSettingKeys.LocNumberGrouping, context, cancellationToken).ConfigureAwait(false)).Value.GetString() ?? "international";

        var enabled = (await settings.GetAsync(KernelSettingKeys.LocLanguagesEnabled, context, cancellationToken).ConfigureAwait(false)).Value;
        var enabledList = enabled.ValueKind == JsonValueKind.Array ? enabled.EnumerateArray().Select(x => x.GetString() ?? "en").ToList() : ["en", "ur"];
        var defaultLanguage = (await settings.GetAsync(KernelSettingKeys.LocLanguageDefault, context, cancellationToken).ConfigureAwait(false)).Value.GetString() ?? "en";
        var fallbackLanguage = (await settings.GetAsync(KernelSettingKeys.LocLanguageFallback, context, cancellationToken).ConfigureAwait(false)).Value.GetString() ?? "en";

        return new SessionContextView(userId, user.Name, user.Language, user.TimeZone, defaultCompany, companies,
            user.Limited ? [.. grants.Where(g => g.Code != IdentityPermissions.SelfManage)] : grants, mfa, // G24: the page of the own account is closed to a leaver, so it is not offered
            new NumberFormatView(digits, grouping),
            new LanguageView(enabledList, defaultLanguage, fallbackLanguage))
        {
            Environment = await EnvironmentAsync(context, cancellationToken).ConfigureAwait(false),
            LeaverUntil = user.LeaverUntil,
            Support = support is { IsBound: true } ? new SupportSessionView(support.GrantId, support.VendorName, support.ExpiresAt, support.Areas) : null,
        };
    }

    /// <summary>Slice S1.63b (FR-ADM-NAV-05): the environment banner's facts from the server's own tenant answer, never from the request.</summary>
    private async Task<EnvironmentView> EnvironmentAsync(SettingContext context, CancellationToken cancellationToken)
    {
        if (tenantContext is Application.ControlPlane.Tenancy.TenantContext { IsResolved: true } bound && !bound.Tenant.IsProduction)
        {
            // S1.74b (FR-KRN-INT-08, R-1521): a partner's sandbox says where to connect; production and UAT never do.
            SandboxView? sandbox = null;
            if (bound.Tenant.EnvType == Application.ControlPlane.Tenancy.EnvironmentTypes.Sandbox)
            {
                await using var c = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                await using var command = new NpgsqlCommand("select count(*) from iam.api_clients where status = 'active' and not is_deleted", c);
                sandbox = new SandboxView("/api/iam/oauth/token", (int)(long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!, bound.Tenant.OutboundAllowlist.Count);
            }

            return new EnvironmentView(bound.Tenant.EnvType, bound.Tenant.SourceTakenAt, bound.Tenant.ExpiresAt, false) { Sandbox = sandbox };
        }

        var confirm = (await settings.GetAsync(KernelSettingKeys.CfgConfirmProductionEdits, context, cancellationToken).ConfigureAwait(false)).Value;
        return new EnvironmentView(Application.ControlPlane.Tenancy.EnvironmentTypes.Production, null, null, confirm.ValueKind == System.Text.Json.JsonValueKind.True);
    }

    /// <summary>The second-factor state as sign-in works it out (<c>AuthenticationService.ContinueAsync</c>).</summary>
    private static async Task<SessionMfaView> MfaAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var policy = await IdentitySettings.ReadAsync(connection, tx, userId, now, cancellationToken).ConfigureAwait(false);
        var kinds = await NotificationConsumer.ReadAsync(connection, tx, "select distinct kind from iam.mfa_devices where user_id = $1 and status = 'active' order by kind",
            r => r.GetString(0), cancellationToken, userId).ConfigureAwait(false);
        List<string> usable = [.. kinds.Where(k => k != MfaKinds.Email || policy.Mfa.AllowedMethods.Contains(MfaKinds.Email, StringComparer.Ordinal))];
        DateTimeOffset? enrolBy = null;
        if (policy.Mfa.Required && usable.Count == 0)
        {
            var activatedAt = await IdentityDb.ActivatedAtAsync(connection, tx, userId, cancellationToken).ConfigureAwait(false) ?? now;
            enrolBy = policy.Mfa.GraceEndsAt(activatedAt);
        }

        return new SessionMfaView(policy.Mfa.Required, usable, enrolBy);
    }

    private static Dictionary<string, string> Names(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String)
            .ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
    }
}
