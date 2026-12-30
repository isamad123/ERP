#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Security;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Erp.IntegrationTests.Attendance;

/// <summary>
/// The PIN at the shared check-in screen (slice G21, CR-241, R-3403 to R-3409; FR-HRM-ATT-01) through the real API, access engine and PostgreSQL, in a customer of its own whose host's every log line is kept: off changes
/// nothing; the changeover; one answer for everything that does not fit; the pause per person and screen; start codes; what HR sees; and that a PIN or a code is found nowhere.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class KioskPinTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Base = "/api/hrm/attendance";
    private const string Refused = "errors.hrm.attendance.kiosk_refused";
    private const string GoodPin = "739154";
    private const string OtherPin = "280463";
    private static readonly ConcurrentQueue<string> Lines = new();
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "kpn", services: services =>
        {
            services.AddSingleton<ILoggerProvider>(new Capture());
            services.AddSingleton<ISlowHashes>(p => new CountedHashes(new SlowHashes(p.GetRequiredService<IPasswordHasher>())));
            services.PostConfigure<LoggerFilterOptions>(o => { o.Rules.Clear(); o.MinLevel = LogLevel.Debug; });
        });
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class Capture : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception) + exception);
    }

    // ------------------------------------------------------------------ material

    private sealed record Rig(Guid Company, (Guid OrgUnit, Guid Branch) Place, Guid Hr, Guid Station, Guid OtherStation);

    private sealed record Worker(Guid User, Guid Employment, string Number);

    private static string Title(Answer a) => a.Json.GetProperty("title").GetString()!;

    /// <summary>What a person at the screen can see of an answer: the status and everything in it but the request's own trace id.</summary>
    private static string Seen(Answer a)
    {
        var body = JsonNode.Parse(a.Body)!.AsObject();
        body.Remove("traceId");
        return (int)a.Status + body.ToJsonString();
    }

    private async Task<Rig> RigAsync(int? changeover = null)
    {
        var company = await _h.CompanyAsync(Ct);
        var rig = new Rig(company, await _h.PlaceAsync(company, Ct), await _h.UserAsync(Ct, null, "hr_admin"), await StationAsync(company), await StationAsync(company));
        if (changeover is { } days)
        {
            await SetAsync(company, "hrm.att.kiosk_wrong_limit", 100); // the screen's own limit (X1) has its own tests
            await SetAsync(company, "hrm.att.kiosk_pin_changeover_days", days);
            await SetAsync(company, "hrm.att.kiosk_pin_enabled", true);
        }

        return rig;
    }

    private async Task<Guid> StationAsync(Guid company)
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, ["hrm.attendance.kiosk"]), company, _h.Today.AddDays(-1), null, Ct);
        return user;
    }

    private async Task SetAsync(Guid company, string key, object value)
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var set = await _h.PutAsync(admin, "/api/cfg/settings/" + key, new { layer = "company", scopeId = company, value, reason = "test" }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body); // at once, off included: nobody has to approve it (R-3407)
    }

    private async Task<Worker> WorkerAsync(Rig r, bool number = true, bool signsIn = true)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var hired = await _h.PostAsync(r.Hr, "/api/hrm/employments", new
        {
            personId = person, companyId = r.Company, employeeType = "permanent", joiningDate = _h.Today.AddDays(-90).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            assignment = new { orgUnitId = r.Place.OrgUnit, branchId = r.Place.Branch, title = "Officer" },
        }, Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        var employment = hired.Json.GetProperty("id").GetGuid();
        var user = await _h.UserAsync(Ct, null, "employee");
        if (signsIn)
        {
            Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(r.Hr, $"/api/hrm/employments/{employment}/user", new { userId = user, rowVersion = hired.Json.GetProperty("rowVersion").GetInt64() }, Ct)).Status);
        }

        var badge = "K" + Random.Shared.NextInt64(1_000_000_000, 9_999_999_999).ToString(CultureInfo.InvariantCulture);
        if (number)
        {
            await _h.RowAsync("hrm.device_user_maps", r.Company, new Dictionary<string, object?>
            {
                ["employment_id"] = employment, ["device_user_no"] = badge, ["device_id"] = null, ["valid_from"] = _h.Today.AddDays(-10), ["valid_to"] = null, ["consent_at"] = null,
            }, Ct);
        }

        return new Worker(user, employment, badge);
    }

    private Task<Answer> PunchAsync(Rig r, string number, string? pin = null, Guid? station = null, string? key = null) =>
        _h.PostAsync(station ?? r.Station, $"{Base}/kiosk/punch", new { companyId = r.Company, badgeNo = number, pin, direction = "in", idempotencyKey = key ?? Guid.NewGuid().ToString("N") }, Ct);

    private Task<Answer> ChooseAsync(Rig r, Worker w, string pin) => _h.PostAsync(w.User, $"{Base}/my-kiosk-pin", new { companyId = r.Company, pin }, Ct);

    private Task<Answer> ChooseWithCodeAsync(Rig r, string number, string code, string pin) => _h.PostAsync(r.Station, $"{Base}/kiosk/pin", new { companyId = r.Company, badgeNo = number, startCode = code, pin }, Ct);

    private async Task<Worker> WithPinAsync(Rig r, string pin = GoodPin)
    {
        var worker = await WorkerAsync(r);
        var chosen = await ChooseAsync(r, worker, pin);
        Assert.True(chosen.Status == HttpStatusCode.OK, chosen.Body);
        return worker;
    }

    private async Task<string> CodeAsync(Rig r, Worker w)
    {
        var given = await _h.PostAsync(r.Hr, $"{Base}/kiosk-pins/start-codes", new { employmentIds = new[] { w.Employment } }, Ct);
        Assert.True(given.Status == HttpStatusCode.OK, given.Body);
        return given.Json.GetProperty("codes")[0].GetProperty("code").GetString()!;
    }

    private Task<long> PunchesAsync(Worker w) => _h.ScalarAsync<long>("select count(*) from hrm.attendance_events where employment_id = $1", Ct, w.Employment);

    private Task<long> EventsAsync(string type, Worker w) => _h.ScalarAsync<long>("select count(*) from aud.security_events where event_type = $1 and subject = $2", Ct, type, $"hrm.employment:{w.Employment}");

    private Task<long> NoticesAsync(string type, Worker w) => _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = $1 and aggregate_id = $2 and payload->>'employee_user_id' = $3", Ct, type, w.Employment, w.User.ToString());

    // ------------------------------------------------------------------ off, on, off (R-3407)

    [Fact]
    public async Task FR_HRM_ATT_01_G21_a_company_that_does_not_switch_it_on_sees_the_screen_of_today()
    {
        var r = await RigAsync();
        var worker = await WorkerAsync(r);
        Assert.Equal("off", (await _h.GetAsync(r.Station, $"{Base}/kiosk?companyId={r.Company}", Ct)).Json.GetProperty("pin").GetString());

        var punch = await PunchAsync(r, worker.Number, "whatever"); // a PIN nobody asked for changes nothing
        Assert.True(punch.Status == HttpStatusCode.Created, punch.Body);
        Assert.Equal(["firstName", "punch"], punch.Json.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var unknown = await PunchAsync(r, "NOPE");
        Assert.Equal((HttpStatusCode.NotFound, "errors.hrm.attendance.badge_unknown"), (unknown.Status, Title(unknown)));

        Assert.False((await _h.GetAsync(worker.User, $"{Base}/my-kiosk-pin?companyId={r.Company}", Ct)).Json.GetProperty("applies").GetBoolean());
        Assert.Equal("errors.hrm.attendance.kiosk_pin_off", Title(await ChooseAsync(r, worker, GoodPin)));
        Assert.Equal("errors.hrm.attendance.kiosk_pin_off", Title(await ChooseWithCodeAsync(r, worker.Number, "12345678", GoodPin)));
        var given = await _h.PostAsync(r.Hr, $"{Base}/kiosk-pins/start-codes", new { employmentIds = new[] { worker.Employment } }, Ct);
        Assert.Equal((0, "errors.hrm.attendance.kiosk_pin_off"), (given.Json.GetProperty("codes").GetArrayLength(), given.Json.GetProperty("refused")[0].GetProperty("error").GetString()));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.kiosk_pins where employment_id = $1", Ct, worker.Employment));
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_the_changeover_takes_people_without_a_PIN_by_their_number_and_tells_them_the_day()
    {
        var r = await RigAsync(14);
        var (careful, late) = (await WithPinAsync(r), await WorkerAsync(r));
        var state = await _h.GetAsync(r.Station, $"{Base}/kiosk?companyId={r.Company}", Ct);
        Assert.Equal("changeover", state.Json.GetProperty("pin").GetString());
        var day = state.Json.GetProperty("pinNeededFrom").GetString()!;
        Assert.Equal(await _h.ScalarAsync<string>("select to_char(($1::timestamptz at time zone 'Asia/Karachi')::date + 14, 'YYYY-MM-DD')", Ct, _h.Clock.UtcNow), day);
        Web.WebAnswers.Same("kiosk-rule", state.Json, "pin");

        // Without a PIN: taken as before, and told. With one: the number alone is not enough any more.
        var told = await PunchAsync(r, late.Number);
        Assert.True(told.Status == HttpStatusCode.Created, told.Body);
        Assert.Equal(day, told.Json.GetProperty("pinNeededFrom").GetString());
        Web.WebAnswers.Same("kiosk-punch-no-pin", told.Json, "direction", "source", "status");
        Assert.Equal(Refused, Title(await PunchAsync(r, careful.Number)));
        var good = await PunchAsync(r, careful.Number, GoodPin);
        Assert.True(good.Status == HttpStatusCode.Created, good.Body);
        Assert.False(good.Json.TryGetProperty("pinNeededFrom", out _));
        Assert.Equal(Refused, Title(await PunchAsync(r, late.Number, GoodPin))); // somebody without a PIN who types one is told nothing

        // The person's own page says the same day beforehand.
        var own = await _h.GetAsync(late.User, $"{Base}/my-kiosk-pin?companyId={r.Company}", Ct);
        Assert.Equal((true, false, false, day), (own.Json.GetProperty("applies").GetBoolean(), own.Json.GetProperty("hasPin").GetBoolean(), own.Json.GetProperty("needed").GetBoolean(), own.Json.GetProperty("neededFrom").GetString()));
        Web.WebAnswers.Same("own-pin-none", own.Json);
        Web.WebAnswers.Same("own-pin-set", (await _h.GetAsync(careful.User, $"{Base}/my-kiosk-pin?companyId={r.Company}", Ct)).Json);

        // On the day: everybody needs one. The missing PIN is asked for before anything is looked up, so it says nothing about the number.
        _h.Clock.Advance(TimeSpan.FromDays(14));
        Assert.Equal("required", (await _h.GetAsync(r.Station, $"{Base}/kiosk?companyId={r.Company}", Ct)).Json.GetProperty("pin").GetString());
        var missing = await PunchAsync(r, late.Number);
        Assert.Equal((HttpStatusCode.BadRequest, "errors.hrm.attendance.kiosk_pin_required"), (missing.Status, Title(missing)));
        Assert.Equal(Seen(missing), Seen(await PunchAsync(r, "NOPE")));
        Assert.True((await _h.GetAsync(late.User, $"{Base}/my-kiosk-pin?companyId={r.Company}", Ct)).Json.GetProperty("needed").GetBoolean());
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, careful.Number, GoodPin)).Status);

        // And they are not left outside: a start code from HR, a PIN at the same screen, a check-in.
        Assert.Equal(HttpStatusCode.OK, (await ChooseWithCodeAsync(r, late.Number, await CodeAsync(r, late), OtherPin)).Status);
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, late.Number, OtherPin)).Status);

        // Off at once; the PINs are kept, and switching on again begins a new changeover.
        await SetAsync(r.Company, "hrm.att.kiosk_pin_enabled", false);
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, careful.Number)).Status);
        _h.Clock.Advance(TimeSpan.FromDays(30));
        await SetAsync(r.Company, "hrm.att.kiosk_pin_enabled", true);
        Assert.Equal("changeover", (await _h.GetAsync(r.Station, $"{Base}/kiosk?companyId={r.Company}", Ct)).Json.GetProperty("pin").GetString());
        Assert.Equal(Refused, Title(await PunchAsync(r, careful.Number)));
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, careful.Number, GoodPin)).Status);
    }

    // ------------------------------------------------------------------ one answer, and the pause (R-3406)

    [Fact]
    public async Task FR_HRM_ATT_01_G21_everything_that_does_not_fit_gets_one_answer()
    {
        var r = await RigAsync(0);
        await SetAsync(r.Company, "hrm.att.kiosk_pin_wrong_limit", 3);
        var (known, none, gone, paused, waiting) = (await WithPinAsync(r), await WorkerAsync(r), await WithPinAsync(r), await WithPinAsync(r), await WorkerAsync(r));
        await _h.ExecAsync("update hrm.employments set status = 'separated' where id = $1", Ct, gone.Employment);
        var code = await CodeAsync(r, waiting);

        var expected = Seen(await PunchAsync(r, "NOPE", GoodPin));
        Assert.Contains(Refused, expected, StringComparison.Ordinal);
        Assert.Equal(expected, Seen(await PunchAsync(r, known.Number, OtherPin)));
        Assert.Equal(expected, Seen(await PunchAsync(r, none.Number, GoodPin)));
        Assert.Equal(expected, Seen(await PunchAsync(r, gone.Number, GoodPin)));
        Assert.Equal(expected, Seen(await PunchAsync(r, waiting.Number, code))); // a start code registers no time
        Assert.Equal(expected, Seen(await PunchAsync(r, known.Number, new string('7', 5000))));
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(expected, Seen(await PunchAsync(r, paused.Number, OtherPin)));
        }

        Assert.Equal(expected, Seen(await PunchAsync(r, paused.Number, GoodPin))); // the right PIN of a paused number
        Assert.Equal(expected, Seen(await ChooseWithCodeAsync(r, "NOPE", code, GoodPin)));
        Assert.Equal(expected, Seen(await ChooseWithCodeAsync(r, known.Number, code, OtherPin)));
        Assert.Equal(expected, Seen(await ChooseWithCodeAsync(r, waiting.Number, code == "00000000" ? "00000001" : "00000000", GoodPin)));
        Assert.Equal(0L, await PunchesAsync(none) + await PunchesAsync(gone) + await PunchesAsync(paused) + await PunchesAsync(waiting) + await PunchesAsync(known));
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_wrong_PINs_pause_one_person_at_one_screen_for_a_while_and_a_new_PIN_ends_it()
    {
        var r = await RigAsync(0);
        await SetAsync(r.Company, "hrm.att.kiosk_pin_wrong_limit", 3);
        await SetAsync(r.Company, "hrm.att.kiosk_pin_pause_minutes", 10);
        var (victim, colleague) = (await WithPinAsync(r), await WithPinAsync(r, OtherPin));

        // The right PIN clears the person's count.
        Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, victim.Number, OtherPin)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, victim.Number, OtherPin)).Status);
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, victim.Number, GoodPin)).Status);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, victim.Number, OtherPin)).Status);
        }

        // Stopped here, the right PIN too; nobody else, and no other screen. Told once.
        Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, victim.Number, GoodPin)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, victim.Number, OtherPin)).Status);
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, colleague.Number, OtherPin)).Status);
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, victim.Number, GoodPin, r.OtherStation)).Status);
        Assert.Equal((1L, 1L), (await EventsAsync("hrm.kiosk_pin.paused", victim), await NoticesAsync("hrm.kiosk_pin.paused", victim)));
        Assert.Equal("warning", await _h.ScalarAsync<string>("select severity from aud.security_events where event_type = 'hrm.kiosk_pin.paused' and subject = $1", Ct, $"hrm.employment:{victim.Employment}"));
        var known = await _h.ScalarAsync<string>("select details::text from aud.security_events where event_type = 'hrm.kiosk_pin.paused' and subject = $1", Ct, $"hrm.employment:{victim.Employment}");
        Assert.DoesNotContain(victim.Number, known, StringComparison.Ordinal);

        // Tries during the pause do not lengthen it.
        _h.Clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, victim.Number, OtherPin)).Status);
        _h.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, victim.Number, GoodPin)).Status);

        // Stopped again: a new PIN chosen on the own page works at once.
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, victim.Number, OtherPin)).Status);
        }

        Assert.Equal(HttpStatusCode.OK, (await ChooseAsync(r, victim, "905172")).Status);
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, victim.Number, "905172")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, victim.Number, GoodPin)).Status);
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_wrong_PINs_count_for_the_screen_and_a_forgotten_one_counts_for_nobody()
    {
        var r = await RigAsync(14);
        await SetAsync(r.Company, "hrm.att.kiosk_wrong_limit", 5);
        await SetAsync(r.Company, "hrm.att.kiosk_pin_wrong_limit", 3);
        var worker = await WithPinAsync(r);
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, worker.Number)).Status); // in the changeover, the number alone: no guess at the PIN
        }

        Assert.Equal(0L, await EventsAsync("hrm.kiosk_pin.paused", worker));
        Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, worker.Number, OtherPin)).Status); // the fifth at this screen
        var stopped = await PunchAsync(r, worker.Number, GoodPin);
        Assert.Equal((HttpStatusCode.TooManyRequests, "errors.hrm.attendance.kiosk_paused"), (stopped.Status, Title(stopped)));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await ChooseWithCodeAsync(r, worker.Number, "12345678", OtherPin)).Status);
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, worker.Number, GoodPin, r.OtherStation)).Status);
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_PINs_typed_at_the_same_time_are_counted_one_by_one()
    {
        var r = await RigAsync(0);
        await SetAsync(r.Company, "hrm.att.kiosk_pin_wrong_limit", 3);
        var worker = await WithPinAsync(r);
        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => PunchAsync(r, worker.Number, (100_000 + (i * 7919)).ToString(CultureInfo.InvariantCulture))));
        Assert.All(answers, a => Assert.Equal(HttpStatusCode.NotFound, a.Status));
        Assert.Equal(1L, await EventsAsync("hrm.kiosk_pin.paused", worker));
        Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, worker.Number, GoodPin)).Status);
    }

    // ------------------------------------------------------------------ choosing (R-3403, R-3405)

    [Fact]
    public async Task FR_HRM_ATT_01_G21_the_person_chooses_the_PIN_and_easy_ones_are_refused()
    {
        var r = await RigAsync(14);
        var worker = await WorkerAsync(r);
        var number = worker.Number[1..]; // K1234567890: the digits of the person's own number
        foreach (var (pin, error) in new[]
        {
            ("", "kiosk_pin_invalid"), ("12a456", "kiosk_pin_invalid"), ("٧٣٩١٥٤", "kiosk_pin_invalid"), ("7391547391547", "kiosk_pin_invalid"), ("73915", "kiosk_pin_short"), ("777777", "kiosk_pin_easy"),
            ("234567", "kiosk_pin_easy"), ("321098", "kiosk_pin_easy"), ("121212", "kiosk_pin_easy"), ("739739", "kiosk_pin_easy"), (number, "kiosk_pin_easy"),
        })
        {
            var refused = await ChooseAsync(r, worker, pin);
            Assert.Equal((HttpStatusCode.BadRequest, "errors.hrm.attendance." + error, 6), (refused.Status, Title(refused), refused.Json.GetProperty("shortest").GetInt32()));
        }

        Assert.Equal(HttpStatusCode.OK, (await ChooseAsync(r, worker, GoodPin)).Status);
        Assert.Equal(1L, await EventsAsync("hrm.kiosk_pin.chosen", worker));

        // A longer minimum counts for PINs chosen from then on.
        await SetAsync(r.Company, "hrm.att.kiosk_pin_min_length", 8);
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, worker.Number, GoodPin)).Status);
        Assert.Equal("errors.hrm.attendance.kiosk_pin_short", Title(await ChooseAsync(r, worker, OtherPin)));

        // Only one's own: the person comes from the token, and somebody without a number has nothing to choose.
        var without = await WorkerAsync(r, number: false);
        var stranger = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal("errors.hrm.attendance.kiosk_pin_no_number", Title(await ChooseAsync(r, without, "73915486")));
        Assert.Equal("errors.hrm.attendance.no_employment", Title(await _h.PostAsync(stranger, $"{Base}/my-kiosk-pin", new { companyId = r.Company, pin = "73915486", employmentId = worker.Employment }, Ct)));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.Station, $"{Base}/my-kiosk-pin", new { companyId = r.Company, pin = "73915486" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, worker.Number, GoodPin)).Status);
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_a_start_code_ends_the_old_PIN_works_once_and_for_seven_days()
    {
        var r = await RigAsync(0);
        var worker = await WithPinAsync(r);
        var first = await CodeAsync(r, worker);
        Assert.Matches("^[0-9]{8}$", first);
        Assert.Equal((1L, 1L), (await EventsAsync("hrm.kiosk_pin.start_code", worker), await NoticesAsync("hrm.kiosk_pin.start_code", worker)));
        Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, worker.Number, GoodPin)).Status);

        // The new PIN is judged first, by what was typed alone, and a refused one does not use up the code. A newer code ends the older one.
        Assert.Equal("errors.hrm.attendance.kiosk_pin_easy", Title(await ChooseWithCodeAsync(r, worker.Number, first, "111111")));
        Assert.Equal("errors.hrm.attendance.kiosk_pin_easy", Title(await ChooseWithCodeAsync(r, "NOPE", first, "111111")));
        var code = await CodeAsync(r, worker);
        Assert.Equal(Refused, Title(await ChooseWithCodeAsync(r, worker.Number, first, OtherPin)));
        var chosen = await ChooseWithCodeAsync(r, worker.Number, code[..4] + " " + code[4..], OtherPin);
        Assert.True(chosen.Status == HttpStatusCode.OK, chosen.Body);
        Assert.Equal(["chosen"], chosen.Json.EnumerateObject().Select(p => p.Name)); // no name, no time
        Assert.Equal(0L, await PunchesAsync(worker));
        Assert.Equal(Refused, Title(await ChooseWithCodeAsync(r, worker.Number, code, GoodPin)));
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, worker.Number, OtherPin)).Status);

        var late = await WorkerAsync(r);
        var old = await CodeAsync(r, late);
        _h.Clock.Advance(TimeSpan.FromDays(7));
        Assert.Equal(Refused, Title(await ChooseWithCodeAsync(r, late.Number, old, OtherPin)));
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_two_screens_make_one_PIN_of_one_start_code()
    {
        var r = await RigAsync(0);
        var worker = await WorkerAsync(r);
        var code = await CodeAsync(r, worker);
        var answers = await Task.WhenAll(new[] { (r.Station, GoodPin), (r.OtherStation, OtherPin) }.Select(s =>
            _h.PostAsync(s.Item1, $"{Base}/kiosk/pin", new { companyId = r.Company, badgeNo = worker.Number, startCode = code, pin = s.Item2 }, Ct)));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.NotFound], answers.Select(a => a.Status).Order());
    }

    // ------------------------------------------------------------------ HR (R-3408)

    [Fact]
    public async Task FR_HRM_ATT_01_G21_HR_sees_who_has_none_and_gives_codes_to_many_but_not_to_itself()
    {
        var r = await RigAsync(14);
        var (has, waits, none, elsewhere) = (await WithPinAsync(r), await WorkerAsync(r), await WorkerAsync(r), await WorkerAsync(await RigAsync(14)));
        await CodeAsync(r, waits);
        var hrPerson = await WorkerAsync(r, signsIn: false);
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, hrPerson.Employment, r.Hr);

        var list = await _h.GetAsync(r.Hr, $"{Base}/kiosk-pins?companyId={r.Company}", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        var counts = list.Json.GetProperty("counts");
        Assert.Equal((1, 1, 2), (counts.GetProperty("set").GetInt32(), counts.GetProperty("waiting").GetInt32(), counts.GetProperty("none").GetInt32()));
        var items = list.Json.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("employmentId").GetGuid());
        Assert.Equal(("set", "waiting", "none"), (items[has.Employment].GetProperty("state").GetString(), items[waits.Employment].GetProperty("state").GetString(), items[none.Employment].GetProperty("state").GetString()));
        Assert.True(items[hrPerson.Employment].GetProperty("isOwn").GetBoolean());
        Assert.Equal(["chosenAt", "codeUntil", "employeeNo", "employmentId", "isOwn", "numbers", "state"], items[has.Employment].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Web.WebAnswers.Same("kiosk-pins", list.Json, "state", "pin");
        var searched = await _h.GetAsync(r.Hr, $"{Base}/kiosk-pins?companyId={r.Company}&state=none&search={none.Number[1..]}", Ct);
        Assert.Equal((1, none.Employment), (searched.Json.GetProperty("total").GetInt32(), searched.Json.GetProperty("items")[0].GetProperty("employmentId").GetGuid()));
        Assert.Equal(0, (await _h.GetAsync(r.Hr, $"{Base}/kiosk-pins?companyId={r.Company}&search=%25", Ct)).Json.GetProperty("total").GetInt32());

        var given = await _h.PostAsync(r.Hr, $"{Base}/kiosk-pins/start-codes", new { employmentIds = new[] { none.Employment, hrPerson.Employment, Guid.NewGuid() } }, Ct);
        Assert.Equal(none.Employment, Assert.Single(given.Json.GetProperty("codes").EnumerateArray()).GetProperty("employmentId").GetGuid());
        Assert.Equal(["errors.hrm.attendance.kiosk_pin_own_code", "errors.hrm.attendance.kiosk_pin_unknown"], given.Json.GetProperty("refused").EnumerateArray().Select(x => x.GetProperty("error").GetString()).Order(StringComparer.Ordinal));
        Assert.Equal("errors.hrm.attendance.kiosk_pin_nobody", Title(await _h.PostAsync(r.Hr, $"{Base}/kiosk-pins/start-codes", new { employmentIds = Array.Empty<Guid>() }, Ct)));
        Assert.Equal("errors.hrm.attendance.kiosk_pin_nobody", Title(await _h.PostAsync(r.Hr, $"{Base}/kiosk-pins/start-codes", new { employmentIds = Enumerable.Range(0, 201).Select(_ => Guid.NewGuid()) }, Ct)));

        // The right is asked for the company and the person; the shipped auditor, a manager and the screen have none.
        var one = await _h.UserAsync(Ct);
        await _h.AssignAsync(one, await _h.RoleAsync(Ct, ["hrm.kiosk_pins.manage", "hrm.employments.read"]), r.Company, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(one, $"{Base}/kiosk-pins?companyId={r.Company}", Ct)).Status);
        var company = await _h.ScalarAsync<Guid>("select company_id from hrm.employments where id = $1", Ct, elsewhere.Employment);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(one, $"{Base}/kiosk-pins?companyId={company}", Ct)).Status);
        var outside = await _h.PostAsync(one, $"{Base}/kiosk-pins/start-codes", new { employmentIds = new[] { elsewhere.Employment } }, Ct);
        var nobody = await _h.PostAsync(one, $"{Base}/kiosk-pins/start-codes", new { employmentIds = new[] { Guid.NewGuid() } }, Ct);
        Assert.Equal((HttpStatusCode.NotFound, "errors.hrm.attendance.kiosk_pin_unknown"), (outside.Status, Title(outside)));
        Assert.Equal((nobody.Status, Title(nobody)), (outside.Status, Title(outside)));
        foreach (var other in new[] { await _h.UserAsync(Ct, null, "auditor"), await _h.UserAsync(Ct, null, "line_manager"), r.Station, has.User })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(other, $"{Base}/kiosk-pins?companyId={r.Company}", Ct)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(other, $"{Base}/kiosk-pins/start-codes", new { employmentIds = new[] { has.Employment } }, Ct)).Status);
        }

        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, has.Number, GoodPin)).Status);
    }

    // ------------------------------------------------------------------ the secret (R-3404, R-3409)

    [Fact]
    public async Task FR_HRM_ATT_01_G21_a_PIN_and_a_start_code_are_found_nowhere()
    {
        var r = await RigAsync(0);
        const string pin = "4826159370"; // ten digits, so that nothing matches it by chance
        const string wrong = "9173640285";
        var worker = await WithPinAsync(r, pin);
        await PunchAsync(r, worker.Number, pin);
        for (var i = 0; i < 6; i++)
        {
            await PunchAsync(r, worker.Number, wrong);
        }

        var waiting = await WorkerAsync(r);
        var code = await CodeAsync(r, waiting);
        var codes = await _h.PostAsync(r.Hr, $"{Base}/kiosk-pins/start-codes", new { employmentIds = new[] { waiting.Employment, worker.Employment } }, Ct);
        Web.WebAnswers.Same("kiosk-start-codes", codes.Json);
        string[] secrets = [pin, wrong, code, .. codes.Json.GetProperty("codes").EnumerateArray().Select(c => c.GetProperty("code").GetString()!)];

        await using var owner = await _h.OwnerAsync(null, Ct);
        foreach (var table in new[] { "hrm.kiosk_pins", "hrm.public_rate_windows", "hrm.outbox_messages", "hrm.attendance_events", "aud.change_log", "aud.security_events", "aud.access_log", "ntf.in_app_items", "ntf.outbound_messages" })
        {
            Assert.All(secrets, s => Assert.Equal(0L, AccessHarness.ScalarAsync<long>(owner, $"select count(*) from {table} t where position($1 in t::text) > 0 or position(encode(convert_to($1, 'UTF8'), 'hex') in t::text) > 0", Ct, s).GetAwaiter().GetResult()));
        }

        Assert.NotEmpty(Lines);
        Assert.All(secrets, s => Assert.DoesNotContain(Lines, line => line.Contains(s, StringComparison.Ordinal)));

        // Slow, and bound to the customer's key and the person: the same PIN of two people is kept as two values, and a row copied to somebody else does not open.
        var (one, two) = (await WithPinAsync(r, pin), await WithPinAsync(r, OtherPin));
        Assert.StartsWith("$argon2id$", await _h.ScalarAsync<string>("select pin_hash from hrm.kiosk_pins where employment_id = $1", Ct, one.Employment), StringComparison.Ordinal);
        await _h.ExecAsync("update hrm.kiosk_pins set pin_hash = (select pin_hash from hrm.kiosk_pins where employment_id = $1) where employment_id = $2", Ct, one.Employment, two.Employment);
        Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, two.Number, pin)).Status);
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, one.Number, pin)).Status);
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_a_lost_answer_sent_again_with_the_PIN_records_one_check_in()
    {
        var r = await RigAsync(0);
        var worker = await WithPinAsync(r);
        var key = Guid.NewGuid().ToString("N");
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, worker.Number, GoodPin, key: key)).Status);
        var again = await PunchAsync(r, worker.Number, GoodPin, key: key);
        Assert.Equal("already_received", again.Json.GetProperty("punch").GetProperty("status").GetString());
        Assert.Equal(1L, await PunchesAsync(worker));
    }
}
