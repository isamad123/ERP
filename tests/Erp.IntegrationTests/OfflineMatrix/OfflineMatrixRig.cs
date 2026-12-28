#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Trails;
using Erp.Kernel.Contracts.Attendance;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.OfflineMatrix;

/// <summary>
/// The company of the offline matrix (slice S1.76a): the S1.64b location rig (a site, location switched on in mode C, a published notice, a manager who decides), and for each queued kind an employee
/// of its own in a pay group of its own, so a locked period or a removed permission of one row never touches another. It makes the records the phone's actions are about, counts what
/// each action left on the server, and does what a phone cannot: revoke it, take a permission away, lock the period, let an upload expire.
/// </summary>
internal sealed class OfflineMatrixRig
{
    public const int ChunkBytes = 65536;
    private const string TrailKind = "hrm.trail.points";

    private readonly TenancyFixture _fx;
    private readonly AccessHarness _h;
    private readonly LocationRig _geo;
    private readonly Dictionary<string, Row> _rows = [];
    private string _plainType = string.Empty;
    private string _checkpointType = string.Empty;
    private string _category = string.Empty;
    private string _serviceKind = string.Empty;
    private string? _claims;
    private Guid _trailAssignment;

    private OfflineMatrixRig(TenancyFixture fx, AccessHarness h, LocationRig geo) => (_fx, _h, _geo) = (fx, h, geo);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<OfflineMatrixRig> CreateAsync(TenancyFixture fx, AccessHarness h)
    {
        await LocationRig.LicenseAsync(fx, h.Code);
        var geo = await LocationRig.CreateAsync(h, LocationRig.Policy("C", reason: false));
        var rig = new OfflineMatrixRig(fx, h, geo);
        foreach (var (key, value) in new[] { ("itg.upload.chunk_bytes", ChunkBytes), ("itg.mobile.rate_per_minute.user", 100_000), ("itg.mobile.rate_per_minute.device", 100_000) })
        {
            var set = await h.PutAsync(geo.Admin, "/api/cfg/settings/" + key, new { layer = "tenant", value, reason = "offline matrix" }, Ct);
            Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        }

        rig._plainType = await rig.TypeAsync([]);
        rig._checkpointType = await rig.TypeAsync([new { title = "Open the door", required = false, evidenceKinds = Array.Empty<string>() }]);
        var queue = await rig.MadeAsync("/api/hrm/helpdesk/queues", new { companyId = geo.Org.Company, code = "q" + Guid.NewGuid().ToString("N")[..8], name = new { en = "HR", ur = "ایچ آر" } });
        Assert.Equal(HttpStatusCode.Created, (await h.PostAsync(geo.Org.Hr, $"/api/hrm/helpdesk/queues/{queue}/members/{geo.ManagerUser}", new { }, Ct)).Status);
        rig._category = await rig.MadeAsync("/api/hrm/helpdesk/categories", new
        {
            companyId = geo.Org.Company, code = "c" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Payslip", ur = "پے سلپ" }, queueId = queue, responseHours = 8, resolutionHours = 40, hoursBasis = "calendar",
            routing = Array.Empty<object>(),
        });
        var kinds = await h.GetAsync(geo.User, "/api/hrm/me/service-kinds", Ct);
        rig._serviceKind = kinds.Json.GetProperty("items").EnumerateArray().First(k => !k.GetProperty("isLetter").GetBoolean()).GetProperty("code").GetString()!;

        // A punch made hours ago is judged by the notice in force then (review S1.64b M2): four days pass, so every capture of the matrix comes after the notice was published and accepted.
        await rig.RowAsync("hrm.attendance.mobile_punch");
        await rig.TrailsAsync();
        h.Clock.Advance(TimeSpan.FromDays(4));
        return rig;
    }

    /// <summary>
    /// The company records work-time trails (S1.81e, CR-199): rules, notice, legal review, the switch, and the row's employee assigned from the next working day on, who said yes. The four days
    /// that pass afterwards put every session of the matrix inside the assignment.
    /// </summary>
    private async Task TrailsAsync()
    {
        var row = await RowAsync(TrailKind);
        var trails = await TrailRig.OnAsync(_h, _geo);
        var rules = TrailRig.Rules(_geo.Org.Company);
        rules["maxPointsPerDay"] = 1000; // the row sends more points in one day than a person would
        await trails.RulesAsync(rules);
        await trails.NoticeAsync();
        await trails.LegalReviewAsync();
        await trails.SwitchOnAsync();
        _trailAssignment = (await trails.AssignAsync(trails.Named(await trails.EarliestAsync(), null, row.Employment))).GetProperty("id").GetGuid();
        await trails.DecideAsync("accepted", row.User);
    }

    /// <summary>A session of the row's phone as a check-in ten hours ago and a check-out now leave it.</summary>
    private Task TrailSessionAsync(Row row, JsonObject subject) => _h.ExecAsync("""
        insert into hrm.trail_sessions (id, company_id, employment_id, device_id, assignment_id, policy_id, notice_version, session_date, check_in_event_id, opened_at, must_close_at, must_close_reason,
            closed_at, close_reason, forgotten, points_count, refused_count, created_at, created_by, updated_at, updated_by)
        select $1::uuid, $2, $3, $4, $5, p.id, 1, $6, gen_random_uuid(), $7, $8, 'shift_end', $9, 'check_out', false, 0, 0, $9, $10, $9, $10
        from hrm.trail_policies p where p.company_id = $2 order by p.version_no desc limit 1
        """, Ct, Guid.Parse((string)subject["id"]!), _geo.Org.Company, row.Employment, row.Device, _trailAssignment, _geo.Org.Today, _h.Clock.UtcNow.AddHours(-10), _h.Clock.UtcNow.AddHours(1),
        _h.Clock.UtcNow, row.User);

    /// <summary>One read of each part a phone uses, so a host that takes over in the middle of a row is ready.</summary>
    public async Task WarmAsync(int port)
    {
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        foreach (var path in new[] { "/api/hrm/my/tasks", "/api/hrm/me/service-kinds" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Host = TenancyFixture.HostOf(_h.Code);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _h.Token(_geo.User));
            using var response = await client.SendAsync(request, CancellationToken.None);
            Assert.True(response.IsSuccessStatusCode, path + ": " + response.StatusCode);
        }
    }

    /// <summary>Answers one question of the runner (<c>@@ASK</c>); restarting the host is the test's own.</summary>
    public async Task<JsonObject> AnswerAsync(JsonObject ask)
    {
        var kind = (string?)ask["kind"] ?? string.Empty; // the question
        var row = ask["of"] is { } of ? await RowAsync((string)of!) : null;
        switch (kind)
        {
            case "phone":
                return await PhoneAsync(row!, (bool?)ask["accessExpired"] == true);
            case "sign_in_again":
                return await SessionAsync(row!, accessExpired: false);
            case "subjects":
                return new JsonObject { ["items"] = new JsonArray([.. await SubjectsAsync((string)ask["of"]!, row!, (int)ask["count"]!)]) };
            case "effects":
                return await EffectsAsync((string)ask["of"]!, row!, ask["subject"]!.AsObject(), (string)ask["key"]!);
            case "revoke":
            {
                var revoked = await _h.PostAsync(_geo.Admin, $"/api/iam/devices/{row!.Device}/revoke", new { reason = "lost" }, Ct);
                Assert.True(revoked.Status == HttpStatusCode.NoContent, revoked.Body);
                return [];
            }

            case "permission":
            {
                var ended = (int?)ask["endedDaysAgo"];
                await _h.ExecAsync("update iam.user_roles set valid_to = $2 where user_id = $1", Ct, row!.User, ended is { } d ? _h.Today.AddDays(-d) : null);
                return [];
            }

            case "trust":
            {
                var decided = await _h.PostAsync(_geo.Admin, $"/api/iam/devices/{row!.Device}/{(string)ask["action"]!}", new { reason = "offline matrix" }, Ct);
                Assert.True(decided.Status == HttpStatusCode.NoContent, decided.Body);
                return [];
            }

            case "app_licence":
                if ((bool)ask["on"]!)
                {
                    await _fx.RestoreClaimsAsync(_h.Code, _claims!, Ct);
                }
                else
                {
                    _claims = await _fx.SetClaimAsync(_h.Code, "addons", new JsonArray(), Ct);
                }

                return [];
            case "min_version":
            {
                var set = await _h.PutAsync(_geo.Admin, "/api/cfg/settings/itg.mobile.min_version.android", new { layer = "tenant", value = (string)ask["version"]!, reason = "offline matrix" }, Ct);
                Assert.True(set.Status == HttpStatusCode.OK, set.Body);
                return [];
            }

            case "customer":
                await CustomerAsync((string)ask["state"]!);
                return [];
            case "expire_uploads":
                await _h.ExecAsync("update itg.upload_sessions set expires_at = $2 where user_id = $1 and status = 'open'", Ct, row!.User, _h.Clock.UtcNow.AddMinutes(-1));
                return [];
            case "advance":
                _h.Clock.Advance(TimeSpan.FromSeconds((int)ask["seconds"]!));
                return [];
            case "lock_period":
                await LockAsync(row!);
                return [];
            default:
                throw new InvalidOperationException("The offline matrix asked for something unknown: " + kind);
        }
    }

    /// <summary>The vendor shuts the whole customer, or opens it again (S1.09b; R-1970): suspended, or a licence that ran out long enough ago to be read-only or locked.</summary>
    private async Task CustomerAsync(string state)
    {
        var lifecycle = new TenantLifecycle(_fx.Options, _fx.Clock);
        switch (state)
        {
            case "suspended":
                await lifecycle.SuspendAsync(_fx.Admin, _h.Code, "Offline matrix", Ct);
                break;
            case "read_only":
                await _fx.SetDaysAfterEndAsync(_h.Code, 20, Ct);
                break;
            case "locked":
                await _fx.SetDaysAfterEndAsync(_h.Code, 60, Ct);
                break;
            default:
                await _fx.SetDaysAfterEndAsync(_h.Code, null, Ct);
                if (await SuspendedAsync())
                {
                    await lifecycle.ResumeAsync(_fx.Admin, _h.Code, "Offline matrix", Ct);
                }

                break;
        }
    }

    private async Task<bool> SuspendedAsync()
    {
        await using var cp = await _fx.OpenControlPlaneAsync(Ct);
        return await TenancyFixture.CountAsync(cp, "select count(*) from cp.tenants where code = $1 and status = 'suspended'", Ct, _h.Code) > 0;
    }

    private async Task<Row> RowAsync(string kind)
    {
        if (_rows.TryGetValue(kind, out var row))
        {
            return row;
        }

        var org = _geo.Org;
        var code = "PG" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var group = await MadeAsync("/api/hrm/pay-groups", new { companyId = org.Company, code, nameI18n = new { en = "Group " + code, ur = "گروپ " + code }, frequency = "monthly", taxYearStartMonth = 1, cutOffDay = 25, paymentDay = 28 });
        foreach (var taxYear in new[] { org.Today.AddDays(-60).Year, org.Today.AddDays(10).Year }.Distinct()) // work dates count back up to a day per fault, also over a new year
        {
            var generated = await _h.PostAsync(org.Hr, $"/api/hrm/pay-groups/{group}/periods/generate", new { taxYear }, Ct);
            Assert.True(generated.Status == HttpStatusCode.Created, generated.Body);
        }

        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var employment = Guid.Parse(await MadeAsync(ReportOrg.Employments, new
        {
            personId = person, companyId = org.Company, employeeType = "permanent", joiningDate = ReportOrg.Iso(org.Today.AddDays(-200)),
            assignment = new { orgUnitId = org.Place.OrgUnit, branchId = org.Place.Branch, title = "Officer", payGroupId = group, managerEmploymentId = _geo.ManagerEmployment },
        }));
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleIdAsync("employee", Ct), null, _h.Today.AddDays(-30), null, Ct);
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, user, employment);
        var notice = await _h.PostAsync(user, LocationRig.Root + "/location-notice/acknowledge", new { versionNo = 1, language = "en" }, Ct);
        Assert.True(notice.Status == HttpStatusCode.Created, notice.Body);
        return _rows[kind] = new Row(user, employment, Guid.Parse(group));
    }

    private async Task<JsonObject> PhoneAsync(Row row, bool accessExpired)
    {
        // The server's clock is at least the real one, so what the server issues now (a renewed token) is valid now.
        if (DateTimeOffset.UtcNow - _h.Clock.UtcNow is { Ticks: > 0 } behind)
        {
            _h.Clock.Advance(behind);
        }

        row.Device = Guid.CreateVersion7();
        var install = "matrix-" + Guid.NewGuid().ToString("N");
        await _h.ExecAsync("""
            insert into iam.devices (id, user_id, install_id_hash, platform, app_version, label, trust_state, risk_signals, registered_at, last_seen_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'android', '1.4.0', 'Matrix phone', 'trusted', '{}'::jsonb, $4, $4, $4, $2, $4, $2)
            """, Ct, row.Device, row.User, OpaqueTokens.Hash(install), _h.Clock.UtcNow);
        var phone = await SessionAsync(row, accessExpired);
        phone["installId"] = install;
        phone["chunkBytes"] = ChunkBytes;
        phone["now"] = _h.Clock.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        return phone;
    }

    /// <summary>A device-bound session as a sign-in leaves it, with a refresh token the server takes.</summary>
    private async Task<JsonObject> SessionAsync(Row row, bool accessExpired)
    {
        var session = Guid.CreateVersion7();
        var refresh = SessionTokens.New(session);
        await _h.ExecAsync("""
            insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, device_id, created_at, created_by)
            values ($1, $2, $3, $3, $4, $5, $6, $3, $2)
            """, Ct, session, row.User, _h.Clock.UtcNow, _h.Clock.UtcNow.AddDays(30), OpaqueTokens.Hash(refresh), row.Device);
        return new JsonObject
        {
            ["accessToken"] = _fx.SessionToken(_h.Code, row.User, session, row.Device, accessExpired ? TimeSpan.FromHours(-1) : null),
            ["refreshToken"] = refresh,
            ["sessionId"] = session.ToString(),
        };
    }

    private async Task<List<JsonNode?>> SubjectsAsync(string kind, Row row, int count)
    {
        List<JsonNode?> made = [];
        row.FirstDay ??= _geo.Org.Today;
        for (var i = 0; i < count; i++)
        {
            row.Made++;
            var subject = new JsonObject { ["id"] = Guid.CreateVersion7().ToString(), ["companyId"] = _geo.Org.Company.ToString(), ["capturedAgoMinutes"] = 0 };
            switch (kind)
            {
                case "hrm.attendance.mobile_punch":
                    subject["capturedAgoMinutes"] = row.Made * 5;
                    subject["latitude"] = LocationRig.Centre.Lat;
                    subject["longitude"] = LocationRig.Centre.Lon;
                    break;
                case "hrm.attendance.regularization":
                    subject["workDate"] = ReportOrg.Iso(row.FirstDay.Value.AddDays(-row.Made));
                    break;
                case "hrm.service.request":
                    subject["serviceKind"] = _serviceKind;
                    break;
                case "hrm.helpdesk.ticket":
                    subject["category"] = _category;
                    break;
                case TrailKind:
                    subject["latitude"] = LocationRig.Centre.Lat;
                    subject["longitude"] = LocationRig.Centre.Lon;
                    await TrailSessionAsync(row, subject);
                    break;
                default:
                    await TaskAsync(kind, row, subject);
                    break;
            }

            made.Add(subject);
        }

        return made;
    }

    /// <summary>A task assigned to the row's employee, in the status its kind of action starts from.</summary>
    private async Task TaskAsync(string kind, Row row, JsonObject subject)
    {
        var task = await MadeAsync("/api/hrm/tasks", new
        {
            companyId = _geo.Org.Company, typeCode = kind == "hrm.task.checkpoint" ? _checkpointType : _plainType, title = "Read the meter", dueAt = _h.Clock.UtcNow.AddDays(2),
        }, _geo.ManagerUser);
        subject["id"] = task;
        subject["blocker"] = "site_closed";
        await ActAsync(_geo.ManagerUser, task, "assign", new { assignees = new[] { new { kind = "employee", id = row.Employment } } });
        if (kind is "hrm.task.acknowledge" or "hrm.task.cannot_perform")
        {
            return;
        }

        await ActAsync(row.User, task, "acknowledge", new { });
        if (kind == "hrm.task.start")
        {
            return;
        }

        await ActAsync(row.User, task, "start", new { });
        if (kind == "hrm.task.checkpoint")
        {
            subject["checkpointId"] = (await _h.ScalarAsync<Guid>("select id from hrm.task_checkpoints where task_id = $1", Ct, Guid.Parse(task))).ToString();
        }
        else if (kind == "hrm.task.rework")
        {
            await ActAsync(row.User, task, "submit", new { summary = "Done" });
            var review = await _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join hrm.tasks k on k.workflow_instance_id = t.instance_id where k.id = $1 and t.status = 'pending'", Ct, Guid.Parse(task));
            var returned = await _h.PostAsync(_geo.ManagerUser, $"/api/wf/tasks/{review}/return", new { comment = "The wrong meter" }, Ct);
            Assert.True(returned.Status == HttpStatusCode.OK, returned.Body);
        }
    }

    private async Task ActAsync(Guid user, string task, string action, object body)
    {
        var done = await _h.PostAsync(user, $"/api/hrm/tasks/{task}/{action}", body, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, $"{action}: {done.Body}");
    }

    /// <summary>
    /// What the action left behind, counted in the tables: the rows it makes on its record, the files and upload sessions of the record, and the receipts of its key. Punches and corrections are
    /// counted by their time and date, requests by the words only this action carries.
    /// </summary>
    private async Task<JsonObject> EffectsAsync(string kind, Row row, JsonObject subject, string key)
    {
        var id = (string)subject["id"]!;
        Task<long> Count(string sql, params object?[] values) => _h.ScalarAsync<long>(sql, Ct, values);
        var count = kind switch
        {
            // this punch, and every event of the person that no accepted action explains
            "hrm.attendance.mobile_punch" => await Count("select count(*) from hrm.attendance_events where employment_id = $1 and idempotency_key like '%' || $2", row.Employment, key)
                + await Count("select count(*) from hrm.attendance_events where employment_id = $1", row.Employment)
                - await Count("select count(*) from itg.client_actions where user_id = $1 and command = 'hrm.attendance.mobile_punch' and response_status < 300", row.User),
            "hrm.attendance.regularization" => await Count("select count(*) from hrm.regularization_requests where employment_id = $1 and work_date = $2::date", row.Employment, (string)subject["workDate"]!),
            "hrm.service.request" => await Count("select count(*) from hrm.service_requests where employment_id = $1 and details::text like '%' || $2 || '%'", row.Employment, id),
            "hrm.helpdesk.ticket" => await Count("select count(*) from hrm.helpdesk_tickets where requester_employment_id = $1 and subject like '%' || $2 || '%'", row.Employment, id),
            TrailKind => await Count("select count(*) from hrm.trail_points where session_id = $1::uuid", id),
            "hrm.task.acknowledge" => await ActivityAsync(id, "to_status = 'acknowledged'"),
            "hrm.task.start" => await ActivityAsync(id, "from_status = 'acknowledged' and to_status = 'in_progress'"),
            "hrm.task.checkpoint" => await ActivityAsync(id, "kind = 'checkpoint'"),
            "hrm.task.submit" => await ActivityAsync(id, "to_status = 'submitted'"),
            "hrm.task.cannot_perform" => await ActivityAsync(id, "kind = 'cannot_perform'"),
            "hrm.task.rework" => await ActivityAsync(id, "from_status = 'returned' and to_status = 'in_progress'"),
            _ => await ActivityAsync(id, "kind = 'progress'"),
        };
        return new JsonObject
        {
            ["count"] = count,
            ["files"] = await Count("select count(*) from doc.files where owner_type = 'hrm.tasks' and owner_id = $1::uuid", id),
            ["uploads"] = await Count("select count(*) from itg.upload_sessions where owner_type = 'hrm.tasks' and owner_ref = $1::uuid", id),
            ["receipts"] = await Count("select count(*) from itg.client_actions where device_id = $1 and idempotency_key = $2", row.Device, key),
        };
    }

    private Task<long> ActivityAsync(string task, string which) => _h.ScalarAsync<long>("select count(*) from hrm.task_activity where task_id = $1::uuid and " + which, Ct, task);

    /// <summary>HR locks the row's current pay period, as payroll does when it calculates (S1.31, FR-XM-26). It never opens again: the last fault of the row.</summary>
    private async Task LockAsync(Row row)
    {
        var today = _geo.Org.Today;
        var from = (row.FirstDay ?? today).AddDays(-row.Made);
        foreach (var period in await _h.ScalarAsync<Guid[]>("select array_agg(id) from hrm.pay_periods where pay_group_id = $1 and end_date >= $2 and start_date <= $3", Ct, row.PayGroup, from, today))
        {
            var locked = await _geo.InCustomerScopeAsync(sp => sp.GetRequiredService<IAttendancePeriodLock>().LockAsync(new PeriodLockRequest(period, null, true, _geo.Org.Hr, "Offline matrix"), null, Ct), _fx);
            Assert.Equal(PeriodLockOutcome.Locked, locked.Outcome);
        }
    }

    private async Task<string> TypeAsync(object[] checkpoints)
    {
        var code = "m" + Guid.NewGuid().ToString("N")[..10];
        await MadeAsync("/api/hrm/task-types", new
        {
            companyId = _geo.Org.Company, code, name = new { en = "Site visit " + code, ur = "سائٹ کا دورہ " + code }, locationPolicy = new { }, evidenceRules = new { }, checkpoints, checkpointsOrdered = false,
            completionMode = "each", reviewerRule = "line_manager", fieldDuty = false,
        });
        return code;
    }

    private async Task<string> MadeAsync(string path, object body, Guid? user = null)
    {
        var made = await _h.PostAsync(user ?? _geo.Org.Hr, path, body, Ct);
        Assert.True(made.Status is HttpStatusCode.Created or HttpStatusCode.OK, path + ": " + made.Body);
        return made.Json.TryGetProperty("id", out var id) ? id.GetString()! : string.Empty;
    }

    private sealed class Row(Guid user, Guid employment, Guid payGroup)
    {
        public Guid User { get; } = user;

        public Guid Employment { get; } = employment;

        public Guid PayGroup { get; } = payGroup;

        public Guid Device { get; set; }

        /// <summary>Records made for this row so far.</summary>
        public int Made { get; set; }

        /// <summary>The day the row began: work dates count back from it, so a midnight the clock passes in the middle of the row never gives the same date twice.</summary>
        public DateOnly? FirstDay { get; set; }
    }
}
