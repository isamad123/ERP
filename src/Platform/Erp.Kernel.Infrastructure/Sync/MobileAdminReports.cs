using System.Globalization;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Notifications;

namespace Erp.Kernel.Infrastructure.Sync;

/// <summary>
/// The mobile administrator reports of spec 06a section 13A.3 (slice S1.69d item 19; FR-HRM-RPT-07; R-1572): six aggregates over the phones, their sessions, the receipts of what phones sent, the sign-in
/// attempts and the messages sent. A row is a count by platform, version, state, day, function or event; no row, summary or export names a person, an address, an installation identifier or a token
/// (the sign-in report counts attempts, never user names; the failure report counts people affected, never who). The window is whole days (UTC) and at most 92. The caller's own permission decides who
/// asks (HR's <c>hrm.reports.mobile.read</c>); this service reads the kernel's own tables so a module never names them.
/// </summary>
public sealed class MobileAdminReportService(ITenantConnectionProvider database, IClock clock) : IMobileAdminReports
{
    private static readonly Dictionary<string, string[]> Columns = new(StringComparer.Ordinal)
    {
        [MobileAdminReportCodes.Devices] = ["platform", "appVersion", "trustState", "devices", "activeInWindow", "lastSeenAt", "wipeUnconfirmed", "riskFlagged"],
        [MobileAdminReportCodes.Usage] = ["dimension", "code", "activeUsers", "activePhones", "actions"],
        [MobileAdminReportCodes.SignIns] = ["day", "success", "badPassword", "locked", "mfaFailed", "disabled", "phoneSessions", "browserSessions"],
        [MobileAdminReportCodes.SyncStatus] = ["day", "received", "accepted", "rejected", "inReview", "duplicate", "conflict", "successRate", "averageSkewSeconds"],
        [MobileAdminReportCodes.SyncFailures] = ["command", "errorCode", "outcome", "events", "phones", "people", "firstAt", "lastAt", "oldestAgeDays"],
        [MobileAdminReportCodes.Notifications] = ["channel", "eventCode", "queued", "sent", "failed", "dead", "total"],
    };

    public IReadOnlyList<string> Codes => MobileAdminReportCodes.All;

    public IReadOnlyList<string>? ColumnsOf(string code) => Columns.GetValueOrDefault(code);

    public MobileReportWindow DefaultWindow()
    {
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        return new MobileReportWindow(today.AddDays(-29), today);
    }

    public string? Check(MobileReportWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.To < window.From)
        {
            return MobileAdminReportCodes.RangeOrder;
        }

        return window.To.DayNumber - window.From.DayNumber + 1 > MobileAdminReportCodes.MostDays ? MobileAdminReportCodes.RangeTooLong : null;
    }

    public async Task<MobileReportPage?> ReadAsync(string code, MobileReportWindow window, int offset, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!Columns.ContainsKey(code) || Check(window) is not null)
        {
            return null;
        }

        var start = new DateTimeOffset(window.From.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = new DateTimeOffset(window.To.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        var (rows, summary) = code switch
        {
            MobileAdminReportCodes.Devices => await DevicesAsync(c, start, end, cancellationToken).ConfigureAwait(false),
            MobileAdminReportCodes.Usage => await UsageAsync(c, start, end, cancellationToken).ConfigureAwait(false),
            MobileAdminReportCodes.SignIns => await SignInsAsync(c, start, end, cancellationToken).ConfigureAwait(false),
            MobileAdminReportCodes.SyncStatus => await SyncStatusAsync(c, start, end, cancellationToken).ConfigureAwait(false),
            MobileAdminReportCodes.SyncFailures => await SyncFailuresAsync(c, start, end, cancellationToken).ConfigureAwait(false),
            _ => await NotificationsAsync(c, start, end, cancellationToken).ConfigureAwait(false),
        };
        var skip = Math.Max(0, offset);
        var take = Math.Clamp(limit, 1, 500);
        var page = rows.Skip(skip).Take(take).ToList();
        return new MobileReportPage(page, summary, skip + page.Count < rows.Count ? skip + page.Count : null, rows.Count);
    }

    private static string Day(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static async Task<(List<JsonObject>, JsonObject)> DevicesAsync(Npgsql.NpgsqlConnection c, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var rows = await NotificationConsumer.ReadAsync(c, null, """
            select platform, app_version, trust_state, count(*)::int,
                   count(*) filter (where last_seen_at >= $1 and last_seen_at < $2)::int, max(last_seen_at),
                   count(*) filter (where trust_state = 'revoked' and wipe_requested_at is not null and wipe_confirmed_at is null)::int,
                   count(*) filter (where risk_flagged_at is not null)::int
            from iam.devices group by platform, app_version, trust_state order by platform, app_version desc, trust_state
            """, r => new JsonObject
            {
                ["platform"] = r.GetString(0), ["appVersion"] = r.GetString(1), ["trustState"] = r.GetString(2), ["devices"] = r.GetInt32(3), ["activeInWindow"] = r.GetInt32(4),
                ["lastSeenAt"] = r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5).UtcDateTime.ToString("O", CultureInfo.InvariantCulture), ["wipeUnconfirmed"] = r.GetInt32(6), ["riskFlagged"] = r.GetInt32(7),
            }, ct, start, end).ConfigureAwait(false);
        var summary = new JsonObject
        {
            ["devices"] = rows.Sum(r => r["devices"]!.GetValue<int>()),
            ["activeInWindow"] = rows.Sum(r => r["activeInWindow"]!.GetValue<int>()),
            ["revoked"] = rows.Where(r => r["trustState"]!.GetValue<string>() == "revoked").Sum(r => r["devices"]!.GetValue<int>()),
            ["wipeUnconfirmed"] = rows.Sum(r => r["wipeUnconfirmed"]!.GetValue<int>()),
        };
        return (rows, summary);
    }

    private static async Task<(List<JsonObject>, JsonObject)> UsageAsync(Npgsql.NpgsqlConnection c, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var rows = await NotificationConsumer.ReadAsync(c, null, """
            select 'function', split_part(command, '.', 1) || '.' || split_part(command, '.', 2), count(distinct user_id)::int, count(distinct device_id)::int, count(*)::int
            from itg.client_actions where received_at >= $1 and received_at < $2 group by 2
            union all
            select 'role', r.code, count(distinct d.user_id)::int, count(distinct d.id)::int, 0
            from iam.devices d join iam.user_roles ur on ur.user_id = d.user_id and ur.valid_from <= $2 and (ur.valid_to is null or ur.valid_to > $1)
                 join iam.roles r on r.id = ur.role_id
            where d.last_seen_at >= $1 and d.last_seen_at < $2 and d.trust_state in ('pending', 'trusted') group by r.code
            order by 1, 3 desc, 2
            """, r => new JsonObject { ["dimension"] = r.GetString(0), ["code"] = r.GetString(1), ["activeUsers"] = r.GetInt32(2), ["activePhones"] = r.GetInt32(3), ["actions"] = r.GetInt32(4) }, ct, start, end).ConfigureAwait(false);
        var totals = (await NotificationConsumer.ReadAsync(c, null, """
            select (select count(distinct user_id)::int from iam.devices where last_seen_at >= $1 and last_seen_at < $2 and trust_state in ('pending', 'trusted')),
                   (select count(*)::int from iam.users where status = 'active' and not is_system)
            """, r => new[] { r.GetInt32(0), r.GetInt32(1) }, ct, start, end).ConfigureAwait(false))[0];
        var summary = new JsonObject
        {
            ["activeUsers"] = totals[0], ["enabledUsers"] = totals[1],
            ["adoptionPercent"] = totals[1] == 0 ? "0.00" : (totals[0] * 100m / totals[1]).ToString("0.00", CultureInfo.InvariantCulture),
        };
        return (rows, summary);
    }

    private static async Task<(List<JsonObject>, JsonObject)> SignInsAsync(Npgsql.NpgsqlConnection c, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var attempts = await NotificationConsumer.ReadAsync(c, null, """
            select date_trunc('day', occurred_at at time zone 'UTC'), outcome, count(*)::int from iam.login_attempts
            where occurred_at >= $1 and occurred_at < $2 group by 1, 2
            """, r => (Day: r.GetDateTime(0), Outcome: r.GetString(1), Count: r.GetInt32(2)), ct, start, end).ConfigureAwait(false);
        var sessions = await NotificationConsumer.ReadAsync(c, null, """
            select date_trunc('day', issued_at at time zone 'UTC'), (device_id is not null), count(*)::int from iam.sessions
            where issued_at >= $1 and issued_at < $2 group by 1, 2
            """, r => (Day: r.GetDateTime(0), Phone: r.GetBoolean(1), Count: r.GetInt32(2)), ct, start, end).ConfigureAwait(false);
        var days = attempts.Select(a => a.Day).Concat(sessions.Select(s => s.Day)).Distinct().Order().ToList();
        int N(string outcome, DateTime d) => attempts.Where(a => a.Day == d && a.Outcome == outcome).Sum(a => a.Count);
        int S(bool phone, DateTime d) => sessions.Where(s => s.Day == d && s.Phone == phone).Sum(s => s.Count);
        var rows = days.Select(d => new JsonObject
        {
            ["day"] = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["success"] = N("success", d), ["badPassword"] = N("bad_password", d), ["locked"] = N("locked", d),
            ["mfaFailed"] = N("mfa_failed", d), ["disabled"] = N("disabled", d), ["phoneSessions"] = S(true, d), ["browserSessions"] = S(false, d),
        }).ToList();
        var summary = new JsonObject
        {
            ["success"] = rows.Sum(r => r["success"]!.GetValue<int>()), ["failures"] = rows.Sum(r => r["badPassword"]!.GetValue<int>() + r["mfaFailed"]!.GetValue<int>() + r["disabled"]!.GetValue<int>()),
            ["locked"] = rows.Sum(r => r["locked"]!.GetValue<int>()), ["phoneSessions"] = rows.Sum(r => r["phoneSessions"]!.GetValue<int>()), ["browserSessions"] = rows.Sum(r => r["browserSessions"]!.GetValue<int>()),
        };
        return (rows, summary);
    }

    private static async Task<(List<JsonObject>, JsonObject)> SyncStatusAsync(Npgsql.NpgsqlConnection c, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var rows = await NotificationConsumer.ReadAsync(c, null, """
            select date_trunc('day', received_at at time zone 'UTC'), count(*)::int,
                   count(*) filter (where outcome = 'accepted')::int, count(*) filter (where outcome = 'rejected')::int, count(*) filter (where outcome = 'in_review')::int,
                   count(*) filter (where outcome = 'duplicate')::int, count(*) filter (where outcome = 'conflict')::int, coalesce(round(avg(abs(clock_skew_seconds)))::int, 0)
            from itg.client_actions where received_at >= $1 and received_at < $2 group by 1 order by 1
            """, r =>
            {
                var received = r.GetInt32(1);
                var good = r.GetInt32(2) + r.GetInt32(5);
                return new JsonObject
                {
                    ["day"] = r.GetDateTime(0).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["received"] = received, ["accepted"] = r.GetInt32(2), ["rejected"] = r.GetInt32(3), ["inReview"] = r.GetInt32(4),
                    ["duplicate"] = r.GetInt32(5), ["conflict"] = r.GetInt32(6), ["successRate"] = received == 0 ? "0.00" : (good * 100m / received).ToString("0.00", CultureInfo.InvariantCulture), ["averageSkewSeconds"] = r.GetInt32(7),
                };
            }, ct, start, end).ConfigureAwait(false);
        var now = (await NotificationConsumer.ReadAsync(c, null, """
            select (select count(*)::int from iam.devices where trust_state in ('pending', 'trusted') and last_seen_at >= $1 and (last_sync_at is null or last_sync_at < $1)),
                   (select count(*)::int from itg.upload_sessions where status = 'open'),
                   (select count(*)::int from ntf.outbound_messages where channel = 'push' and status = 'queued')
            """, r => new[] { r.GetInt32(0), r.GetInt32(1), r.GetInt32(2) }, ct, start).ConfigureAwait(false))[0];
        var received2 = rows.Sum(r => r["received"]!.GetValue<int>());
        var good2 = rows.Sum(r => r["accepted"]!.GetValue<int>() + r["duplicate"]!.GetValue<int>());
        var summary = new JsonObject
        {
            ["received"] = received2, ["conflicts"] = rows.Sum(r => r["conflict"]!.GetValue<int>()), ["rejected"] = rows.Sum(r => r["rejected"]!.GetValue<int>()),
            ["successRate"] = received2 == 0 ? "0.00" : (good2 * 100m / received2).ToString("0.00", CultureInfo.InvariantCulture),
            ["phonesBehind"] = now[0], ["uploadsOpen"] = now[1], ["pushQueued"] = now[2],
        };
        return (rows, summary);
    }

    private static async Task<(List<JsonObject>, JsonObject)> SyncFailuresAsync(Npgsql.NpgsqlConnection c, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var rows = await NotificationConsumer.ReadAsync(c, null, """
            select command, coalesce(error_code, ''), outcome, count(*)::int, count(distinct device_id)::int, count(distinct user_id)::int, min(received_at), max(received_at)
            from itg.client_actions where received_at >= $1 and received_at < $2 and outcome in ('rejected', 'conflict', 'in_review')
            group by command, coalesce(error_code, ''), outcome order by count(*) desc, command, 2
            """, r => new JsonObject
            {
                ["command"] = r.GetString(0), ["errorCode"] = r.GetString(1), ["outcome"] = r.GetString(2), ["events"] = r.GetInt32(3), ["phones"] = r.GetInt32(4), ["people"] = r.GetInt32(5),
                ["firstAt"] = Day(r.GetFieldValue<DateTimeOffset>(6)), ["lastAt"] = Day(r.GetFieldValue<DateTimeOffset>(7)),
                ["oldestAgeDays"] = (int)Math.Max(0, (end - r.GetFieldValue<DateTimeOffset>(6)).TotalDays),
            }, ct, start, end).ConfigureAwait(false);
        var summary = new JsonObject { ["events"] = rows.Sum(r => r["events"]!.GetValue<int>()), ["kinds"] = rows.Count };
        return (rows, summary);
    }

    private static async Task<(List<JsonObject>, JsonObject)> NotificationsAsync(Npgsql.NpgsqlConnection c, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var rows = await NotificationConsumer.ReadAsync(c, null, """
            select channel, coalesce(event_code, ''), count(*) filter (where status = 'queued')::int, count(*) filter (where status = 'sent')::int,
                   count(*) filter (where status = 'failed')::int, count(*) filter (where status = 'dead')::int, count(*)::int
            from ntf.outbound_messages where created_at >= $1 and created_at < $2 group by channel, coalesce(event_code, '') order by channel, 2
            """, r => new JsonObject
            {
                ["channel"] = r.GetString(0), ["eventCode"] = r.GetString(1), ["queued"] = r.GetInt32(2), ["sent"] = r.GetInt32(3), ["failed"] = r.GetInt32(4), ["dead"] = r.GetInt32(5), ["total"] = r.GetInt32(6),
            }, ct, start, end).ConfigureAwait(false);
        var summary = new JsonObject
        {
            ["total"] = rows.Sum(r => r["total"]!.GetValue<int>()), ["sent"] = rows.Sum(r => r["sent"]!.GetValue<int>()), ["failed"] = rows.Sum(r => r["failed"]!.GetValue<int>() + r["dead"]!.GetValue<int>()),
        };
        return (rows, summary);
    }
}
