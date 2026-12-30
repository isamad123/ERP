#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Recruitment;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Security;
using Erp.Kernel.Infrastructure.Jobs;
using Erp.Kernel.Infrastructure.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Attendance;

/// <summary>The repairs of the review of G21 (`docs/reviews/G21-review.md`, R-3827 to R-3835), and the faults it put in on purpose that no test had noticed (R-3833).</summary>
public sealed partial class KioskPinTests
{
    /// <summary>Counts how often a secret was really worked through; everything else is the product's own.</summary>
    private sealed class CountedHashes(ISlowHashes inner) : ISlowHashes
    {
        private static int _compared;

        public static int Compared => Volatile.Read(ref _compared);

        public string Algorithm => inner.Algorithm;

        public string Hash(string secret) => inner.Hash(secret);

        public bool Matches(string secret, string? storedHash, string? algorithm)
        {
            Interlocked.Increment(ref _compared);
            return inner.Matches(secret, storedHash, algorithm);
        }
    }

    // ------------------------------------------------------------------ a start code (R-3827, R-3828, R-3829)

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3827_whoever_gave_a_code_cannot_use_it_and_the_person_hears_of_a_PIN_chosen_at_a_screen()
    {
        var r = await RigAsync(0);
        await _h.AssignAsync(r.Hr, await _h.RoleAsync(Ct, ["hrm.attendance.kiosk"]), r.Company, _h.Today.AddDays(-1), null, Ct); // HR's own session opens the screen
        var worker = await WorkerAsync(r);
        var code = await CodeAsync(r, worker);
        Task<Answer> UseAsync(Guid station, string typed) => _h.PostAsync(station, $"{Base}/kiosk/pin", new { companyId = r.Company, badgeNo = worker.Number, startCode = typed, pin = GoodPin }, Ct);

        var own = await UseAsync(r.Hr, code);
        Assert.Equal(Seen(await UseAsync(r.Hr, code == "00000000" ? "00000001" : "00000000")), Seen(own)); // told no more than anybody else
        Assert.Equal((HttpStatusCode.NotFound, Refused), (own.Status, Title(own)));
        Assert.Equal((0L, 0L), (await EventsAsync("hrm.kiosk_pin.chosen", worker), await NoticesAsync("hrm.kiosk_pin.chosen", worker)));

        Assert.Equal(HttpStatusCode.OK, (await UseAsync(r.Station, code)).Status);
        Assert.Equal((1L, 1L), (await EventsAsync("hrm.kiosk_pin.chosen", worker), await NoticesAsync("hrm.kiosk_pin.chosen", worker)));
        Assert.Equal(HttpStatusCode.OK, (await ChooseAsync(r, worker, OtherPin)).Status); // on the own page: nothing to tell
        Assert.Equal((2L, 1L), (await EventsAsync("hrm.kiosk_pin.chosen", worker), await NoticesAsync("hrm.kiosk_pin.chosen", worker)));

        var catalog = _h.App.Services.GetRequiredService<NotificationCatalog>().All.ToDictionary(e => e.Code, e => e.Mandatory, StringComparer.Ordinal);
        Assert.True(catalog["hrm.kiosk_pin.start_code"]);
        Assert.True(catalog["hrm.kiosk_pin.chosen"]);
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3828_a_start_code_never_makes_the_number_alone_enough_again()
    {
        var r = await RigAsync(14);
        var (had, never) = (await WithPinAsync(r), await WorkerAsync(r));
        await CodeAsync(r, had);
        await CodeAsync(r, never);
        Assert.Equal(Refused, Title(await PunchAsync(r, had.Number)));
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, never.Number)).Status); // never had one: the changeover goes on
        var own = (await _h.GetAsync(had.User, $"{Base}/my-kiosk-pin?companyId={r.Company}", Ct)).Json;
        Assert.Equal((false, true, JsonValueKind.Null, JsonValueKind.Null), (own.GetProperty("hasPin").GetBoolean(), own.GetProperty("needed").GetBoolean(), own.GetProperty("neededFrom").ValueKind, own.GetProperty("chosenAt").ValueKind));

        _h.Clock.Advance(TimeSpan.FromDays(8)); // the code has ended, the changeover has not
        Assert.Equal(Refused, Title(await PunchAsync(r, had.Number)));
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, never.Number)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ChooseAsync(r, had, OtherPin)).Status);
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, had.Number, OtherPin)).Status);
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3829_codes_for_many_wait_for_everybody_before_the_first_one_is_written()
    {
        var r = await RigAsync(14);
        List<Worker> many = [await WorkerAsync(r), await WorkerAsync(r), await WorkerAsync(r), await WorkerAsync(r)];
        many = [.. many.OrderBy(w => w.Employment)];
        var beside = await WorkerAsync(r);
        await using var holder = await _h.OwnerAsync(null, Ct);
        await using (await HoldAsync(holder, many[^1]))
        {
            // Somebody of the list is choosing a PIN at this moment. HR's call waits for that person and holds nothing that others need: a PIN chosen beside it is saved.
            var codes = _h.PostAsync(r.Hr, $"{Base}/kiosk-pins/start-codes", new { employmentIds = many.Select(w => w.Employment) }, Ct);
            await WaitingAsync(holder);
            var saved = await ChooseAsync(r, beside, GoodPin).WaitAsync(TimeSpan.FromMinutes(1), Ct); // the minute only ends a test that would hang
            Assert.Equal(HttpStatusCode.OK, saved.Status);
            Assert.False(codes.IsCompleted);
            await LetGoAsync(holder);
            var given = await codes;
            Assert.True(given.Status == HttpStatusCode.OK, given.Body);
            Assert.Equal(4, given.Json.GetProperty("codes").GetArrayLength());
        }

        // And as it happens: many codes while these people save a PIN. Nobody gets a server error.
        var answers = await Task.WhenAll(many.Select(w => ChooseAsync(r, w, OtherPin)).Append(_h.PostAsync(r.Hr, $"{Base}/kiosk-pins/start-codes", new { employmentIds = many.Select(w => w.Employment) }, Ct)));
        Assert.All(answers, a => Assert.True(a.Status == HttpStatusCode.OK, a.Body));
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3833_changes_to_one_persons_PIN_follow_each_other()
    {
        var r = await RigAsync(14);
        var worker = await WorkerAsync(r);
        await using var holder = await _h.OwnerAsync(null, Ct);
        await using (await HoldAsync(holder, worker))
        {
            var chosen = ChooseAsync(r, worker, GoodPin);
            await WaitingAsync(holder);
            Assert.False(chosen.IsCompleted);
            Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.kiosk_pins where employment_id = $1", Ct, worker.Employment));
            await LetGoAsync(holder);
            Assert.Equal(HttpStatusCode.OK, (await chosen).Status);
        }
    }

    private static async Task<Unlock> HoldAsync(NpgsqlConnection holder, Worker worker)
    {
        await using var hold = new NpgsqlCommand("select pg_advisory_lock(hashtextextended('hrm.kiosk_pin:' || $1::text, 0))", holder) { Parameters = { new() { Value = worker.Employment } } };
        await hold.ExecuteNonQueryAsync(Ct);
        return new Unlock(holder);
    }

    private static async Task LetGoAsync(NpgsqlConnection holder)
    {
        await using var free = new NpgsqlCommand("select pg_advisory_unlock_all()", holder);
        await free.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private sealed class Unlock(NpgsqlConnection holder) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await LetGoAsync(holder);
    }

    /// <summary>Until a call of the product stands waiting for the lock that <paramref name="holder"/> holds.</summary>
    private static async Task WaitingAsync(NpgsqlConnection holder)
    {
        await using var waits = new NpgsqlCommand("""
            select exists (select 1 from pg_locks w join pg_locks h using (locktype, database, classid, objid, objsubid) where w.locktype = 'advisory' and not w.granted and h.granted and h.pid = pg_backend_pid())
            """, holder);
        for (var look = 0; !(bool)(await waits.ExecuteScalarAsync(Ct))!; look++)
        {
            Assert.True(look < 3_000, "no call waits for the lock"); // only ends a test that would hang
            await Task.Delay(20, Ct);
        }
    }

    // ------------------------------------------------------------------ the screen's own limit (R-3830)

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3830_one_forgetful_person_never_stops_the_screen_and_ten_numbers_with_wrong_PINs_do()
    {
        var r = await RigAsync(0);
        await SetAsync(r.Company, "hrm.att.kiosk_wrong_limit", 10);
        var (forgetful, colleague) = (await WithPinAsync(r), await WithPinAsync(r, OtherPin));
        for (var i = 0; i < 20; i++)
        {
            _h.Clock.Advance(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, forgetful.Number, OtherPin)).Status);
        }

        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, colleague.Number, OtherPin)).Status);

        // An unknown number pauses the same way, so the screen's limit shows nobody which numbers exist.
        _h.Clock.Advance(TimeSpan.FromMinutes(20));
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, "NOBODY", OtherPin)).Status);
        }

        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, colleague.Number, OtherPin)).Status);
        _h.Clock.Advance(TimeSpan.FromMinutes(20));
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, "NOBODY" + i.ToString(CultureInfo.InvariantCulture), OtherPin)).Status);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await PunchAsync(r, colleague.Number, OtherPin)).Status);
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3830_the_right_PIN_takes_the_persons_own_slips_off_the_screens_count_and_nobody_elses()
    {
        var r = await RigAsync(14);
        await SetAsync(r.Company, "hrm.att.kiosk_wrong_limit", 5);
        var (guessed, people) = (await WithPinAsync(r), new List<Worker>());
        Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, guessed.Number, OtherPin)).Status); // stands: nobody ever typed the right one
        for (var i = 0; i < 3; i++)
        {
            people.Add(await WithPinAsync(r));
        }

        foreach (var person in people)
        {
            // Wrong twice (once at the same moment as the next try), left out once, then right: at most four stand at any moment, though ten are typed in all.
            Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, person.Number, OtherPin)).Status);
            _h.Clock.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, person.Number, OtherPin)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, person.Number)).Status);
            Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, person.Number, GoodPin)).Status);
        }

        foreach (var person in people.Append(await WithPinAsync(r)))
        {
            Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, person.Number, OtherPin)).Status); // with the first one, five
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await PunchAsync(r, people[0].Number, GoodPin)).Status);
    }

    // ------------------------------------------------------------------ faults no test had noticed (R-3833)

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3833_PIN_and_code_are_kept_under_the_customers_key_and_the_person()
    {
        var r = await RigAsync(0);
        var (has, waits) = (await WithPinAsync(r), await WorkerAsync(r));
        var hasher = _h.App.Services.GetRequiredService<IPasswordHasher>();
        var stored = await _h.ScalarAsync<string>("select pin_hash from hrm.kiosk_pins where employment_id = $1", Ct, has.Employment);
        var algorithm = await _h.ScalarAsync<string>("select hash_algorithm from hrm.kiosk_pins where employment_id = $1", Ct, has.Employment);
        var keyed = Convert.ToHexString(await CareersSupport.KeyedHashAsync(fx, _h.Code, $"{has.Employment:D}|{GoodPin}", "hrm.kiosk_pins.pin_hash", Ct));
        Assert.True(hasher.Verify(keyed, stored, algorithm, out _));
        Assert.All(new[] { GoodPin, $"{has.Employment:D}|{GoodPin}" }, open => Assert.False(hasher.Verify(open, stored, algorithm, out _)));

        var code = await CodeAsync(r, waits);
        Assert.Equal(await CareersSupport.KeyedHashAsync(fx, _h.Code, $"{waits.Employment:D}|{code}", "hrm.kiosk_pins.start_code_hash", Ct), await _h.ScalarAsync<byte[]>("select start_code_hash from hrm.kiosk_pins where employment_id = $1", Ct, waits.Employment));
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3833_wrong_start_codes_pause_the_person_too()
    {
        var r = await RigAsync(0);
        await SetAsync(r.Company, "hrm.att.kiosk_pin_wrong_limit", 3);
        var worker = await WorkerAsync(r);
        var code = await CodeAsync(r, worker);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(Refused, Title(await ChooseWithCodeAsync(r, worker.Number, code == "00000000" ? "00000001" : "00000000", GoodPin)));
        }

        Assert.Equal(1L, await EventsAsync("hrm.kiosk_pin.paused", worker));
        Assert.Equal(Refused, Title(await ChooseWithCodeAsync(r, worker.Number, code, GoodPin)));
        _h.Clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(HttpStatusCode.OK, (await ChooseWithCodeAsync(r, worker.Number, code, GoodPin)).Status);
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3833_nobody_gives_a_code_to_another_employment_of_their_own()
    {
        var (r, there) = (await RigAsync(14), await RigAsync(14));
        var (first, second) = (await WorkerAsync(r, signsIn: false), await WorkerAsync(there, signsIn: false));
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, first.Employment, r.Hr);
        await _h.ExecAsync("update hrm.employments set person_id = (select person_id from hrm.employments where id = $2), is_primary = false where id = $1", Ct, second.Employment, first.Employment);
        var given = await _h.PostAsync(r.Hr, $"{Base}/kiosk-pins/start-codes", new { employmentIds = new[] { second.Employment } }, Ct);
        Assert.True(given.Status == HttpStatusCode.OK, given.Body);
        Assert.Equal((0, "errors.hrm.attendance.kiosk_pin_own_code"), (given.Json.GetProperty("codes").GetArrayLength(), given.Json.GetProperty("refused")[0].GetProperty("error").GetString()));
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3833_the_same_work_is_done_whether_there_is_a_PIN_or_not()
    {
        var r = await RigAsync(0);
        await SetAsync(r.Company, "hrm.att.kiosk_pin_wrong_limit", 3);
        var (has, none) = (await WithPinAsync(r), await WorkerAsync(r));
        foreach (var number in new[] { has.Number, none.Number, "NOPE", none.Number, none.Number, none.Number }) // the last one is paused
        {
            var before = CountedHashes.Compared;
            Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, number, OtherPin)).Status);
            Assert.Equal(before + 1, CountedHashes.Compared);
        }
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3833_the_right_PIN_clears_the_persons_count()
    {
        var r = await RigAsync(0);
        await SetAsync(r.Company, "hrm.att.kiosk_pin_wrong_limit", 3);
        var worker = await WithPinAsync(r);
        for (var round = 0; round < 3; round++)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, worker.Number, OtherPin)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await PunchAsync(r, worker.Number, OtherPin)).Status);
            Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, worker.Number, GoodPin)).Status);
        }

        Assert.Equal(0L, await EventsAsync("hrm.kiosk_pin.paused", worker));
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3833_the_changeover_counts_the_companys_days()
    {
        // Half past one at night in Karachi is still the day before in UTC.
        var utc = new DateTimeOffset(_h.Clock.UtcNow.UtcDateTime.Date.AddDays(1).AddHours(20.5), TimeSpan.Zero);
        _h.Clock.Advance(utc - _h.Clock.UtcNow);
        var r = await RigAsync(1);
        var state = (await _h.GetAsync(r.Station, $"{Base}/kiosk?companyId={r.Company}", Ct)).Json;
        Assert.Equal(("changeover", DateOnly.FromDateTime(utc.UtcDateTime).AddDays(2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), (state.GetProperty("pin").GetString(), state.GetProperty("pinNeededFrom").GetString()));
        _h.Clock.Advance(TimeSpan.FromHours(22)); // the last minutes of the last day
        Assert.Equal("changeover", (await _h.GetAsync(r.Station, $"{Base}/kiosk?companyId={r.Company}", Ct)).Json.GetProperty("pin").GetString());
        _h.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal("required", (await _h.GetAsync(r.Station, $"{Base}/kiosk?companyId={r.Company}", Ct)).Json.GetProperty("pin").GetString());
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3833_no_browser_keeps_the_answer_that_holds_the_codes()
    {
        var r = await RigAsync(14);
        var worker = await WorkerAsync(r);
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(r.Hr));
        using var answer = await client.PostAsJsonAsync(new Uri($"{Base}/kiosk-pins/start-codes", UriKind.Relative), new { employmentIds = new[] { worker.Employment } }, Ct);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.True(answer.Headers.CacheControl?.NoStore);
    }

    // ------------------------------------------------------------------ leaving, and a repeated check-in (R-3834, R-3835)

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3834_the_PIN_goes_when_the_person_has_left()
    {
        var r = await RigAsync(14);
        var (leaver, stays) = (await WithPinAsync(r), await WithPinAsync(r));
        await _h.ExecAsync("""
            insert into hrm.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload, headers) values ($1, now(), 'hrm.employee_separated', 'hrm.employment', $2, $3::jsonb, '{}'::jsonb)
            """, Ct, Guid.CreateVersion7(), leaver.Employment, JsonSerializer.Serialize(new
        {
            employmentId = leaver.Employment, personId = Guid.NewGuid(), companyId = r.Company, eventId = Guid.NewGuid(), reasonCode = "resign", separationDate = _h.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        }));
        Task<long> KeptAsync(Worker w) => _h.ScalarAsync<long>("select count(*) from hrm.kiosk_pins where employment_id = $1", Ct, w.Employment);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 40 && await KeptAsync(leaver) > 0; pass++)
        {
            await dispatcher.DispatchOnceAsync(_h.Code, Ct);
        }

        Assert.Equal((0L, 1L), (await KeptAsync(leaver), await KeptAsync(stays)));
    }

    [Fact]
    public async Task FR_HRM_ATT_01_G21_R_3835_a_repeat_of_one_persons_check_in_never_answers_for_the_next_person()
    {
        var r = await RigAsync();
        var (one, two) = (await WorkerAsync(r), await WorkerAsync(r));
        var key = Guid.NewGuid().ToString("N");
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, one.Number, key: key)).Status);
        var next = await PunchAsync(r, two.Number, key: key);
        Assert.True(next.Status == HttpStatusCode.Created, next.Body);
        Assert.Equal("already_received", (await PunchAsync(r, one.Number, key: key)).Json.GetProperty("punch").GetProperty("status").GetString());
        Assert.Equal((1L, 1L), (await PunchesAsync(one), await PunchesAsync(two)));
    }
}
