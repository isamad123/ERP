using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Sync;
using Erp.Kernel.Application.Sync;
using Erp.Kernel.Domain.Sync;

namespace Erp.UnitTests.Sync;

/// <summary>
/// The pure rules of the mobile sync (slice S1.61b): idempotency keys, capture-time windows and clock difference, conflict rules, chunk arithmetic, the mobile
/// manifest checks (approvals and money never offline), delta tokens and field shaping before sync.
/// </summary>
public sealed class SyncRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [Trait("Requirement", "FR-HRM-API-03")]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("short", false)]
    [InlineData("12345678", true)]
    [InlineData("0193b5a2-7c4e-7000-8000-000000000001", true)]
    [InlineData("with space here", false)]
    [InlineData("ünïcode-key-1", false)]
    public void S161b_FR_HRM_API_03_idempotency_key(string? key, bool valid) => Assert.Equal(valid, IdempotencyKeys.Valid(key));

    [Fact]
    [Trait("Requirement", "FR-HRM-API-03")]
    public void S161b_FR_HRM_API_03_key_length_limits()
    {
        Assert.True(IdempotencyKeys.Valid(new string('k', 100)));
        Assert.False(IdempotencyKeys.Valid(new string('k', 101)));
    }

    /// <summary>The decision table of capture timing (OFF-04, OFF-08): minutes before the receipt, offline allowed, review allowed, setting.</summary>
    [Theory]
    [Trait("Requirement", "FR-HRM-OFF-08")]
    [Trait("Requirement", "FR-HRM-OFF-04")]
    [InlineData(0, false, false, "reject", TimingVerdict.Accept)]
    [InlineData(4, false, false, "reject", TimingVerdict.Accept)] // a live call retried after a dropped answer
    [InlineData(6, false, false, "reject", TimingVerdict.OnlineOnly)] // queued offline though the command needs the server
    [InlineData(6, true, false, "reject", TimingVerdict.Accept)]
    [InlineData(71 * 60, true, false, "reject", TimingVerdict.Accept)]
    [InlineData(73 * 60, true, false, "reject", TimingVerdict.OutsideWindowReject)]
    [InlineData(73 * 60, true, true, "reject", TimingVerdict.OutsideWindowReject)]
    [InlineData(73 * 60, true, false, "review", TimingVerdict.OutsideWindowReject)] // the command does not allow review
    [InlineData(73 * 60, true, true, "review", TimingVerdict.OutsideWindowReview)]
    [InlineData(-2, true, true, "review", TimingVerdict.CaptureInFuture)]
    [InlineData(-2, false, false, "reject", TimingVerdict.CaptureInFuture)]
    public void S161b_FR_HRM_OFF_08_capture_timing(int minutesBefore, bool offline, bool review, string action, TimingVerdict expected) =>
        Assert.Equal(expected, CaptureTiming.Judge(Now.AddMinutes(-minutesBefore), Now, offline, review, 72, action));

    /// <summary>Review S1.61b M1: the last page's position never passes "now minus the overlap"; an older position is kept.</summary>
    [Fact]
    [Trait("Requirement", "FR-KRN-SYN-02")]
    public void S161b_M1_the_last_position_is_held_back_by_the_overlap()
    {
        var id = Guid.CreateVersion7();
        Assert.Equal((Now.AddMinutes(-2), Guid.Empty), SyncTokens.Settled(Now, id, Now.AddMinutes(-2)));
        Assert.Equal((Now.AddMinutes(-5), id), SyncTokens.Settled(Now.AddMinutes(-5), id, Now.AddMinutes(-2)));
    }

    /// <summary>Review S1.61b L2 (R-727): a late action is kept for review only while its receipt is kept (window plus margin); older, it is rejected.</summary>
    [Theory]
    [Trait("Requirement", "FR-HRM-OFF-08")]
    [Trait("Requirement", "FR-HRM-OFF-06")]
    [InlineData(95 * 60, TimingVerdict.OutsideWindowReview)]
    [InlineData(96 * 60, TimingVerdict.OutsideWindowReview)]
    [InlineData(97 * 60, TimingVerdict.OutsideWindowReject)]
    public void S161b_R_727_review_stops_where_receipts_are_purged(int minutesBefore, TimingVerdict expected) =>
        Assert.Equal(expected, CaptureTiming.Judge(Now.AddMinutes(-minutesBefore), Now, true, true, 72, BackdatingActions.Review, 72 + 24));

    [Fact]
    [Trait("Requirement", "FR-HRM-OFF-14")]
    [Trait("Requirement", "FR-KRN-SYN-10")]
    public void S161b_FR_HRM_OFF_14_clock_difference_is_taken_out_of_the_capture_time()
    {
        // The phone's clock runs two hours fast: it says it captured at 11:30 and sends at 12:00 its time, which is 10:00 server time.
        var skew = CaptureTiming.SkewSeconds(Now.AddHours(2), Now);
        Assert.Equal(7200, skew);
        var effective = CaptureTiming.Effective(Now.AddHours(1.5), skew, Now);
        Assert.Equal(Now.AddMinutes(-30), effective); // judged as captured half an hour ago, not in the future
        Assert.Equal(TimingVerdict.Accept, CaptureTiming.Judge(effective, Now, true, false, 72, "reject"));
        Assert.True(CaptureTiming.SkewFlagged(skew, 300));
        Assert.False(CaptureTiming.SkewFlagged(60, 300));
        Assert.False(CaptureTiming.SkewFlagged(null, 300));
        Assert.Equal(Now, CaptureTiming.Effective(null, skew, Now)); // no capture time: the receipt time
    }

    [Theory]
    [Trait("Requirement", "FR-KRN-SYN-04")]
    [Trait("Requirement", "FR-HRM-OFF-07")]
    [InlineData(ConflictRules.ServerWins, 3L, 3L, "note", null, ConflictVerdict.Apply)] // unchanged since read: every rule applies
    [InlineData(ConflictRules.ServerWins, 2L, 3L, "note", null, ConflictVerdict.Conflict)]
    [InlineData(ConflictRules.Manual, 2L, 3L, "note", null, ConflictVerdict.Conflict)]
    [InlineData(ConflictRules.LastWriteWins, 2L, 3L, "note", null, ConflictVerdict.ApplyFields)]
    [InlineData(ConflictRules.LastWriteWins, 2L, 3L, "status", null, ConflictVerdict.Conflict)] // a field not listed as low risk
    [InlineData(ConflictRules.MergeFields, 2L, 3L, "note", "status", ConflictVerdict.ApplyFields)]
    [InlineData(ConflictRules.MergeFields, 2L, 3L, "note", "note", ConflictVerdict.Conflict)] // both changed the same field
    [InlineData(ConflictRules.MergeFields, 2L, 3L, "note", null, ConflictVerdict.Conflict)] // what the server changed is unknown
    [InlineData(ConflictRules.LastWriteWins, null, 3L, "note", null, ConflictVerdict.Conflict)] // the phone did not say what it read
    public void S161b_FR_KRN_SYN_04_conflict_rules(string rule, long? baseVersion, long current, string changed, string? serverChanged, ConflictVerdict expected)
    {
        var decision = ConflictResolution.Decide(rule, baseVersion, current, [changed], serverChanged is null ? null : [serverChanged], ["note"]);
        Assert.Equal(expected, decision.Verdict);
        Assert.Equal(expected == ConflictVerdict.Conflict, decision.ConflictingFields.Count > 0);
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-SYN-07")]
    [Trait("Requirement", "FR-HRM-OFF-13")]
    public void S161b_FR_KRN_SYN_07_chunk_arithmetic()
    {
        Assert.Equal(3, ChunkMath.Count(250, 100));
        Assert.Equal(1, ChunkMath.Count(100, 100));
        Assert.Equal(0, ChunkMath.Count(0, 100));
        Assert.Equal(100, ChunkMath.ExpectedLength(250, 100, 0));
        Assert.Equal(50, ChunkMath.ExpectedLength(250, 100, 2));
        Assert.Equal(-1, ChunkMath.ExpectedLength(250, 100, 3));
        var a = new string('a', 64);
        var b = new string('b', 64);
        Assert.Equal(ChunkVerdict.Store, ChunkMath.Judge(250, 100, 1, 100, null, a, a));
        Assert.Equal(ChunkVerdict.AlreadyHave, ChunkMath.Judge(250, 100, 1, 100, a, a, a)); // the same piece again: idempotent
        Assert.Equal(ChunkVerdict.Mismatch, ChunkMath.Judge(250, 100, 1, 100, a, b, b)); // the same number with other content
        Assert.Equal(ChunkVerdict.BadChecksum, ChunkMath.Judge(250, 100, 1, 100, null, a, b)); // damaged on the way
        Assert.Equal(ChunkVerdict.WrongLength, ChunkMath.Judge(250, 100, 2, 100, null, a, a));
        Assert.Equal(ChunkVerdict.OutOfRange, ChunkMath.Judge(250, 100, 3, 50, null, a, a));
        Assert.Equal(ChunkVerdict.OutOfRange, ChunkMath.Judge(250, 100, -1, 50, null, a, a));
        Assert.Equal([0, 2], ChunkMath.Missing([null, a, null]));
        Assert.True(ChunkMath.ValidSha256(a));
        Assert.False(ChunkMath.ValidSha256(a.ToUpperInvariant()));
        Assert.False(ChunkMath.ValidSha256("abc"));
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-SYN-06")]
    public void S161b_FR_KRN_SYN_06_approvals_and_money_are_never_offline()
    {
        var problems = MobileManifestRules.Problems(
            [
                new MobileCommandSpec("hrm.leave.approve", MobileCommandKinds.Approval, true, false, false, null),
                new MobileCommandSpec("hrm.loan.pay", MobileCommandKinds.Money, true, false, false, null),
                new MobileCommandSpec("hrm.punch", MobileCommandKinds.Capture, true, true, true, "hrm.missing"),
                new MobileCommandSpec("hrm.leave.request", MobileCommandKinds.Request, false, true, false, null),
                new MobileCommandSpec("Bad Code", "capture", false, false, false, null),
                new MobileCommandSpec("hrm.punch", MobileCommandKinds.Capture, true, false, false, null),
            ],
            [
                new SyncEntitySpec("hrm.notes", ConflictRules.MergeFields, []),
                new SyncEntitySpec("hrm.other", "newest_wins", []),
            ]);
        Assert.Contains(problems, p => p.Contains("hrm.leave.approve", StringComparison.Ordinal) && p.Contains("never completed offline", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("hrm.loan.pay", StringComparison.Ordinal) && p.Contains("never completed offline", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("hrm.missing", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("hrm.leave.request", StringComparison.Ordinal) && p.Contains("review", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("Bad Code", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("more than once", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("lists the fields", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("newest_wins", StringComparison.Ordinal));

        // A manifest with an offline approval stops the host (the catalogue refuses to build).
        var bad = new MobileManifestSource("test", """{"commands":[{"code":"test.approve","kind":"approval","offline":true}],"entities":[]}""");
        Assert.Throws<InvalidOperationException>(() => new MobileCommandCatalog([bad]));
        var good = new MobileCommandCatalog([new MobileManifestSource("test", """{"commands":[{"code":"test.capture","kind":"capture","offline":true,"review":true}],"entities":[{"code":"test.notes","conflict":"last_write_wins","fields":["note"]}]}""")]);
        Assert.True(good.Command("test.capture")!.Offline);
        Assert.Equal(ConflictRules.LastWriteWins, good.Entity("test.notes")!.Conflict);
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-SYN-06")]
    public void S161b_FR_KRN_SYN_06_the_shipped_kernel_manifest_is_valid()
    {
        var json = File.ReadAllText(Path.Combine(Root(), "src/Platform/Erp.Kernel.Infrastructure/Access/mobile-commands.json"));
        var catalog = new MobileCommandCatalog([new MobileManifestSource("kernel", json)]);
        Assert.False(catalog.Command("sync.upload.open")!.Offline);
    }

    [Theory]
    [Trait("Requirement", "FR-KRN-SYN-02")]
    [InlineData(0, "s", SyncTokenVerdict.Continue)]
    [InlineData(89, "s", SyncTokenVerdict.Continue)]
    [InlineData(91, "s", SyncTokenVerdict.Reset)] // older than itg.sync.max_age_days: a fresh copy
    [InlineData(1, "changed", SyncTokenVerdict.Reset)] // what the person may hold changed since
    public void S161b_FR_KRN_SYN_02_delta_token(int daysOld, string scope, SyncTokenVerdict expected)
    {
        var user = Guid.NewGuid();
        var device = Guid.NewGuid();
        var token = new SyncTokenPayload(SyncTokens.CurrentVersion, user, device, "test.notes", Now.AddDays(-daysOld), Guid.NewGuid(), Now.AddDays(-daysOld), "s");
        Assert.Equal(expected, SyncTokens.Judge(token, user, device, "test.notes", scope, Now, 90));
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-SYN-02")]
    public void S161b_FR_KRN_SYN_02_a_token_of_another_person_phone_or_entity_is_refused()
    {
        var user = Guid.NewGuid();
        var device = Guid.NewGuid();
        var token = new SyncTokenPayload(SyncTokens.CurrentVersion, user, device, "test.notes", Now, Guid.Empty, Now, "s");
        Assert.Equal(SyncTokenVerdict.Invalid, SyncTokens.Judge(token, Guid.NewGuid(), device, "test.notes", "s", Now, 90));
        Assert.Equal(SyncTokenVerdict.Invalid, SyncTokens.Judge(token, user, Guid.NewGuid(), "test.notes", "s", Now, 90));
        Assert.Equal(SyncTokenVerdict.Invalid, SyncTokens.Judge(token, user, device, "test.other", "s", Now, 90));
        Assert.Equal(SyncTokenVerdict.Invalid, SyncTokens.Judge(token with { Version = 99 }, user, device, "test.notes", "s", Now, 90));
        Assert.Equal(SyncTokenVerdict.Invalid, SyncTokens.Judge(token with { IssuedAt = Now.AddHours(1) }, user, device, "test.notes", "s", Now, 90));
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-SYN-05")]
    [Trait("Requirement", "FR-HRM-API-05")]
    public void S161b_FR_KRN_SYN_05_field_security_before_sync()
    {
        var catalog = new FieldCatalog("test.notes", [new FieldInfo("note", "Note", null), new FieldInfo("salary", "Salary", "salary"), new FieldInfo("cnic", "Cnic", "personal"),
            new FieldInfo("phone", "Phone", "personal")]);
        var source = new FakeSource(catalog, [new SyncColumn("note", "note"), new SyncColumn("salary", "salary"), new SyncColumn("cnic", "cnic"), new SyncColumn("phone", "phone", MaskedAllowed: true),
            new SyncColumn("label")]);
        var access = new FieldAccessMap(new Dictionary<string, FieldAccessLevel> { ["note"] = FieldAccessLevel.Editable, ["salary"] = FieldAccessLevel.Hidden, ["cnic"] = FieldAccessLevel.Masked, ["phone"] = FieldAccessLevel.Masked });
        var data = new JsonObject { ["note"] = "hello", ["salary"] = "90000.0000", ["cnic"] = "3520112345671", ["phone"] = "03001234567", ["label"] = "x", ["secret"] = "never" };
        var shaped = SyncShaping.Shape(new SyncSourceRow(Guid.NewGuid(), Now, false, null, data, access), source);
        Assert.Equal("hello", (string?)shaped["note"]);
        Assert.False(shaped.ContainsKey("salary")); // hidden
        Assert.False(shaped.ContainsKey("cnic")); // masked and not allowed masked: never sent
        Assert.Equal("****4567", (string?)shaped["phone"]); // masked form allowed by the module
        Assert.Equal("x", (string?)shaped["label"]); // a column with no field rule
        Assert.False(shaped.ContainsKey("secret")); // not a declared column
        Assert.DoesNotContain("3520112345671", shaped.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-API-02")]
    public void S161b_FR_HRM_API_02_every_error_code_has_english_and_urdu_text()
    {
        var root = Root();
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(root, "src/Platform/Erp.Kernel.Contracts/Sync/Localization/sync.en.json")))!;
        var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(root, "src/Platform/Erp.Kernel.Contracts/Sync/Localization/sync.ur.json")))!;
        foreach (var key in SyncErrors.All)
        {
            Assert.True(en.ContainsKey(key), "no English text for " + key);
            Assert.True(ur.ContainsKey(key), "no Urdu text for " + key);
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-API-07")]
    public void S161b_FR_HRM_API_07_rate_windows()
    {
        Assert.Equal(60, RateWindows.RetryAfterSeconds(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero)));
        Assert.Equal(1, RateWindows.RetryAfterSeconds(new DateTimeOffset(2026, 12, 13, 10, 0, 59, TimeSpan.Zero)));
        Assert.Equal(RateWindows.Minute(Now), RateWindows.Minute(Now.AddSeconds(59)));
        Assert.NotEqual(RateWindows.Minute(Now), RateWindows.Minute(Now.AddSeconds(60)));
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class FakeSource(FieldCatalog catalog, IReadOnlyList<SyncColumn> columns) : IMobileSyncSource
    {
        public string Entity => "test.notes";

        public string ReadPermission => "test.read";

        public FieldCatalog Catalog => catalog;

        public IReadOnlyList<SyncColumn> Columns => columns;

        public int? MaxPageSize => null;

        public Task<string> ScopeKeyAsync(Guid userId, CancellationToken cancellationToken) => Task.FromResult(string.Empty);

        public Task<IReadOnlyList<SyncSourceRow>> ReadAsync(SyncQuery query, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SyncSourceRow>>([]);
    }
}
