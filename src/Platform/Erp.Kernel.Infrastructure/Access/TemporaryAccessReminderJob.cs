using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// The job <see cref="TemporaryAccessCodes.ReminderJob"/> (slice S1.63c Build item 15; FR-KRN-IAM-16, R-836), daily: a role given to a person with an end date that
/// falls within <see cref="TemporaryAccessCodes.NoticeDaysSetting"/> days is announced once (<c>iam.user_roles.expiry_notified_at</c>) to the person, to whoever
/// gave it and to whoever approved it. Nothing is ended here: the access engine reads only assignments valid on the day, so a role stops on its end date with no job
/// (a job that did not run never extends access).
/// </summary>
public sealed class TemporaryAccessReminderJob : IJobHandler
{
    public string Code => TemporaryAccessCodes.ReminderJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var now = job.Services.GetRequiredService<IClock>().UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        await using var c = await IdentityDb.OpenAsync(job.Services.GetRequiredService<ITenantConnectionProvider>().DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var days = await AccessDb.SettingIntAsync(c, tx, TemporaryAccessCodes.NoticeDaysSetting, 3, cancellationToken).ConfigureAwait(false);
        var system = BaselineSeed.SystemUserId;
        var due = await ApiClientService.ReadAsync(c, tx, """
            update iam.user_roles ur set expiry_notified_at = $1
            from iam.users u, iam.roles r
            where u.id = ur.user_id and r.id = ur.role_id and ur.expiry_notified_at is null and ur.valid_to is not null and ur.valid_to > $2 and ur.valid_to <= $3
              and ur.valid_from < ur.valid_to and not u.is_deleted and not u.is_system and u.status not in ('disabled', 'archived') and not r.is_deleted
            returning ur.id, ur.user_id, u.display_name, coalesce(r.name_i18n->>'en', r.code), ur.valid_to, ur.created_by, ur.approved_by
            """, r => (Id: r.GetGuid(0), User: r.GetGuid(1), Person: r.GetString(2), Role: r.GetString(3), Until: r.GetFieldValue<DateOnly>(4), By: r.GetGuid(5),
                Approver: r.IsDBNull(6) ? (Guid?)null : r.GetGuid(6)), cancellationToken, now, today, today.AddDays(days)).ConfigureAwait(false);
        foreach (var line in due)
        {
            var recipients = new[] { line.User, line.By, line.Approver ?? Guid.Empty }.Where(id => id != Guid.Empty && id != system).Distinct().ToArray();
            await IdentityDb.RaiseAsync(c, tx, TemporaryAccessCodes.EventExpiring, line.Id, system, now,
                new
                {
                    recipients,
                    user = line.User.ToString(),
                    role = line.Role,
                    person = line.Person,
                    until = line.Until.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                }, cancellationToken, "iam.user_role").ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        await job.LogAsync("info", $"{due.Count} temporary role(s) ending within {days} day(s) announced.", cancellationToken).ConfigureAwait(false);
    }
}
