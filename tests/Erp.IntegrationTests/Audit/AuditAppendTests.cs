using System.Globalization;
using System.Text.Json.Nodes;
using Erp.CodeGen;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.IntegrationTests.Audit;

/// <summary>
/// Slice S1.80a (CR-197, R-1816): <c>aud.append_changes</c> writes a day's chain anchor once per call instead of once per entry. Written once per entry, one row was updated again and
/// again in one transaction and the cost grew with the square of the entries. The tests hold the new function to the old one: the same times, hashes and committed anchors.
/// Every test has customers of its own, so entries and anchors are counted exactly.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class AuditAppendTests(TenancyFixture fx) : IAsyncLifetime
{
    /// <summary>The function as it was before this slice (S1.07-r1); merged migrations never change, so the file stays the reference.</summary>
    private const string Before = "src/Platform/Erp.Kernel.Infrastructure/Migrations/V202611150434__kernel__functions_s1_07_r1.sql";

    private const string AnchorWrites = "select coalesce(sum(n_tup_ins + n_tup_upd), 0)::bigint from pg_stat_xact_all_tables where relid = 'aud.chain_anchors'::regclass";

    /// <summary>Days whose anchor is not the hash of the day's last entry, and days with entries but no anchor.</summary>
    private const string WrongAnchors = """
        select count(*) from (select distinct on ((c.occurred_at at time zone 'UTC')::date) (c.occurred_at at time zone 'UTC')::date as day, c.row_hash
                              from aud.change_log c order by (c.occurred_at at time zone 'UTC')::date, c.occurred_at desc) l
        full join aud.chain_anchors a on a.day = l.day where a.last_hash is distinct from l.row_hash
        """;

    private const string Anchors = "select coalesce(string_agg(a.day::text || ' ' || encode(a.last_hash, 'hex') || ' ' || (a.verified_at is null)::text, E'\\n' order by a.day), '') from aud.chain_anchors a";

    /// <summary>The verifier's stamp on every anchor; the number stamped.</summary>
    private const string MarkVerified = "select count(*) from (select aud.mark_anchor_verified(day, last_hash, now()) as ok from aud.chain_anchors) m where m.ok";

    private const string Entries = """
        select coalesce(string_agg(c.id::text || ' ' || to_char(c.occurred_at at time zone 'UTC', 'YYYY-MM-DD HH24:MI:SS.US') || ' ' || encode(c.prev_hash, 'hex') || ' ' || encode(c.row_hash, 'hex'), E'\n'
                                   order by c.occurred_at), '') from aud.change_log c
        """;

    private AccessHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ChangeEntry Entry(DateTimeOffset at, string value = "x") => new(Guid.CreateVersion7(at), at, null, "system", "org.companies", Guid.CreateVersion7(at), null, "update",
        [new JsonObject { ["field"] = "code", ["after"] = value }], null, null, null, "system", BaselineSeed.SystemUserId);

    private static DateTimeOffset MidnightBefore(int days) => new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero).AddDays(-days);

    /// <summary>A customer with no audit entry yet. Two tests with one prefix share a customer: this says so at once.</summary>
    private async Task<string> NewCustomerAsync(string prefix)
    {
        var code = await _h.ProvisionAsync(prefix, Ct);
        await using var c = await fx.OpenTenantAsync(code, TenantLogins.ReadWrite, Ct);
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(c, "select (select count(*) from aud.change_log) + (select count(*) from aud.chain_anchors)", Ct));
        return code;
    }

    private async Task IntactAsync(NpgsqlConnection c, long rows, int days)
    {
        var today = AccessHarness.Day(DateTimeOffset.UtcNow);
        var result = await ChainVerifier.VerifyAsync(c, null, today.AddDays(-days), today.AddDays(1), markVerified: false, _h.Clock, Ct);
        Assert.True(result.Intact, string.Join(Environment.NewLine, result.Findings));
        Assert.Equal(rows, result.RowsChecked);
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(c, WrongAnchors, Ct));
    }

    [Fact]
    public async Task FR_KRN_AUD_03_S180a_one_call_writes_each_day_s_anchor_once_with_the_hash_of_that_day_s_last_entry()
    {
        var code = await NewCustomerAsync("apn");
        await using var rw = await fx.OpenTenantAsync(code, TenantLogins.ReadWrite, Ct);
        var start = MidnightBefore(3).AddHours(1);
        await using (var tx = await rw.BeginTransactionAsync(Ct))
        {
            // Three days in one call, a hundred entries each, then a second call of the last day in the same transaction.
            Assert.Equal(300, await AuditDb.AppendChangesAsync(rw, tx, [.. Enumerable.Range(0, 300).Select(i => Entry(start.AddDays(i / 100).AddSeconds(i)))], Ct));
            Assert.Equal(3L, await AccessHarness.ScalarAsync<long>(rw, AnchorWrites, Ct));
            Assert.Equal(100, await AuditDb.AppendChangesAsync(rw, tx, [.. Enumerable.Range(0, 100).Select(i => Entry(start.AddDays(2).AddHours(1).AddSeconds(i)))], Ct));
            Assert.Equal(4L, await AccessHarness.ScalarAsync<long>(rw, AnchorWrites, Ct));
            await tx.CommitAsync(Ct);
        }

        Assert.Equal(3L, await AccessHarness.ScalarAsync<long>(rw, "select count(*) from aud.chain_anchors where verified_at is null", Ct));
        await IntactAsync(rw, 400, 4);
    }

    [Fact]
    public async Task FR_KRN_AUD_03_S180a_a_call_that_passes_midnight_leaves_both_days_anchored_and_unverified_and_no_other_day_touched()
    {
        var code = await NewCustomerAsync("apm");
        await using var rw = await fx.OpenTenantAsync(code, TenantLogins.ReadWrite, Ct);
        var midnight = MidnightBefore(1);
        await AuditDb.AppendChangesAsync(rw, null, [Entry(midnight.AddDays(-2).AddHours(5))], Ct);
        await AuditDb.AppendChangesAsync(rw, null, [Entry(midnight.AddHours(-3))], Ct);
        Assert.Equal(2L, await AccessHarness.ScalarAsync<long>(rw, MarkVerified, Ct));

        // The last microsecond of the day, then two entries that claim the same or an earlier time: the chain moves them on, over midnight.
        var last = midnight.AddMicroseconds(-1);
        await AuditDb.AppendChangesAsync(rw, null, [Entry(last), Entry(last), Entry(last.AddHours(-1))], Ct);

        Assert.Equal("23:59:59.999999,00:00:00,00:00:00.000001", await AccessHarness.ScalarAsync<string>(rw, """
            select string_agg(((l.occurred_at at time zone 'UTC')::time)::text, ',' order by l.occurred_at) from (select occurred_at from aud.change_log order by occurred_at desc limit 3) l
            """, Ct));
        Assert.Equal("true,false,false", await AccessHarness.ScalarAsync<string>(rw, "select string_agg((verified_at is not null)::text, ',' order by day) from aud.chain_anchors", Ct));
        await IntactAsync(rw, 5, 5);

        // The next call of the new day continues from the entry the call before it left, and a day already verified that gets one more entry is no longer verified.
        Assert.Equal(3L, await AccessHarness.ScalarAsync<long>(rw, MarkVerified, Ct));
        await AuditDb.AppendChangesAsync(rw, null, [Entry(midnight.AddHours(1))], Ct);
        Assert.Equal("true,true,false", await AccessHarness.ScalarAsync<string>(rw, "select string_agg((verified_at is not null)::text, ',' order by day) from aud.chain_anchors", Ct));
        Assert.Equal(3L, await AccessHarness.ScalarAsync<long>(rw, "select count(*) from aud.chain_anchors", Ct));
        await IntactAsync(rw, 6, 5);
    }

    [Fact]
    public async Task FR_KRN_AUD_03_S180a_the_same_work_gives_the_same_times_hashes_and_anchors_as_the_function_before()
    {
        var before = await NewCustomerAsync("apo");
        var after = await NewCustomerAsync("apw");
        await using (var owner = await fx.OpenTenantAsync(before, TenantLogins.Owner, Ct))
        {
            await AccessHarness.ExecAsync(owner, FunctionBefore(), Ct);
        }

        await using var old = await fx.OpenTenantAsync(before, TenantLogins.ReadWrite, Ct);
        await using var now = await fx.OpenTenantAsync(after, TenantLogins.ReadWrite, Ct);
        const string Source = "select prosrc from pg_proc where oid = 'aud.append_changes(jsonb)'::regprocedure";
        Assert.NotEqual(await AccessHarness.ScalarAsync<string>(old, Source, Ct), await AccessHarness.ScalarAsync<string>(now, Source, Ct));

        // The same work on both: one to three calls a transaction (some of no entry), times that go forwards, stand still, go backwards or wait at the last microsecond of a day,
        // and about one transaction in five rolled back. A fixed seed, so a failure can be repeated.
        var random = new Random(1816);
        var at = MidnightBefore(60);
        var kept = 0L;
        for (var t = 0; t < 80; t++)
        {
            var calls = Enumerable.Range(0, random.Next(1, 4)).Select(_ => Enumerable.Range(0, random.Next(0, 8)).Select(_ =>
            {
                at = random.Next(20) switch
                {
                    < 14 => at.AddMilliseconds(random.Next(1, 3_000_000)),
                    < 16 => at,
                    < 18 => at.AddMinutes(-random.Next(1, 600)),
                    _ => new DateTimeOffset(at.UtcDateTime.Date, TimeSpan.Zero).AddDays(1).AddMicroseconds(-1),
                };
                return Varied(at, random);
            }).ToList()).ToList();
            Assert.True(at < MidnightBefore(1), $"the work ran into the present ({at:O}), where each database's own clock decides (the cap of CR-032)");
            var commit = random.Next(5) > 0;
            if (random.Next(4) == 0)
            {
                Assert.Equal(await AccessHarness.ScalarAsync<long>(old, MarkVerified, Ct), await AccessHarness.ScalarAsync<long>(now, MarkVerified, Ct));
            }

            await RunAsync(old, calls, commit);
            await RunAsync(now, calls, commit);
            kept += commit ? calls.Sum(c => c.Count) : 0;
            Assert.Equal(await AccessHarness.ScalarAsync<string>(old, Anchors, Ct), await AccessHarness.ScalarAsync<string>(now, Anchors, Ct));
        }

        Assert.Equal(await AccessHarness.ScalarAsync<string>(old, Entries, Ct), await AccessHarness.ScalarAsync<string>(now, Entries, Ct));
        Assert.True(await AccessHarness.ScalarAsync<long>(now, "select count(*) from aud.chain_anchors", Ct) >= 10);
        await IntactAsync(old, kept, 62);
        await IntactAsync(now, kept, 62);
    }

    [Fact]
    public async Task FR_KRN_AUD_03_S180a_twelve_writers_at_once_across_midnight_leave_one_intact_chain()
    {
        var code = await NewCustomerAsync("apc");
        const int Writers = 12;
        const int Transactions = 15;
        var start = MidnightBefore(2).AddHours(-2); // the writers share one line of times that passes two midnights
        var step = TimeSpan.FromDays(1.5) / (Writers * Transactions * 2 * 3);
        var ticket = 0;
        var kept = 0;
        using var ready = new Barrier(Writers);
        await Task.WhenAll(Enumerable.Range(0, Writers).Select(w => Task.Run(async () =>
        {
            await using var c = await fx.OpenTenantAsync(code, TenantLogins.ReadWrite, Ct);
            ready.SignalAndWait(Ct);
            for (var t = 0; t < Transactions; t++)
            {
                await using var tx = await c.BeginTransactionAsync(Ct);
                for (var call = 0; call < 2; call++)
                {
                    await AuditDb.AppendChangesAsync(c, tx, [.. Enumerable.Range(0, 3).Select(_ => Entry(start + (step * Interlocked.Increment(ref ticket)), $"{w}.{t}"))], Ct);
                }

                if ((w + t) % 5 == 0)
                {
                    await tx.RollbackAsync(Ct);
                }
                else
                {
                    await tx.CommitAsync(Ct);
                    Interlocked.Add(ref kept, 6);
                }
            }
        }, Ct)));

        await using var rw = await fx.OpenTenantAsync(code, TenantLogins.ReadWrite, Ct);
        Assert.Equal(3L, await AccessHarness.ScalarAsync<long>(rw, "select count(*) from aud.chain_anchors", Ct));
        await IntactAsync(rw, kept, 4);
    }

    [Fact]
    public async Task FR_KRN_AUD_03_S180a_a_changed_entry_a_removed_entry_and_a_changed_anchor_are_still_found()
    {
        var code = await NewCustomerAsync("apx");
        var start = MidnightBefore(2).AddHours(20);
        await using (var rw = await fx.OpenTenantAsync(code, TenantLogins.ReadWrite, Ct))
        {
            await AuditDb.AppendChangesAsync(rw, null, [.. Enumerable.Range(0, 40).Select(i => Entry(start.AddMinutes(i * 15)))], Ct); // one call over midnight
            await IntactAsync(rw, 40, 3);
        }

        // Each damage is done by the server's administrator with the triggers off, checked, and rolled back.
        await using var admin = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
        var firstDay = await AccessHarness.ScalarAsync<DateOnly>(admin, "select min(day) from aud.chain_anchors", Ct);
        foreach (var damage in new[]
        {
            "update aud.change_log set changes = '[]' where occurred_at = (select occurred_at from aud.change_log order by occurred_at offset 20 limit 1)",
            "delete from aud.change_log where occurred_at = (select occurred_at from aud.change_log order by occurred_at offset 20 limit 1)",
            "delete from aud.change_log where occurred_at = (select max(occurred_at) from aud.change_log)",
            $"delete from aud.change_log where occurred_at = (select max(occurred_at) from aud.change_log where (occurred_at at time zone 'UTC')::date = '{firstDay:yyyy-MM-dd}')",
            "update aud.chain_anchors set last_hash = sha256('x') where day = (select min(day) from aud.chain_anchors)",
        })
        {
            await using var tx = await admin.BeginTransactionAsync(Ct);
            await AccessHarness.ExecAsync(admin, "alter table aud.change_log disable trigger user", Ct);
            await AccessHarness.ExecAsync(admin, "alter table aud.chain_anchors disable trigger user", Ct);
            await AccessHarness.ExecAsync(admin, damage, Ct);
            var today = AccessHarness.Day(DateTimeOffset.UtcNow);
            Assert.False((await ChainVerifier.VerifyAsync(admin, null, today.AddDays(-3), today.AddDays(1), markVerified: false, _h.Clock, Ct)).Intact, damage);
            await tx.RollbackAsync(Ct);
        }

        await IntactAsync(admin, 40, 3);
    }

    private static async Task RunAsync(NpgsqlConnection c, IReadOnlyList<List<ChangeEntry>> calls, bool commit)
    {
        await using var tx = await c.BeginTransactionAsync(Ct);
        foreach (var entries in calls)
        {
            if (entries.Count == 0)
            {
                await AccessHarness.ExecAsync(c, "select aud.append_changes('[]'::jsonb)", Ct); // AuditDb never sends an empty call; the function takes one
            }

            Assert.Equal(entries.Count, await AuditDb.AppendChangesAsync(c, tx, entries, Ct));
        }

        if (commit)
        {
            await tx.CommitAsync(Ct);
        }
        else
        {
            await tx.RollbackAsync(Ct);
        }
    }

    /// <summary>An entry with every column of the hash used now and then.</summary>
    private static ChangeEntry Varied(DateTimeOffset at, Random random)
    {
        Guid? Maybe() => random.Next(2) == 0 ? null : Guid.CreateVersion7(at);
        return new ChangeEntry(Guid.CreateVersion7(at), at, Maybe(), random.Next(2) == 0 ? "user" : "system", "org.companies", Guid.CreateVersion7(at), Maybe(), random.Next(2) == 0 ? "create" : "update",
            [new JsonObject { ["field"] = "code", ["before"] = null, ["after"] = "قیمت " + random.Next(1_000_000).ToString(CultureInfo.InvariantCulture) }],
            Maybe(), Maybe(), random.Next(2) == 0 ? null : "10.1.2." + random.Next(1, 255).ToString(CultureInfo.InvariantCulture), random.Next(2) == 0 ? "ui" : "system", BaselineSeed.SystemUserId);
    }

    private static string FunctionBefore()
    {
        var file = File.ReadAllText(Path.Combine(RepositoryRoot.Find(AppContext.BaseDirectory), Before)).ReplaceLineEndings("\n");
        var from = file.IndexOf("create or replace function aud.append_changes(", StringComparison.Ordinal);
        var to = file.IndexOf("$fn$;", from, StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from, "the function of S1.07-r1 was not found in its migration");
        return file[from..(to + "$fn$;".Length)];
    }
}
