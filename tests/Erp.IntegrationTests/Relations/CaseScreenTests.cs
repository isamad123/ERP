#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Collections.Concurrent;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Recruitment;
using Erp.IntegrationTests.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Erp.IntegrationTests.Relations;

/// <summary>
/// What the case screens and the public report page need from the server (slice S1.72e; FR-HRM-ERL-01 to -03, BR-14; R-1682, R-1683): the kinds of case a person may open without
/// the right to set them up, the warning that a line manager can read a kind, who a type's people are, the lift of a legal hold that waits for a second person, and (review S1.72
/// part b L2) that no log line of the four public calls holds the reporter's address, browser, words or code.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class CaseScreenTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "csc");
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    [Trait("Requirement", "FR-HRM-ERL-01")]
    public async Task FR_HRM_ERL_01_S172e_a_person_who_opens_cases_sees_the_kinds_of_their_company_without_who_takes_them_in()
    {
        var r = await CaseRig.CreateAsync(_h);
        var type = await r.TypeAsync(intake: [r.Investigator]);
        var retired = await r.TypeAsync();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Intake, $"/api/hrm/case-types/{retired}/retire", new { }, Ct)).Status);

        // An opener who may not set kinds up: this role is limited to the rig's company.
        var (_, opener) = await r.Org.HireAsync("employee");
        var role = await _h.RoleAsync(Ct, ["hrm.cases.create"], [("*", "all")]);
        await _h.AssignAsync(opener, role, r.Org.Company, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(opener, $"/api/hrm/case-types?companyId={r.Org.Company}", Ct)).Status);
        var kinds = await _h.GetAsync(opener, $"/api/hrm/case-types/openable?companyId={r.Org.Company}", Ct);
        Assert.True(kinds.Status == HttpStatusCode.OK, kinds.Body);
        var ids = kinds.Json.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(type, ids);
        Assert.DoesNotContain(retired, ids);
        Assert.DoesNotContain(r.Investigator.ToString("D"), kinds.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("routing", kinds.Body, StringComparison.Ordinal);

        // Another company, no company, and a person without the right.
        var other = await ReportOrg.CreateAsync(_h, withPolicy: false);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(opener, $"/api/hrm/case-types/openable?companyId={other.Company}", Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(opener, "/api/hrm/case-types/openable", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.HrAdmin, $"/api/hrm/case-types/openable?companyId={r.Org.Company}", Ct)).Status);
    }

    [Fact]
    [Trait("Requirement", "BR-14")]
    public async Task BR_14_S172e_an_employee_is_told_that_their_manager_can_read_a_kind_and_naming_the_manager_keeps_them_out()
    {
        var r = await CaseRig.CreateAsync(_h);
        var seen = await r.TypeAsync(confidentiality: "standard", employeeMayRaise: true, intake: [r.Investigator], lineManagerSees: true);
        var closed = await r.TypeAsync(confidentiality: "standard", employeeMayRaise: true, intake: [r.Investigator]);
        var raisable = await _h.GetAsync(r.ComplainantUser, "/api/hrm/case-types/raisable", Ct);
        bool Sees(Guid id) => raisable.Json.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id).GetProperty("lineManagerSees").GetBoolean();
        Assert.True(Sees(seen));
        Assert.False(Sees(closed));
        Assert.DoesNotContain(r.Investigator.ToString("D"), raisable.Body, StringComparison.Ordinal);

        async Task<Guid> RaiseAsync(Guid? about)
        {
            var made = await _h.PostAsync(r.ComplainantUser, "/api/hrm/my/cases", new { typeId = seen, employmentId = r.Complainant, respondentEmploymentId = about, summary = "My manager shouts." }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            return made.Json.GetProperty("id").GetGuid();
        }

        var unnamed = await RaiseAsync(null);
        var named = await RaiseAsync(r.Manager);
        Assert.Equal(HttpStatusCode.OK, (await r.GetAsync(r.ManagerUser, unnamed)).Status); // why the screen warns before sending
        Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(r.ManagerUser, named)).Status);
        var list = await _h.GetAsync(r.ManagerUser, "/api/hrm/cases?asLineManager=true", Ct);
        Assert.Contains(unnamed.ToString("D"), list.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(named.ToString("D"), list.Body, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-ERL-01")]
    public async Task FR_HRM_ERL_01_S172e_the_type_names_its_people_only_as_the_reader_may_see_them()
    {
        var r = await CaseRig.CreateAsync(_h);
        var type = await r.TypeAsync(intake: [r.Investigator, r.Intake]);
        async Task<List<(Guid User, string? Number, bool Named, bool Available)>> PeopleAsync(Guid reader)
        {
            var read = await _h.GetAsync(reader, $"/api/hrm/case-types/{type}", Ct);
            Assert.True(read.Status == HttpStatusCode.OK, read.Body);
            return [.. read.Json.GetProperty("people").EnumerateArray().Select(p => (p.GetProperty("userId").GetGuid(), p.GetProperty("employeeNo").GetString(), p.GetProperty("name").GetString() is not null, p.GetProperty("available").GetBoolean()))];
        }

        // Whoever sets up the kinds of case chose these people by name and sees them by name, although they read no person records (G1, R-3268, which replaces the last part of R-1683).
        var own = await PeopleAsync(r.Intake);
        Assert.Equal([r.Investigator, r.Intake], own.Select(p => p.User));
        Assert.All(own, p => Assert.True(p.Number is not null && p.Available));
        Assert.All(own, p => Assert.True(p.Named));

        var setter = await _h.RoleAsync(Ct, ["hrm.case_types.manage", "hrm.persons.read"], [("*", "all")]);
        var (_, reader) = await r.Org.HireAsync("employee");
        await _h.AssignAsync(reader, setter, null, _h.Today.AddDays(-1), null, Ct);
        Assert.All(await PeopleAsync(reader), p => Assert.True(p.Named));

        // Somebody who left is still listed, marked as no longer able to take a case in.
        await _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $2 where user_ref = $1", Ct, r.Investigator, _h.Today.AddDays(-1));
        Assert.False((await PeopleAsync(reader)).Single(p => p.User == r.Investigator).Available);
    }

    [Fact]
    [Trait("Requirement", "FR-XM-05")]
    public async Task FR_XM_05_S172e_M2_nobody_types_an_entry_that_only_the_system_writes()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync());
        var plain = await r.NoteAsync(r.Intake, id, "The hold was discussed.");
        Assert.True(plain.Status == HttpStatusCode.Created, plain.Body);
        var first = plain.Json.GetProperty("id").GetGuid();
        foreach (var text in new[] { """{"legalHold":"lifted","reason":"Released by the court"}""", """{"legalHold":"anything","reason":"x"}""", """ {"actionId":"a","action":"warning","status":"started"}""" })
        {
            foreach (var refused in new[] { await r.NoteAsync(r.Intake, id, text), await r.NoteAsync(r.Intake, id, text, "addendum", first) })
            {
                Assert.True(refused.Status == HttpStatusCode.BadRequest, refused.Body);
                Assert.Contains("errors.hrm.case.note_reserved", refused.Body, StringComparison.Ordinal);
            }
        }

        // The system's own entry still goes in, in the shape the screen reads.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Intake, $"{CaseRig.Cases}/{id}/legal-hold", new { hold = true, reason = "Court" }, Ct)).Status);
        var notes = (await _h.GetAsync(r.Intake, $"{CaseRig.Cases}/{id}/notes", Ct)).Json.GetProperty("items").EnumerateArray().Select(n => n.GetProperty("text").GetString()).ToList();
        Assert.Equal(["The hold was discussed.", """{"legalHold":"set","reason":"Court"}"""], notes);
    }

    [Fact]
    [Trait("Requirement", "FR-XM-32")]
    public async Task FR_XM_32_S172e_a_lift_of_the_legal_hold_that_waits_shows_who_asked_until_it_is_decided()
    {
        var r = await CaseRig.CreateAsync(_h);
        var id = await r.OpenAsync(await r.TypeAsync());
        await r.MemberAsync(id, r.Investigator, "owner");
        async Task HoldAsync(Guid user, bool hold, HttpStatusCode expected)
        {
            var answer = await _h.PostAsync(user, $"{CaseRig.Cases}/{id}/legal-hold", new { hold, reason = "Court" }, Ct);
            Assert.True(answer.Status == expected, answer.Body);
        }

        await HoldAsync(r.Intake, true, HttpStatusCode.OK);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, (await r.GetAsync(r.Investigator, id)).Json.GetProperty("legalHold").GetProperty("release").ValueKind);
        await HoldAsync(r.Intake, false, HttpStatusCode.Accepted);
        var release = (await r.GetAsync(r.Investigator, id)).Json.GetProperty("legalHold").GetProperty("release");
        Assert.Equal(r.Intake, release.GetProperty("by").GetGuid());
        Assert.Equal("Court", release.GetProperty("reason").GetString());
        await HoldAsync(r.Investigator, false, HttpStatusCode.OK);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, (await r.GetAsync(r.Investigator, id)).Json.GetProperty("legalHold").ValueKind);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-ERL-03")]
    public async Task FR_HRM_ERL_03_S172e_no_log_line_of_the_public_calls_holds_the_reporter_s_address_browser_words_or_code()
    {
        const string Address = "198.51.100.177";
        const string Browser = "ReporterBrowser/9.9 (log-probe)";
        const string Words = "The storekeeper sells company cement at night, log-probe.";
        const string More = "It was on Monday, log-probe answer.";
        var r = await CaseRig.CreateAsync(_h);
        var type = await r.DisciplinaryTypeAsync(kind: "complaint", intake: [r.Intake], anonymous: true);
        await using (var c = await _h.OwnerAsync(ct: Ct))
        {
            await RelationsSupport.EnableAsync(c, Ct);
        }

        // A host of its own at the level production writes (Information), with every category open: the framework's request lines included.
        var logs = new Capture();
        var files = Directory.CreateTempSubdirectory("erp-report-log-");
        await using var app = await fx.StartAppAsync(null, Ct, services =>
        {
            services.AddSingleton<ILoggerProvider>(logs);
            services.PostConfigure<LoggerFilterOptions>(o =>
            {
                o.Rules.Clear();
                o.MinLevel = LogLevel.Information;
            });
        }, realAccess: true, settings: new Dictionary<string, string?> { ["Files:Store"] = "local", ["Files:Root"] = files.FullName });
        Task<CareersReply> Send(HttpMethod method, string path, object? json = null) =>
            CareersSupport.SendAsync(app, TenancyFixture.HostOf(_h.Code), method, RelationsSupport.Base + path, json, address: Address, headers: [("User-Agent", Browser)], ct: Ct);
        async Task<string> TokenAsync() => await RelationsSupport.FormTokenAsync(fx, _h.Code, DateTimeOffset.UtcNow.AddMinutes(-1), Ct); // this host runs on the real clock

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, string.Empty)).Status);
        var sent = await Send(HttpMethod.Post, "/reports", new { typeId = type, summary = Words, formToken = await TokenAsync() });
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        var code = sent.Json.GetProperty("code").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/reports/status", new { code })).Status);
        var answered = await Send(HttpMethod.Post, "/reports/messages", new { code, text = More, formToken = await TokenAsync() });
        Assert.True(answered.Status == HttpStatusCode.Accepted, answered.Body);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/reports", new { typeId = type, summary = Words, formToken = "bad" })).Status); // a refusal says no more

        // The control: the capture does hold these calls' lines.
        Assert.Contains(logs.Lines, l => l.Contains(RelationsSupport.Base + "/reports", StringComparison.Ordinal));
        foreach (var secret in new[] { Address, Browser, "log-probe", code, code.Replace("-", string.Empty, StringComparison.Ordinal) })
        {
            Assert.DoesNotContain(logs.Lines, l => l.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }

        files.Delete(recursive: true);
    }

    private sealed class Capture : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(Capture owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    owner.Lines.Enqueue($"{category}: {formatter(state, exception)} {exception}");
                }
            }
        }
    }
}
