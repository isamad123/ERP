using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Domain.Entitlements;
using Erp.Kernel.Contracts.Generated;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>
/// The per-request check of a browser's session (S1.94b): one read of the person's row by its key. A date set to the past ends the account at the next request, not when the access token runs out.
/// The time zone comes from the host's settings cache.
/// </summary>
public sealed class AccountRequestChecker(ITenantConnectionProvider database, ISettings settings, IClock clock) : IAccountRequestChecker
{
    public async Task<bool> HasEndedAsync(Guid userId, CancellationToken cancellationToken)
    {
        DateOnly? last;
        await using (var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false))
        {
            last = await IdentityDb.ScalarAsync<DateOnly?>(c, null, "select access_valid_to from iam.users where id = $1 and access_valid_to is not null", cancellationToken, userId).ConfigureAwait(false);
        }

        return last is { } day && day < await TodayAsync(settings, clock.UtcNow, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<DateOnly> TodayAsync(ISettings settings, DateTimeOffset now, CancellationToken ct)
    {
        var zone = (await settings.GetAsync(KernelSettingKeys.OrgTimeZone, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        return LicenceStates.Today(now, LicenceStates.Zone(zone.ValueKind == JsonValueKind.String ? zone.GetString() : null));
    }
}
