using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>
/// The daily job that disables accounts whose last day is over (S1.94b, R-3110), each through <see cref="IUserDisabling"/>: the same steps as an administrator's change, so sessions, remembered
/// browsers and phones end. The last tenant administrator is never disabled and is named to the operator in the run's log. The refusal at sign-in does not wait for this job
/// (<see cref="AccountEnd"/>). An invited person who never came stays invited; their link no longer works.
/// </summary>
public sealed class AccountEndJob : IJobHandler
{
    public const string JobCode = "kernel.account_end";
    public const string Reason = "access_end_date";

    public string Code => JobCode;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var now = job.Services.GetRequiredService<IClock>().UtcNow;
        var disabling = job.Services.GetRequiredService<IUserDisabling>();
        await using var c = await IdentityDb.OpenAsync(job.Services.GetRequiredService<ITenantConnectionProvider>().DataSource, cancellationToken).ConfigureAwait(false);
        var today = await AccountEnd.TodayAsync(c, null, now, cancellationToken).ConfigureAwait(false);
        var (disabled, kept, after) = (0, 0, Guid.Empty);
        // One at a time, so a date moved while the job runs is seen.
        while (await IdentityDb.ScalarAsync<Guid?>(c, null, """
            select id from iam.users where access_valid_to < $1 and status in ('active', 'locked') and not is_deleted and not is_system and id > $2 order by id limit 1
            """, cancellationToken, today, after).ConfigureAwait(false) is { } user)
        {
            after = user;
            var outcome = await disabling.DisableAsync(user, Reason, cancellationToken).ConfigureAwait(false);
            disabled += outcome == UserDisableOutcome.Disabled ? 1 : 0;
            if (outcome == UserDisableOutcome.NotAllowed)
            {
                kept++;
                await job.LogAsync("warning", $"The account {user} has passed its last day and is not disabled, because it is the last tenant administrator. It cannot sign in: give it a later date or appoint another administrator.", cancellationToken).ConfigureAwait(false);
            }
        }

        await job.LogAsync("info", $"{disabled} account(s) disabled after their last day; {kept} kept.", cancellationToken).ConfigureAwait(false);
    }
}
