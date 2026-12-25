using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The isolation material of the work-time trails (slice S1.81b, CR-199 Part B): A's trail rules, a notice, an assignment of another of A's employees made by somebody else, the acceptable use
/// acknowledged and, for the phone's command, a running session of the token user's own employment on their phone. The other customer's calls name A's ids; nothing of A's comes back.
/// </summary>
public sealed partial class HrmProbe
{
    private const string Trails = "/api/hrm/trails";

    private static bool TrailRoute(string pattern) => pattern.StartsWith(Trails, StringComparison.Ordinal);

    private async Task<(string Path, string? Body, List<string> Markers)> TrailSetupAsync(Material a, ApiEndpoint endpoint, CancellationToken ct)
    {
        var by = BaselineSeed.SystemUserId;
        var maker = Guid.CreateVersion7(); // somebody else than the token user, who may then change, end or look
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        Task Exec(string sql, params object?[] values) => Recruitment.CareersSupport.ExecAsync(c, sql, ct, values);
        var company = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select company_id from hrm.employments where id = $1", ct, a.Punching);
        var other = await Recruitment.CareersSupport.ScalarAsync<Guid>(c,
            "select id from hrm.employments where company_id = $1 and id <> $2 and status in ('active', 'on_notice') order by employee_no limit 1", ct, company, a.Punching);
        var markers = new List<string> { other.ToString() };
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var version = await Recruitment.CareersSupport.ScalarAsync<int>(c, "select coalesce(max(version_no), 0) + 1 from hrm.trail_policies where company_id = $1", ct, company);
        await Exec("""
            insert into hrm.trail_policies (id, company_id, version_no, sample_interval_minutes, min_movement_m, accuracy_ceiling_m, max_points_per_day, max_minutes_per_day, grace_minutes, retention_days,
                display_delay_minutes, pause_allowed, viewers, notice_after, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 5, 0, 100, 60, 600, 30, 30, 15, false, '[{"role": "line_manager", "reach": "direct", "periods": true, "route": true, "times": true}]', now() - interval '1 hour', now(), $4, now(), $4)
            """, Guid.CreateVersion7(), company, version, by);

        async Task<int> NoticeAsync(string status)
        {
            var next = await Recruitment.CareersSupport.ScalarAsync<int>(c, "select coalesce(max(version_no), 0) + 1 from hrm.trail_notices where company_id = $1", ct, company);
            if (status == "published")
            {
                await Exec("update hrm.trail_notices set status = 'superseded' where company_id = $1 and status = 'published'", company);
            }

            var id = Guid.CreateVersion7();
            await Exec("""
                insert into hrm.trail_notices (id, company_id, version_no, language, title, body, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, 'en', 'Probe trail notice', 'What is recorded.', 'draft', now(), $4, now(), $4)
                """, id, company, next, by);
            if (status == "published")
            {
                await Exec("""update hrm.trail_notices set status = 'published', published_at = now() - interval '40 minutes', published_by = $2, who_sees = '{"en": "Probe", "ur": "Probe"}' where id = $1""", id, by); // a notice starts as a draft, also here
            }

            markers.Add("Probe trail notice");
            return next;
        }

        async Task<Guid> AssignmentAsync(Guid employment)
        {
            var id = Guid.CreateVersion7();
            await Exec("""
                insert into hrm.trail_assignments (id, company_id, series_id, version_no, target_kind, include_sub_units, people_count, reason, valid_from, valid_to, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $1, 1, 'employees', false, 1, 'Probe reason', $3, $4, now(), $5, now(), $5)
                """, id, company, today.AddDays(-1), today.AddDays(30), maker);
            await Exec("insert into hrm.trail_assignment_members (id, company_id, assignment_id, employment_id, created_at, created_by) values ($1, $2, $3, $4, now(), $5)", Guid.CreateVersion7(), company, id, employment, maker);
            markers.Add(id.ToString());
            return id;
        }

        string Write(long? rowVersion) => Json(new
        {
            companyId = company, targetKind = "employees", employmentIds = new[] { other }, validFrom = today.AddDays(20), validTo = today.AddDays(40), reason = "Probe reason", rowVersion,
        });

        switch (endpoint.Method + " " + endpoint.Pattern)
        {
            case "GET " + Trails + "/my":
                await NoticeAsync("published");
                return (Trails + "/my", null, markers);
            case "POST " + Trails + "/my/decision":
                return (Trails + "/my/decision", Json(new { companyId = company, versionNo = await NoticeAsync("published"), language = "en", decision = "accepted" }), markers);
            case "GET " + Trails + "/my/day":
                return (Trails + "/my/day", null, markers);
            case "POST " + Trails + "/points":
            {
                var notice = await NoticeAsync("published");
                await Exec("""
                    insert into hrm.trail_acknowledgements (id, company_id, employment_id, notice_id, version_no, language, decision, decided_at, created_at, created_by)
                    select $1, company_id, $2, id, version_no, 'en', 'accepted', now() - interval '30 minutes', now(), $3 from hrm.trail_notices where company_id = $4 and version_no = $5
                    """, Guid.CreateVersion7(), a.Punching, by, company, notice);
                foreach (var (key, value) in new[] { ("hrm.trail.legal_review_by", "\"TEST Counsel\""), ("hrm.trail.legal_review_on", "\"2026-12-01\""), ("hrm.trail.enabled", "true") })
                {
                    await Exec("""
                        insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), $1, 'company', $2, $3::jsonb, now(), $4, now(), $4)
                        on conflict (setting_key, layer, scope_id) do update set value = excluded.value
                        """, key, company, value, by);
                }

                await Exec("update hrm.trail_sessions set closed_at = now(), close_reason = 'device_ended', must_close_at = must_close_at where employment_id = $1 and closed_at is null", a.Punching);
                var session = Guid.CreateVersion7();
                await Exec("""
                    insert into hrm.trail_sessions (id, company_id, employment_id, device_id, assignment_id, policy_id, notice_version, session_date, check_in_event_id, opened_at, must_close_at, must_close_reason, forgotten,
                        points_count, refused_count, created_at, created_by, updated_at, updated_by)
                    select $1, $2, $3, (select id from iam.devices where user_id = $4 order by registered_at desc, id desc limit 1), $5, (select id from hrm.trail_policies where company_id = $2 and version_no = $6), $7,
                        (now() at time zone 'Asia/Karachi')::date, gen_random_uuid(), now() - interval '20 minutes', now() + interval '2 hours', 'shift_end', false, 0, 0, now(), $4, now(), $4
                    """, session, company, a.Punching, by, await AssignmentAsync(a.Punching), version, notice);
                markers.Add(session.ToString());
                return (Trails + "/points", Json(new { companyId = company, sessionId = session, points = new[] { new { at = DateTimeOffset.UtcNow.AddMinutes(-5), latitude = 24.1m, longitude = 67.1m, accuracyM = 5m } } }), markers);
            }

            case "GET " + Trails + "/policy":
                return ($"{Trails}/policy?companyId={company}", null, markers);
            case "POST " + Trails + "/policy":
                return (Trails + "/policy", Json(new
                {
                    companyId = company, sampleIntervalMinutes = 10, minMovementM = 20, accuracyCeilingM = 50, maxPointsPerDay = 60, maxMinutesPerDay = 600, graceMinutes = 10, retentionDays = 30, pauseAllowed = false,
                    basedOn = version,
                }), markers);
            case "GET " + Trails + "/notices":
                await NoticeAsync("published");
                return ($"{Trails}/notices?companyId={company}", null, markers);
            case "POST " + Trails + "/notices":
                return (Trails + "/notices", Json(new { companyId = company, texts = new[] { new { language = "en", title = "Probe trail notice", body = "What is recorded." } } }), markers);
            case "POST " + Trails + "/notices/publish":
                await Exec("delete from hrm.trail_notices where company_id = $1 and status = 'draft'", company);
                await NoticeAsync("draft");
                return (Trails + "/notices/publish", Json(new { companyId = company }), markers);
            case "GET " + Trails + "/assignments":
                await AssignmentAsync(other);
                return ($"{Trails}/assignments?companyId={company}", null, markers);
            case "POST " + Trails + "/assignments":
            case "POST " + Trails + "/assignments/preview":
                return (endpoint.Pattern, Write(null), markers);
            case "POST " + Trails + "/assignments/{id:guid}/change":
                return ($"{Trails}/assignments/{await AssignmentAsync(other)}/change", Write(1), markers);
            case "POST " + Trails + "/assignments/{id:guid}/end":
                return ($"{Trails}/assignments/{await AssignmentAsync(other)}/end", Json(new { rowVersion = 1 }), markers);
            case "GET " + Trails + "/people":
                await AssignmentAsync(other);
                return ($"{Trails}/people?companyId={company}", null, markers);
            case "GET " + Trails + "/team":
                await Exec("update hrm.employment_assignments set manager_employment_id = $1 where employment_id = $2 and valid_to is null", a.Punching, other);
                return ($"{Trails}/team?employmentId={other}", null, markers);
            case "GET " + Trails + "/person":
                foreach (var code in new[] { fx.CodeA, fx.CodeB }) // the other customer's viewer has accepted too: only the person is missing there
                {
                    await using var db = await fx.OpenAdminAsync(code, ct);
                    await Recruitment.CareersSupport.ExecAsync(db, """
                        insert into hrm.trail_use_acknowledgements (id, user_id, text_version, language, acknowledged_at, created_at, created_by) values ($1, $2, 1, 'en', now(), now(), $2) on conflict (user_id, text_version) do nothing
                        """, ct, Guid.CreateVersion7(), by);
                }

                return ($"{Trails}/person?employmentId={other}&date={today:yyyy-MM-dd}&purpose=Probe", null, markers);
            case "GET " + Trails + "/use":
                return (Trails + "/use", null, markers);
            case "POST " + Trails + "/use/acknowledge":
                return (Trails + "/use/acknowledge", Json(new { version = 1, language = "en" }), markers);
            default:
                throw new InvalidOperationException($"no trail material for {endpoint}");
        }
    }
}
