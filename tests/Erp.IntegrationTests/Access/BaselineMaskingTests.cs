using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.CodeGen;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Performance;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Access;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// R-534 part (1), product owner's ruling of 2026-12-08 (slice <c>docs/slices/R-534-masking-defaults.md</c>, R-610 to R-612): the baseline roles without a need for them
/// (line manager, payroll approver, finance approver, auditor) mask <c>class:personal</c> and hide <c>class:restricted</c> fields through their own field rules; the engine
/// default stays open, so a customer's own roles are unchanged. Values masking would give away (dates of birth, religion, gender, ratings, scores) are hidden instead (R-610).
/// The line manager keeps what the work needs: the team's contacts (the only store of a work e-mail and phone), the team's review ratings and scores, the answers and score of
/// their own assessments and the reviewers they assign. Through the real API, the real access engine and a real PostgreSQL.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class BaselineMaskingTests(TenancyFixture fx) : IAsyncLifetime
{
    /// <summary>The four roles of R-534 and (S1.69c, slice item 18) the executive, which reads no record at all: every classed field of every resource is hidden for it.</summary>
    private static readonly string[] Roles = ["line_manager", "payroll_approver", "finance_approver", "auditor", "executive"];

    /// <summary>
    /// The people's names the four roles read (R-534 review H2, R-607; product owner's ruling of 2026-12-08): the line manager reads the names of the people in its scope,
    /// the approvers and the auditor the names of the people whose records their work shows; all read only. The father's or spouse's name stays hidden (no role needs it).
    /// </summary>
    private static readonly Dictionary<(string, string), string> Names = new()
    {
        [("hrm.persons", "first_name")] = "read_only",
        [("hrm.persons", "middle_name")] = "read_only",
        [("hrm.persons", "last_name")] = "read_only",
        [("hrm.persons", "name_local")] = "read_only",
    };

    /// <summary>The fields each role keeps open (resource, column) and their level: everything else personal is masked and restricted hidden.</summary>
    private static readonly Dictionary<string, Dictionary<(string, string), string>> Kept = new(StringComparer.Ordinal)
    {
        ["payroll_approver"] = new(Names)
        {
            [("hrm.parallel_runs", "file_id")] = "read_only", // S1.84a (R-2280): they sign the comparison off
        },
        ["finance_approver"] = new(Names),
        ["auditor"] = new(Names),
        ["executive"] = [], // S1.69c: aggregates only (R-1390); no name, no contact, no salary
        ["line_manager"] = new(Names)
        {
            [("hrm.person_contacts", "value")] = "read_only",
            [("hrm.review_participants", "final_rating")] = "read_only",
            [("hrm.review_participants", "final_score")] = "read_only",
            [("hrm.form_responses", "answers")] = "read_only",
            [("hrm.form_responses", "score")] = "read_only",
            [("hrm.review_assignments", "reviewer_employment_id")] = "read_only",
            [("hrm.increment_proposals", "rating")] = "read_only", // S1.84a (R-2281): the rating of the review they wrote, on the raise they recommend
            [("hrm.leave_requests", "file_ids")] = "read_only", // S1.84a (R-2280): the files the manager opens for the team
            [("hrm.regularization_requests", "file_ids")] = "read_only",
            [("hrm.duty_requests", "file_ids")] = "read_only",
            [("hrm.learning_records", "certificate_file_id")] = "read_only",
        },
    };

    /// <summary>Personal values whose last four characters would give them away: hidden, not masked (R-610).</summary>
    private static readonly HashSet<(string, string)> ShortValues =
    [
        ("hrm.persons", "date_of_birth"), ("hrm.persons", "religion"), ("hrm.person_relations", "date_of_birth"), ("hrm.person_relations", "gender"),
        ("hrm.review_participants", "final_rating"), ("hrm.review_participants", "final_score"), ("hrm.form_responses", "score"),
        ("hrm.increment_proposals", "rating"), ("hrm.attendance_exceptions", "distance_m"), ("wf.workflow_instances", "context"), ("wf.workflow_history", "details"), ("iam.maker_checker_requests", "payload"), // S1.84a (R-2281)
        // Which files a record has: half an id says there is one, so it is hidden, not masked (S1.84a, review M2).
        ("hrm.leave_requests", "file_ids"), ("hrm.attendance_exceptions", "file_ids"), ("hrm.regularization_requests", "file_ids"), ("hrm.duty_requests", "file_ids"), ("hrm.tax_elections", "file_ids"),
        ("hrm.previous_employer_income", "file_id"), ("hrm.statutory_returns", "file_id"), ("hrm.learning_records", "certificate_file_id"), ("hrm.id_cards", "file_id"), ("hrm.parallel_runs", "file_id"),
    ];

    /// <summary>Resources whose whole <c>class:personal</c> the four roles hide (a resource rule), so a personal column of theirs no role keeps is hidden, not masked.</summary>
    private static readonly HashSet<string> PersonalHidden = ["hrm.persons"];

    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Every personal and restricted column a generated read serves, from the classification inventory the architecture test keeps in step with the design.</summary>
    private static List<(string Table, string Column, string Class)> ClassedColumns()
    {
        var file = Path.Combine(RepositoryRoot.Find(AppContext.BaseDirectory), "docs", "security", "data-classification.md");
        var found = new List<(string, string, string)>();
        foreach (var line in File.ReadLines(file).Where(l => l.StartsWith("| `", StringComparison.Ordinal)))
        {
            var cells = line.Split('|').Select(c => c.Trim()).ToArray();
            var cls = cells[2];
            if (cls is not ("personal" or "restricted") || !cells[6].StartsWith("generated", StringComparison.Ordinal)) // "generated, names rule" since R-533
            {
                continue;
            }

            var name = cells[1].Trim('`');
            var dot = name.LastIndexOf('.');
            found.Add((name[..dot], name[(dot + 1)..], cls));
        }

        Assert.True(found.Count >= 15, $"{found.Count} classed columns read from the inventory");
        return found;
    }

    private static string Expected(string role, string table, string column, string cls) =>
        Kept.TryGetValue(role, out var kept) && kept.TryGetValue((table, column), out var level) ? level
        : cls == "restricted" || ShortValues.Contains((table, column)) || PersonalHidden.Contains(table) ? "hidden"
        : "masked";

    [Fact]
    public async Task R534_each_of_the_four_roles_masks_personal_and_hides_restricted_fields_except_what_the_role_needs()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var columns = ClassedColumns();
        var checkedCount = 0;
        var wrong = new List<string>();
        foreach (var role in Roles)
        {
            var roleId = await _h.RoleIdAsync(role, Ct);
            foreach (var group in columns.GroupBy(c => c.Table))
            {
                var preview = await _h.GetAsync(admin, $"/api/iam/roles/{roleId}/field-preview?resource={group.Key}", Ct);
                if (preview.Status == HttpStatusCode.NotFound)
                {
                    continue; // not a resource of the field catalogue (its service masks the value itself)
                }

                Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
                var reads = await _h.ScalarAsync<bool>(
                    "select exists (select 1 from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id where rp.role_id = $1 and p.code = $2)", Ct, roleId, group.Key + ".read");
                foreach (var (table, column, cls) in group)
                {
                    var actual = preview.Json.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("field").GetString() == column).GetProperty("access").GetString();
                    var expected = reads ? Expected(role, table, column, cls) : "hidden"; // no read permission: no field at all
                    if (expected != actual)
                    {
                        wrong.Add($"{role} {table}.{column} ({cls}): expected {expected}, got {actual}");
                    }

                    checkedCount++;
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
        Assert.True(checkedCount > 40, $"{checkedCount} role and field pairs checked");

        // Salary keeps its own rules (unchanged): the approvers and the auditor read it, the line manager does not, except on increment proposals.
        var manager = await _h.RoleIdAsync("line_manager", Ct);
        var salary = await _h.GetAsync(admin, $"/api/iam/roles/{manager}/field-preview?resource=hrm.compensation_assignments", Ct);
        Assert.Equal("hidden", salary.Json.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("field").GetString() == "gross_amount").GetProperty("access").GetString());

        // S1.69c (finding 7, R-1390): the executive holds no salary class, and reads no record even where the engine would open a field.
        var executive = await _h.RoleIdAsync("executive", Ct);
        var pay = await _h.GetAsync(admin, $"/api/iam/roles/{executive}/field-preview?resource=hrm.pay_results", Ct);
        Assert.True(pay.Status == HttpStatusCode.OK, pay.Body);
        Assert.Equal("hidden", pay.Json.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("field").GetString() == "gross").GetProperty("access").GetString());
    }

    [Fact]
    public async Task S169c_the_executive_reads_no_person_employment_or_pay_record_only_the_executive_dashboard()
    {
        var t = await TeamAsync();
        var executive = await _h.UserAsync(Ct, null, "executive");
        foreach (var path in new[] { $"/api/hrm/persons/{t.MemberPerson}", $"/api/hrm/employments/{t.Member}", $"/api/hrm/hr-reports/employee_master?companyId={t.Org.Company}", "/api/hrm/pay-results", $"/api/hrm/attendance/dashboard?companyId={t.Org.Company}" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(executive, path, Ct)).Status);
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(executive, $"/api/hrm/executive/dashboard?companyId={t.Org.Company}", Ct)).Status);
    }

    private sealed record Team(ReportOrg Org, Guid Manager, Guid ManagerUser, Guid ManagerPerson, Guid Member, Guid MemberPerson, DateOnly Birthday);

    /// <summary>A manager who also holds the employee role (as every employee does) and one report with a birthday five days ahead, a religion and a work e-mail.</summary>
    private async Task<Team> TeamAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (manager, managerUser) = await o.HireAsync("line_manager");
        await _h.AssignAsync(managerUser, await _h.RoleIdAsync("employee", Ct), null, _h.Today.AddDays(-1), null, Ct);
        var (member, _) = await o.HireAsync(manager: manager);
        var memberPerson = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, member);
        var managerPerson = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, manager);
        var birthday = o.Today.AddDays(5).AddYears(-30);
        await _h.ExecAsync("update hrm.persons set date_of_birth = $1, religion = 'test_faith', father_or_spouse_name = 'Test Parent' where id = $2", Ct, birthday, memberPerson);
        await _h.ExecAsync("update hrm.persons set date_of_birth = $1 where id = $2", Ct, o.Today.AddDays(6).AddYears(-40), managerPerson);
        await _h.ExecAsync("update hrm.employments set joining_date = $1, service_start_date = $1 where id = $2", Ct, o.Today.AddDays(3).AddYears(-2), member);
        await _h.RowAsync("hrm.person_contacts", Guid.Empty, new Dictionary<string, object?> { ["person_id"] = memberPerson, ["kind"] = "email_work", ["value"] = "member.work@example.test", ["is_primary"] = true }, Ct);
        return new Team(o, manager, managerUser, managerPerson, member, memberPerson, birthday);
    }

    private async Task<List<JsonElement>> ReportAsync(Guid user, ReportOrg o, string code, string query)
    {
        var answer = await _h.GetAsync(user, $"/api/hrm/hr-reports/{code}?companyId={o.Company}{query}", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return [.. answer.Json.GetProperty("items").EnumerateArray().Select(i => i.Clone())];
    }

    [Fact]
    public async Task R534_R431_a_line_manager_sees_the_teams_names_work_contacts_attendance_and_leave_but_no_date_of_birth_or_religion_and_still_their_own()
    {
        var t = await TeamAsync();

        // The team's person record: names yes, date of birth and religion not at all (hidden, not masked: masking would show day and month).
        var person = await _h.GetAsync(t.ManagerUser, $"/api/hrm/persons/{t.MemberPerson}", Ct);
        Assert.True(person.Status == HttpStatusCode.OK, person.Body);
        Assert.False(string.IsNullOrEmpty(person.Json.GetProperty("firstName").GetString()));
        Assert.False(person.Json.TryGetProperty("fatherOrSpouseName", out _), person.Body); // R-534 review H2, R-607: names read only, the father's or spouse's name hidden
        Assert.False(person.Json.TryGetProperty("dateOfBirth", out _), person.Body);
        Assert.False(person.Json.TryGetProperty("religion", out _), person.Body);

        // Their own record is read through their employee role (scope own): the date of birth is there, so the rule is decided row by row.
        var own = await _h.GetAsync(t.ManagerUser, $"/api/hrm/persons/{t.ManagerPerson}", Ct);
        Assert.True(own.Status == HttpStatusCode.OK, own.Body);
        Assert.Equal(Iso(t.Org.Today.AddDays(6).AddYears(-40)), own.Json.GetProperty("dateOfBirth").GetString());

        // The work contact stays readable (the only store of a work e-mail and phone).
        var contacts = await _h.GetAsync(t.ManagerUser, $"/api/hrm/person-contacts?personId={t.MemberPerson}&limit=50", Ct);
        Assert.True(contacts.Status == HttpStatusCode.OK, contacts.Body);
        Assert.Contains(contacts.Json.GetProperty("items").EnumerateArray(), c => c.GetProperty("value").GetString() == "member.work@example.test");

        // What the work needs: the team list with names, attendance days and leave balances.
        var members = await _h.GetAsync(t.ManagerUser, "/api/hrm/team/members", Ct);
        Assert.True(members.Status == HttpStatusCode.OK, members.Body);
        Assert.Contains(members.Json.GetProperty("items").EnumerateArray(), m => m.GetProperty("employmentId").GetGuid() == t.Member && !string.IsNullOrEmpty(m.GetProperty("name").GetString()));
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(t.ManagerUser, $"/api/hrm/employments/{t.Member}/attendance-days?from={Iso(t.Org.Today.AddDays(-7))}&to={Iso(t.Org.Today)}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(t.ManagerUser, $"/api/hrm/employments/{t.Member}/leave-balances", Ct)).Status);

        // HR reports (R-431): no birthday of the team, though the manager's own employee role reads their own date of birth; work anniversaries stay. HR sees the birthday.
        var celebrations = await ReportAsync(t.ManagerUser, t.Org, "celebrations", "&days=10");
        Assert.DoesNotContain(celebrations, r => r.GetProperty("kind").GetString() == "birthday" && r.GetProperty("employmentId").GetGuid() == t.Member);
        Assert.Contains(celebrations, r => r.GetProperty("kind").GetString() == "work_anniversary" && r.GetProperty("employmentId").GetGuid() == t.Member);
        Assert.Contains(celebrations, r => r.GetProperty("kind").GetString() == "birthday" && r.GetProperty("employmentId").GetGuid() == t.Manager);
        Assert.Contains(await ReportAsync(t.Org.Hr, t.Org, "celebrations", "&days=10"), r => r.GetProperty("kind").GetString() == "birthday" && r.GetProperty("employmentId").GetGuid() == t.Member);

        var master = await ReportAsync(t.ManagerUser, t.Org, "employee_master", "&limit=500");
        Assert.Equal(JsonValueKind.Null, master.Single(r => r.GetProperty("employmentId").GetGuid() == t.Member).GetProperty("dateOfBirth").ValueKind);
        Assert.False(string.IsNullOrEmpty(master.Single(r => r.GetProperty("employmentId").GetGuid() == t.Member).GetProperty("firstName").GetString())); // names row by row (R-607)
        Assert.Equal(JsonValueKind.String, master.Single(r => r.GetProperty("employmentId").GetGuid() == t.Manager).GetProperty("dateOfBirth").ValueKind);

        // An age filter needs every date of birth in view: the manager's view holds the team's, so it is refused.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(t.ManagerUser, $"/api/hrm/hr-reports/employee_master?companyId={t.Org.Company}&ageFrom=18", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(t.Org.Hr, $"/api/hrm/hr-reports/employee_master?companyId={t.Org.Company}&ageFrom=18", Ct)).Status);
    }

    /// <summary>
    /// R-614 N2 (S1.84a, R-2285): a role that reads every employment but no person record, held with the employee role, showed everybody's date of birth: no role with the persons right covered those rows,
    /// and the engine then answered with the most open of the caller's rules, which are the ones for their own record. Such a row is closed now, on screen, in the birthday list and for the age filter.
    /// </summary>
    [Fact]
    public async Task R614_N2_FR_HRM_RPT_04_S184a_a_date_of_birth_is_shown_only_for_people_a_role_with_the_persons_right_covers()
    {
        var t = await TeamAsync();
        var (reader, user) = await t.Org.HireAsync(); // the employee role: persons read, own record only, no field rule
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, ["hrm.reports.hr.read", "hrm.employments.read"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var own = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, reader);
        await _h.ExecAsync("update hrm.persons set date_of_birth = $1 where id = $2", Ct, t.Org.Today.AddDays(4).AddYears(-35), own);

        var master = await ReportAsync(user, t.Org, "employee_master", "&limit=500");
        Assert.Equal(JsonValueKind.Null, master.Single(r => r.GetProperty("employmentId").GetGuid() == t.Member).GetProperty("dateOfBirth").ValueKind);
        Assert.Equal(JsonValueKind.String, master.Single(r => r.GetProperty("employmentId").GetGuid() == reader).GetProperty("dateOfBirth").ValueKind);
        var celebrations = await ReportAsync(user, t.Org, "celebrations", "&days=10");
        Assert.Equal([reader], celebrations.Where(r => r.GetProperty("kind").GetString() == "birthday").Select(r => r.GetProperty("employmentId").GetGuid()));
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(user, $"/api/hrm/hr-reports/employee_master?companyId={t.Org.Company}&ageFrom=18", Ct)).Status);
    }

    /// <summary>R-614, R-2283 (S1.84a): the text of a change (an address, a contact) stands in the approval request too; the auditor reads that it was asked and decided, not what it says.</summary>
    [Fact]
    public async Task R614_FR_KRN_IAM_13_S184a_the_wording_of_a_change_request_is_for_its_people_and_for_roles_that_show_personal_fields()
    {
        var t = await TeamAsync();
        const string Street = "12 Garden Road S184a";
        var user = await _h.ScalarAsync<Guid>("select user_ref from hrm.employments where id = $1", Ct, t.Member);
        var asked = await _h.PostAsync(user, "/api/hrm/me/change-requests", new { kind = "address", proposed = new { kind = "current", address = new { line1 = Street, city = "Lahore" } } }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var instance = $"/api/wf/instances/{asked.Json.GetProperty("instanceId").GetGuid()}";
        Assert.Contains(Street, (await _h.GetAsync(user, instance, Ct)).Body, StringComparison.Ordinal);
        var open = await _h.UserAsync(Ct); // a customer's role with the same right and no field rules
        await _h.AssignAsync(open, await _h.RoleAsync(Ct, ["wf.workflow_instances.read"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Contains(Street, (await _h.GetAsync(open, instance, Ct)).Body, StringComparison.Ordinal);

        // The auditor alone, and an auditor who is also an employee: the employee role covers one's own requests only.
        var (_, both) = await t.Org.HireAsync("auditor");
        await _h.AssignAsync(both, await _h.RoleIdAsync("employee", Ct), null, _h.Today.AddDays(-1), null, Ct);
        foreach (var auditor in new[] { await _h.UserAsync(Ct, null, "auditor"), both })
        {
            var seen = await _h.GetAsync(auditor, instance, Ct);
            Assert.True(seen.Status == HttpStatusCode.OK, seen.Body);
            Assert.DoesNotContain(Street, seen.Body, StringComparison.Ordinal);
            Assert.Equal("address", seen.Json.GetProperty("request").GetProperty("values").GetProperty("kind").GetString());
            foreach (var rows in new[] { "workflow-instances", "workflow-history" }) // the generated reads carry the values in one column
            {
                var raw = await _h.GetAsync(auditor, $"/api/wf/{rows}?limit=500", Ct);
                Assert.True(raw.Status == HttpStatusCode.OK, raw.Body);
                Assert.DoesNotContain(Street, raw.Body, StringComparison.Ordinal);
            }
        }
    }

    private async Task<long> HeadcountAsync(Guid user, ReportOrg o, string query)
    {
        var answer = await _h.GetAsync(user, $"/api/hrm/hr-reports/strength?companyId={o.Company}{query}", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json.GetProperty("items").EnumerateArray().Sum(r => r.GetProperty("headcount").GetInt64());
    }

    private async Task<string> StrengthExportAsync(Guid user, ReportOrg o, object query)
    {
        var asked = await _h.PostAsync(user, "/api/itg/exports", new
        {
            source = "hrm.rpt_hr_strength", query, format = "csv", companyId = o.Company, language = "en", reason = "R-534 N1 check",
            columns = new[] { new { field = "headcount", label = "headcount" } },
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await rig.RunUntilIdleAsync(rig.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        }

        Assert.Equal("done", (await _h.GetAsync(user, $"/api/itg/exports/{id}", Ct)).Json.GetProperty("status").GetString());
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var file = await client.GetAsync(new Uri($"/api/itg/exports/{id}/download", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        return System.Text.Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task R534_the_payroll_and_finance_approvers_and_the_auditor_read_names_but_no_date_of_birth_and_the_auditor_sees_contacts_masked()
    {
        var t = await TeamAsync();
        foreach (var role in new[] { "payroll_approver", "finance_approver", "auditor" })
        {
            var user = await _h.UserAsync(Ct, null, role);
            var person = await _h.GetAsync(user, $"/api/hrm/persons/{t.MemberPerson}", Ct);
            Assert.True(person.Status == HttpStatusCode.OK, $"{role}: {person.Body}");
            Assert.False(string.IsNullOrEmpty(person.Json.GetProperty("firstName").GetString()), role);
            Assert.False(person.Json.TryGetProperty("fatherOrSpouseName", out _), $"{role}: {person.Body}");
            Assert.False(person.Json.TryGetProperty("dateOfBirth", out _), $"{role}: {person.Body}");
            Assert.False(person.Json.TryGetProperty("religion", out _), $"{role}: {person.Body}");
        }

        // The auditor reads every HR table: the contact is masked, never shown in full; an HR administrator still sees it.
        var auditor = await _h.UserAsync(Ct, null, "auditor");
        var masked = await _h.GetAsync(auditor, $"/api/hrm/person-contacts?personId={t.MemberPerson}&limit=50", Ct);
        Assert.True(masked.Status == HttpStatusCode.OK, masked.Body);
        var values = masked.Json.GetProperty("items").EnumerateArray().Select(c => c.GetProperty("value").GetString()).ToList();
        Assert.Contains("****", values);
        Assert.DoesNotContain("member.work@example.test", values);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        Assert.Contains((await _h.GetAsync(hr, $"/api/hrm/person-contacts?personId={t.MemberPerson}&limit=50", Ct)).Json.GetProperty("items").EnumerateArray(),
            c => c.GetProperty("value").GetString() == "member.work@example.test");

        // What each needs still opens: the pay runs and the loans.
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(await _h.UserAsync(Ct, null, "payroll_approver"), "/api/hrm/pay-runs", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(await _h.UserAsync(Ct, null, "finance_approver"), "/api/hrm/loans", Ct)).Status);
    }

    /// <summary>
    /// R-534 re-review N1 (GHR-06, R-431): an age is a date of birth in disguise. The strength report counts the same rows as the employee master, so its age filter is refused
    /// to a line manager, who may not read the team's dates of birth, on screen and in the export; otherwise sweeping the as-of day with one age shows the birthday exactly.
    /// HR, who reads dates of birth, is answered. Before the fix only the employee master refused the filter and the manager's head count turned from 0 to 1 on the birthday.
    /// </summary>
    [Fact]
    public async Task R534_N1_the_strength_report_refuses_an_age_filter_for_a_line_manager_so_a_head_count_by_age_cannot_give_a_date_of_birth_away()
    {
        var t = await TeamAsync();
        var member = $"&employmentId={t.Member}";
        var dayBefore = Iso(t.Birthday.AddYears(30).AddDays(-1));
        var birthday = Iso(t.Birthday.AddYears(30));

        // HR may read the date of birth: the sweep works for them (the count turns from 0 to 1 on the thirtieth birthday), so the filter itself is sound.
        Assert.Equal(0, await HeadcountAsync(t.Org.Hr, t.Org, $"{member}&ageFrom=30&ageTo=30&asOf={dayBefore}"));
        Assert.Equal(1, await HeadcountAsync(t.Org.Hr, t.Org, $"{member}&ageFrom=30&ageTo=30&asOf={birthday}"));

        // The line manager: every age filter on the strength report is refused, whatever the day; without one the team's head count is answered as before.
        foreach (var query in new[] { $"&ageFrom=30&ageTo=30&asOf={dayBefore}", $"&ageFrom=30&ageTo=30&asOf={birthday}", "&ageFrom=30", "&ageTo=29", $"&ageFrom=18&groupBy=grade&asOf={birthday}" })
        {
            var refused = await _h.GetAsync(t.ManagerUser, $"/api/hrm/hr-reports/strength?companyId={t.Org.Company}{member}{query}", Ct);
            Assert.True(refused.Status == HttpStatusCode.BadRequest, $"{query}: {refused.Status} {refused.Body}");
            Assert.Contains("errors.hrm.report.age_not_permitted", refused.Body, StringComparison.Ordinal);
        }

        Assert.Equal(1, await HeadcountAsync(t.ManagerUser, t.Org, $"{member}&asOf={birthday}"));

        // As of today too: any age filter is refused for the manager and answered for HR.
        foreach (var age in new[] { "ageFrom=18", "ageTo=99", "ageFrom=30&ageTo=30" })
        {
            var refused = await _h.GetAsync(t.ManagerUser, $"/api/hrm/hr-reports/strength?companyId={t.Org.Company}{member}&asOf={Iso(t.Org.Today)}&{age}", Ct);
            Assert.True(refused.Status == HttpStatusCode.BadRequest, $"{age}: {refused.Body}");
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(t.Org.Hr, $"/api/hrm/hr-reports/strength?companyId={t.Org.Company}{member}&asOf={Iso(t.Org.Today)}&ageFrom=18", Ct)).Status);

        // The export asks the same report as the person who asked: the manager's file carries no count, HR's carries the member.
        var exporter = await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]);
        await _h.AssignAsync(t.ManagerUser, exporter, null, _h.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(t.Org.Hr, exporter, null, _h.Today.AddDays(-1), null, Ct);
        var filter = new { employmentId = t.Member, ageFrom = 30, ageTo = 30, asOf = birthday };
        var managerFile = (await StrengthExportAsync(t.ManagerUser, t.Org, filter)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hrFile = (await StrengthExportAsync(t.Org.Hr, t.Org, filter)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.DoesNotContain(managerFile, l => l == "1");
        Assert.Contains(hrFile, l => l == "1");
    }

    [Fact]
    public async Task R534_H1_review_results_judge_each_review_by_the_roles_covering_it_so_an_auditor_with_the_employee_role_sees_no_rating_score_or_answers()
    {
        // A signed-off review: the manager's answers ("Solid", quality 4 and teamwork 5: final score 4.25) and the employee's own notes.
        var rig = await ReviewRig.CreateAsync(_h, 0, 0);
        var participant = await rig.ParticipantOfAsync(rig.Subject);
        _ = await rig.SignedOffAsync(participant, 4, 5);
        var employee = await _h.RoleIdAsync("employee", Ct);

        // The auditor alone, and an auditor who also holds the employee role (scope own, no field rule): the employee role covers only their own review, so it opens nothing here.
        foreach (var withEmployee in new[] { false, true })
        {
            var auditor = await _h.UserAsync(Ct, null, "auditor");
            if (withEmployee)
            {
                await _h.AssignAsync(auditor, employee, null, _h.Today.AddDays(-1), null, Ct);
            }

            var results = await _h.GetAsync(auditor, $"{ReviewRig.P}/participants/{participant}/results", Ct);
            Assert.True(results.Status == HttpStatusCode.OK, results.Body);
            Assert.Equal(JsonValueKind.Null, results.Json.GetProperty("final").ValueKind);
            Assert.Equal(JsonValueKind.Null, results.Json.GetProperty("managerScore").ValueKind);
            var items = results.Json.GetProperty("groups").EnumerateArray().SelectMany(g => g.TryGetProperty("items", out var i) ? i.EnumerateArray() : Enumerable.Empty<JsonElement>()).ToList();
            Assert.NotEmpty(items);
            Assert.All(items, i =>
            {
                Assert.True(i.GetProperty("answersHidden").GetBoolean(), i.ToString());
                Assert.Equal(JsonValueKind.Null, i.GetProperty("answers").ValueKind);
                Assert.Equal(JsonValueKind.Null, i.GetProperty("score").ValueKind);
            });
            Assert.DoesNotContain("Solid", results.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("I did well", results.Body, StringComparison.Ordinal);
        }

        // A line manager who also holds the employee role still sees the team member's final rating, score and answers (read only: the manager wrote the review).
        await _h.AssignAsync(rig.Manager.User, employee, null, _h.Today.AddDays(-1), null, Ct);
        var manages = await _h.GetAsync(rig.Manager.User, $"{ReviewRig.P}/participants/{participant}/results", Ct);
        Assert.True(manages.Status == HttpStatusCode.OK, manages.Body);
        Assert.Equal(4.25m, manages.Json.GetProperty("final").GetProperty("score").GetDecimal());
        Assert.Equal(4.25m, manages.Json.GetProperty("managerScore").GetDecimal());
        Assert.Contains("Solid", manages.Body, StringComparison.Ordinal);

        // The person reviewed sees their own signed-off review through the employee role.
        var own = await _h.GetAsync(rig.Subject.User, $"{ReviewRig.P}/participants/{participant}/results", Ct);
        Assert.True(own.Status == HttpStatusCode.OK, own.Body);
        Assert.Equal(4.25m, own.Json.GetProperty("final").GetProperty("score").GetDecimal());
        Assert.Contains("I did well", own.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task R534_M1_a_change_asked_on_behalf_of_a_team_member_does_not_hand_the_manager_the_members_current_address()
    {
        var t = await TeamAsync();
        const string Old = "7 Old Street R534";
        var added = await _h.PostAsync(t.Org.Hr, $"/api/hrm/persons/{t.MemberPerson}/addresses", new { kind = "current", address = new { line1 = Old, city = "Lahore" }, validFrom = Iso(t.Org.Today.AddYears(-1)) }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);

        // The manager does not read the team's addresses: the line manager role has no read permission on them (were it granted, the address would be masked),
        // and the manager's own employee role reads their own addresses only.
        var record = await _h.GetAsync(t.ManagerUser, $"/api/hrm/person-addresses?personId={t.MemberPerson}&limit=50", Ct);
        Assert.True(record.Status is HttpStatusCode.OK or HttpStatusCode.Forbidden, record.Body);
        Assert.DoesNotContain(Old, record.Body, StringComparison.Ordinal);

        // The manager asks for a new address on the member's behalf: the request's values, which the manager reads as its requester, carry the new address only.
        var asked = await _h.PostAsync(t.ManagerUser, $"/api/hrm/team/{t.Member}/change-requests", new { kind = "address", proposed = new { kind = "current", address = new { line1 = "9 New Road", city = "Lahore" } } }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var instance = await _h.GetAsync(t.ManagerUser, $"/api/wf/instances/{asked.Json.GetProperty("instanceId").GetGuid()}", Ct);
        Assert.True(instance.Status == HttpStatusCode.OK, instance.Body);
        Assert.Contains("9 New Road", instance.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(Old, instance.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("7 Old Street", await _h.ScalarAsync<string>("select context::text from wf.workflow_instances where id = $1", Ct, asked.Json.GetProperty("instanceId").GetGuid()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task R534_M2_the_auditor_sees_personal_values_masked_in_the_change_log_search_and_its_export()
    {
        var t = await TeamAsync();
        var email = $"r534.{Guid.NewGuid():N}@example.test";
        var contact = await _h.PostAsync(t.Org.Hr, $"/api/hrm/persons/{t.MemberPerson}/contacts", new { kind = "email_work", value = email }, Ct);
        Assert.True(contact.Status == HttpStatusCode.Created, contact.Body);
        var id = contact.Json.GetProperty("id").GetGuid();
        var auditor = await _h.UserAsync(Ct, null, "auditor");

        var search = await _h.GetAsync(auditor, $"/api/aud/changes?entityType=hrm.person_contacts&entityId={id}", Ct);
        Assert.True(search.Status == HttpStatusCode.OK, search.Body);
        Assert.Contains("\"****\"", search.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(email, search.Body, StringComparison.Ordinal);

        var history = await _h.GetAsync(auditor, $"/api/aud/history/hrm.person_contacts/{id}", Ct);
        Assert.True(history.Status == HttpStatusCode.OK, history.Body);
        Assert.DoesNotContain(email, history.Body, StringComparison.Ordinal);

        var export = await _h.GetAsync(auditor, $"/api/aud/export?entityType=hrm.person_contacts&entityId={id}", Ct);
        Assert.True(export.Status == HttpStatusCode.OK, export.Body);
        Assert.Contains("****", export.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(email, export.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task R534_a_customers_own_role_without_field_rules_is_unchanged_and_reads_personal_fields_in_full()
    {
        var t = await TeamAsync();
        var role = await _h.RoleAsync(Ct, ["hrm.persons.read", "hrm.person_contacts.read"], [("*", "all")]);
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, role, null, _h.Today.AddDays(-1), null, Ct);
        var person = await _h.GetAsync(user, $"/api/hrm/persons/{t.MemberPerson}", Ct);
        Assert.True(person.Status == HttpStatusCode.OK, person.Body);
        Assert.Equal(Iso(t.Birthday), person.Json.GetProperty("dateOfBirth").GetString());
        Assert.Equal("test_faith", person.Json.GetProperty("religion").GetString());
        Assert.Contains((await _h.GetAsync(user, $"/api/hrm/person-contacts?personId={t.MemberPerson}&limit=50", Ct)).Json.GetProperty("items").EnumerateArray(),
            c => c.GetProperty("value").GetString() == "member.work@example.test");
    }

    private static readonly string[] MaskedColumns = ["personNo", "lastName", "dateOfBirth", "maritalStatus"];

    /// <summary>
    /// A masked value shows its end only where the end finds a long number again (X3, R-3347; FR-KRN-IAM-13, GHR-02): with a role a customer made, on the record, in the list, in the change history and in a
    /// file, a date, a choice, a name and a short value read "****".
    /// </summary>
    [Fact]
    public async Task X3_FR_KRN_IAM_13_a_role_of_the_customer_s_own_that_masks_sees_no_part_of_a_date_a_choice_a_name_or_a_short_value_and_the_end_of_a_long_number()
    {
        var t = await TeamAsync();
        await _h.ExecAsync("update hrm.persons set last_name = 'Aliov', marital_status = 'married' where id = $1", Ct, t.MemberPerson);
        var number = "0300-55" + Random.Shared.Next(10000, 99999).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(t.Org.Hr, $"/api/hrm/persons/{t.MemberPerson}/contacts", new { kind = "mobile", value = number }, Ct)).Status);
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, ["hrm.persons.read", "hrm.person_contacts.read", "aud.history.view", "itg.exports.run"], [("*", "all")],
            [("*", "class:personal", "masked"), ("*", "class:restricted", "masked"), ("hrm.persons", "marital_status", "masked")]), null, _h.Today.AddDays(-1), null, Ct);
        var changed = await _h.PutAsync(t.Org.Hr, $"/api/hrm/persons/{t.MemberPerson}", new { dateOfBirth = Iso(t.Birthday.AddYears(-1)), maritalStatus = "single", rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.persons where id = $1", Ct, t.MemberPerson) }, Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);

        var record = await _h.GetAsync(user, $"/api/hrm/persons/{t.MemberPerson}", Ct);
        Assert.True(record.Status == HttpStatusCode.OK, record.Body);
        foreach (var field in new[] { "lastName", "dateOfBirth", "maritalStatus", "religion" })
        {
            Assert.Equal("****", record.Json.GetProperty(field).GetString());
        }

        var contacts = await _h.GetAsync(user, $"/api/hrm/person-contacts?personId={t.MemberPerson}&limit=50", Ct);
        Assert.Equal(["****", "****" + number[^4..]], contacts.Json.GetProperty("items").EnumerateArray().Select(c => c.GetProperty("value").GetString()!).Order(StringComparer.Ordinal));

        var history = await _h.GetAsync(user, $"/api/aud/history/hrm.persons/{t.MemberPerson}", Ct);
        Assert.True(history.Status == HttpStatusCode.OK, history.Body);
        var personNo = await _h.ScalarAsync<string>("select person_no from hrm.persons where id = $1", Ct, t.MemberPerson);
        var asked = await _h.PostAsync(user, "/api/itg/exports", new
        {
            source = "hrm.persons", query = new { }, format = "csv", companyId = t.Org.Company, language = "en", reason = "TEST masking",
            columns = MaskedColumns.Select(c => new { field = c, label = c }).ToArray(),
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await using (var rig = await Jobs.JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await rig.RunUntilIdleAsync(rig.Worker(extra: s => Documents.DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        }

        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var file = await client.GetAsync(new Uri($"/api/itg/exports/{asked.Json.GetProperty("id").GetGuid()}/download", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        var csv = await file.Content.ReadAsStringAsync(Ct);
        var line = csv.Split('\n').Single(l => l.Contains(personNo, StringComparison.Ordinal));
        Assert.Equal(3, line.Split("****").Length - 1);
        foreach (var part in new[] { "Aliov", "liov", "ried", "gle", "aith", Iso(t.Birthday)[4..], Iso(t.Birthday.AddYears(-1)) })
        {
            Assert.DoesNotContain(part, record.Json.GetProperty("lastName").GetString() + line, StringComparison.Ordinal);
            Assert.DoesNotContain("****" + part, history.Body, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(Iso(t.Birthday.AddYears(-1)), history.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task R534_a_customer_provisioned_before_the_change_gets_the_rules_from_migrate_unless_it_edited_the_role()
    {
        var code = await _h.ProvisionAsync("msk", Ct);
        await using var owner = await _h.OwnerAsync(code, Ct);
        var folders = fx.Migrations.AccessFolders(["hrm"]);
        const string Shipped = """
            select count(*) from iam.field_policies fp join iam.roles r on r.id = fp.role_id
            where r.code = any($1) and (fp.field_key in ('class:personal', 'class:restricted', 'date_of_birth', 'gender', 'score', 'value'))
            """;
        var provisioned = await AccessHarness.ScalarAsync<long>(owner, Shipped, Ct, (object)Roles);
        Assert.True(provisioned >= 20, $"{provisioned} rules after provisioning");

        // The customer as it was before this change: the new rules are not there, the roles are untouched baseline roles.
        await AccessHarness.ExecAsync(owner, """
            delete from iam.field_policies fp using iam.roles r
            where r.id = fp.role_id and r.code = any($1) and fp.field_key in ('class:personal', 'class:restricted', 'date_of_birth', 'gender', 'score', 'value')
              and not (r.code = 'line_manager' and fp.resource_type in ('hrm.employee_documents', 'hrm.separations'))
            """, Ct, (object)Roles);
        var before = await AccessHarness.ScalarAsync<long>(owner, Shipped, Ct, (object)Roles);
        Assert.Equal(3L, before); // the line manager's earlier rules on documents and separations

        // The release's migrate adds them; a second run changes nothing.
        var upgrade = await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct);
        Assert.Equal(provisioned - before, upgrade.GrantsAdded);
        Assert.Equal(provisioned, await AccessHarness.ScalarAsync<long>(owner, Shipped, Ct, (object)Roles));
        Assert.Equal(0, (await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct)).GrantsAdded);

        // A role the customer changed is left as the customer made it, and migrate names it (FR-ADM-ROL-03): its administrator reviews it with the release notes.
        var admin = await _h.UserAsync(Ct, code, "tenant_admin");
        var manager = await _h.RoleIdAsync("line_manager", Ct, code);
        var summary = (await _h.GetAsync(admin, $"/api/iam/roles/{manager}/summary", Ct, code)).Json;
        var kept = summary.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!).Where(p => p != "hrm.attendance_events.read").ToArray();
        var checker = await _h.UserAsync(Ct, code, "tenant_admin"); // before the request: one nobody could decide is refused at once (S1.94, R-2980)
        var edit = await _h.PutAsync(admin, $"/api/iam/roles/{manager}/permissions", new { permissions = kept, reason = "R-534 test: the customer's own edit" }, Ct, code);
        if (edit.Json.TryGetProperty("outcome", out var outcome) && outcome.GetString() == "pending")
        {
            // A role change waits for a second administrator (maker-checker): another tenant administrator approves it.
            var approved = await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{edit.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct, code);
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        }
        else
        {
            Assert.True(edit.Status == HttpStatusCode.OK, edit.Body);
        }

        Assert.False(await AccessHarness.ScalarAsync<bool>(owner, "select updated_by = created_by from iam.roles where id = $1", Ct, manager)); // stamped with a person: an edited role
        await AccessHarness.ExecAsync(owner, "delete from iam.field_policies where role_id = $1 and resource_type = '*' and field_key = 'class:personal'", Ct, manager);
        var again = await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct);
        Assert.Contains("line_manager", again.EditedRolesLeftAlone);
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.field_policies where role_id = $1 and resource_type = '*' and field_key = 'class:personal'", Ct, manager));
    }
}
