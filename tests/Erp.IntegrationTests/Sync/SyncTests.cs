using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.Sync;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Jobs;
using Erp.Kernel.Infrastructure.Sync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Erp.IntegrationTests.Sync;

/// <summary>
/// Slice S1.61b acceptance through the real API pipeline and a real customer database (PostgreSQL, no mocks): idempotent writes and their receipts (ten parallel
/// copies make one result), capture time judged against the backdating window and the command's offline rule, authority and employment judged at the capture time,
/// the conflict rule of an entity, the delta sync with field security, tokens, reset and compression, conditional reads, chunked uploads that resume, push tokens with
/// provider feedback and the notification consumer's push, the rate limits per phone, sync health, and that no token, key or installation identifier is answered,
/// logged or audited. Time moves with the harness clock.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class SyncTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim ProvisionGate = new(1, 1);
    private static string? provisionedFor;

    private readonly string _files = Directory.CreateTempSubdirectory("erp-sync-").FullName;
    private readonly Documents.TestRecordBook _book = new();
    private IdentityHarness h = null!;

    private string C => "syn" + fx.Suffix;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await ProvisionGate.WaitAsync(Ct);
        try
        {
            if (provisionedFor != fx.Suffix)
            {
                await fx.ProvisionAsync(C, Ct);
                await fx.SetClaimAsync(C, "addons", new JsonArray("mobile.apps"), Ct);
                provisionedFor = fx.Suffix;
            }
        }
        finally
        {
            ProvisionGate.Release();
        }

        var clock = new TestClock();
        var app = await fx.StartAppAsync(SyncTestSupport.Map, Ct, services => Services(services, clock));
        h = new IdentityHarness(fx, app, clock);
    }

    private void Services(IServiceCollection services, TestClock clock)
    {
        services.RemoveAll<Erp.BuildingBlocks.Domain.Time.IClock>();
        services.AddSingleton<Erp.BuildingBlocks.Domain.Time.IClock>(clock);
        Documents.DocumentTestServices.Register(services, _files);
        services.AddSingleton(_book);
        services.AddScoped<Erp.Kernel.Contracts.Documents.IAttachmentOwner, Documents.TestRecordOwner>();
        SyncTestSupport.Register(services);
        RecordingPushProvider.Register(services);
    }

    public async ValueTask DisposeAsync()
    {
        await h.App.DisposeAsync();
        Directory.Delete(_files, recursive: true);
    }

    // ------------------------------------------------------------------ helpers

    private sealed record Phone(Guid User, string Username, Guid Device, string Token, string Refresh, string Install);

    private async Task<Phone> PhoneAsync(IdentityHarness? via = null)
    {
        var (user, name, _) = await h.ActiveUserAsync(C, Ct);
        return await SignInAsync(user, name, via);
    }

    private async Task<Phone> SignInAsync(Guid user, string name, IdentityHarness? via = null)
    {
        var install = "inst-" + Guid.NewGuid().ToString("N");
        var signIn = await (via ?? h).PostAsync(C, "/api/iam/auth/sign-in", new
        {
            login = name, password = IdentityHarness.Password,
            device = new { installId = install, platform = "android", appVersion = "1.4.0", osVersion = "14", model = "Pixel Test", deviceTime = h.Clock.UtcNow },
        }, ct: Ct);
        Assert.True(signIn.Status == HttpStatusCode.OK, signIn.Body);
        var token = signIn.Text("accessToken")!;
        return new Phone(user, name, Guid.Parse((string)new JsonWebTokenHandler().ReadJsonWebToken(token).GetClaim("did").Value), token, signIn.Text("refreshToken")!, install);
    }

    private sealed record Reply(HttpStatusCode Status, string Body, HttpResponseHeaders Headers, HttpContentHeaders? ContentHeaders, byte[] Bytes)
    {
        public JsonElement Json => JsonDocument.Parse(Body).RootElement;

        public string? Text(string name) => Json.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        public string? Header(string name) => Headers.TryGetValues(name, out var v) ? string.Join(",", v) : ContentHeaders is not null && ContentHeaders.TryGetValues(name, out var c) ? string.Join(",", c) : null;
    }

    private async Task<Reply> SendAsync(HttpMethod method, string path, string? token, object? body = null, string? key = null, DateTimeOffset? capturedAt = null,
        DateTimeOffset? deviceTime = null, IReadOnlyDictionary<string, string>? headers = null, HttpContent? content = null, Microsoft.AspNetCore.Builder.WebApplication? app = null)
    {
        using var client = TenancyFixture.Client(app ?? h.App, TenancyFixture.HostOf(C), token);
        using var request = new HttpRequestMessage(method, path)
        {
            Content = content ?? (body is null ? null : new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")),
        };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        if (capturedAt is { } c)
        {
            request.Headers.Add("X-Captured-At", c.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (deviceTime is { } d)
        {
            request.Headers.Add("X-Device-Time", d.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        }

        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await client.SendAsync(request, Ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
        var text = response.Content.Headers.ContentEncoding.Contains("gzip") ? Encoding.UTF8.GetString(Gunzip(bytes)) : Encoding.UTF8.GetString(bytes);
        return new Reply(response.StatusCode, text, response.Headers, response.Content.Headers, bytes);
    }

    private static byte[] Gunzip(byte[] bytes)
    {
        using var input = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    private Task<Reply> NoteAsync(Phone phone, string key, string title, DateTimeOffset? capturedAt = null, string path = "/api/test/sync/notes", DateTimeOffset? deviceTime = null,
        Microsoft.AspNetCore.Builder.WebApplication? app = null) =>
        SendAsync(HttpMethod.Post, path, phone.Token, new { title, body = "private " + title }, key, capturedAt, deviceTime, app: app);

    private static string Key() => "k-" + Guid.NewGuid().ToString("N");

    private Task<Func<Task>> SettingAsync(string key, string json) => h.SetSettingAsync(C, key, json, null, Ct);

    private async Task<T> ScalarAsync<T>(string sql, params object[] values)
    {
        await using var c = await h.OwnerAsync(C, Ct);
        await using var command = new Npgsql.NpgsqlCommand(sql, c);
        foreach (var v in values)
        {
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = v });
        }

        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task ExecAsync(string sql, params object?[] values)
    {
        await using var c = await h.OwnerAsync(C, Ct);
        await IdentityHarness.ExecAsync(c, sql, Ct, values);
    }

    // ------------------------------------------------------------------ idempotent writes (Build item 7)

    [Fact]
    [Trait("Requirement", "FR-HRM-API-03")]
    [Trait("Requirement", "FR-HRM-OFF-06")]
    [Trait("Requirement", "FR-KRN-SYN-03")]
    public async Task FR_HRM_API_03_FR_HRM_OFF_06_the_same_key_ten_times_in_parallel_makes_one_result()
    {
        var phone = await PhoneAsync();
        var key = Key();
        var title = "parallel " + Guid.NewGuid().ToString("N")[..8];
        var replies = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => NoteAsync(phone, key, title)));

        Assert.All(replies, r => Assert.True(r.Status == HttpStatusCode.Created, r.Body));
        Assert.Equal(9, replies.Count(r => r.Header("Idempotent-Replayed") == "true")); // one first answer, nine repeats of it
        Assert.Single(replies.Select(r => r.Text("resultRef")).Distinct());
        Assert.All(replies, r => Assert.Equal("accepted", r.Text("outcome")));
        Assert.All(replies, r => Assert.NotNull(r.Header("X-Received-At")));
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from ntf.in_app_items where user_id = $1 and title = $2", Ct, phone.User, title)); // the action itself once
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from itg.client_actions where device_id = $1", Ct, phone.Device)); // and one receipt

        // The same key with another request is refused, never answered with the first result.
        var reused = await NoteAsync(phone, key, title + " changed");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reused.Status);
        Assert.Equal("errors.sync.idempotency_key_reused", reused.Text("title"));

        // A lost answer: the phone asks for the receipt of its key.
        var receipts = await SendAsync(HttpMethod.Get, $"/api/sync/receipts?key={key}", phone.Token);
        Assert.True(receipts.Status == HttpStatusCode.OK, receipts.Body);
        Assert.Equal(replies[0].Text("resultRef"), receipts.Json[0].GetProperty("resultRef").GetString());

        // A key from a browser is refused (receipts are per phone, R-711); a key on an endpoint that is not a mobile command too (never silently ignored).
        var browser = await SendAsync(HttpMethod.Post, "/api/test/sync/notes", fx.Token(C, user: phone.User), new { title = "web" }, Key());
        Assert.Equal("errors.sync.device_required", browser.Text("title"));
        var notCommand = await SendAsync(HttpMethod.Post, $"/api/iam/me/devices/{Guid.NewGuid()}/revoke", phone.Token, new { reason = "x" }, Key());
        Assert.Equal(HttpStatusCode.BadRequest, notCommand.Status);
        Assert.Equal("errors.sync.idempotency_not_supported", notCommand.Text("title"));
        var badKey = await NoteAsync(phone, "short", "x");
        Assert.Equal("errors.sync.idempotency_key_invalid", badKey.Text("title"));

        // Without a key the same endpoint is an ordinary call (FR-HRM-API-14): it runs and records nothing.
        var plain = await SendAsync(HttpMethod.Post, "/api/test/sync/notes", phone.Token, new { title = "plain" });
        Assert.Equal(HttpStatusCode.Created, plain.Status);
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from itg.client_actions where device_id = $1", Ct, phone.Device));

        // The receipt is never changed (database rule).
        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecAsync("update itg.client_actions set outcome = 'rejected' where device_id = $1", phone.Device));
        Assert.Equal("ck_client_actions_frozen", refused.ConstraintName);
    }

    // ------------------------------------------------------------------ timing (Build item 8)

    [Fact]
    [Trait("Requirement", "FR-HRM-OFF-08")]
    [Trait("Requirement", "FR-HRM-OFF-04")]
    [Trait("Requirement", "FR-HRM-OFF-14")]
    [Trait("Requirement", "FR-HRM-API-04")]
    [Trait("Requirement", "FR-KRN-SYN-06")]
    [Trait("Requirement", "FR-KRN-SYN-10")]
    public async Task FR_HRM_OFF_08_capture_time_and_receipt_time_are_kept_apart_and_judged_by_the_window_and_the_offline_rule()
    {
        var phone = await PhoneAsync();
        var now = h.Clock.UtcNow;

        // Offline is off until the customer sets the longest offline time: an action captured two hours ago is refused as needing a connection.
        var off = await NoteAsync(phone, Key(), "two hours", now.AddHours(-2));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, off.Status);
        Assert.Equal("errors.sync.online_only", off.Text("title"));

        var restoreOffline = await SettingAsync("itg.mobile.max_offline_hours", "48");
        try
        {
            var key = Key();
            var accepted = await NoteAsync(phone, key, "offline", now.AddHours(-2));
            Assert.True(accepted.Status == HttpStatusCode.Created, accepted.Body);
            Assert.Equal(now.AddHours(-2), DateTimeOffset.Parse(accepted.Text("capturedAt")!, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(now, DateTimeOffset.Parse(accepted.Text("receivedAt")!, System.Globalization.CultureInfo.InvariantCulture)); // the server's own time, kept apart (GHR-13)
            Assert.Equal(1L, await h.CountAsync(C, "select count(*) from itg.client_actions where idempotency_key = $1 and captured_at < received_at", Ct, key));

            // A command that needs the server is refused when it was queued offline; the refusal is recorded and repeated.
            var onlineKey = Key();
            var online = await NoteAsync(phone, onlineKey, "online", now.AddHours(-2), "/api/test/sync/online-notes");
            Assert.Equal("errors.sync.online_only", online.Text("title"));
            var again = await NoteAsync(phone, onlineKey, "online", now.AddHours(-2), "/api/test/sync/online-notes");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, again.Status);
            Assert.Equal("true", again.Header("Idempotent-Replayed"));
            Assert.Equal("rejected", again.Json.GetProperty("receipt").GetProperty("outcome").GetString());

            // Older than the 72-hour window: rejected; with the customer's "review" and a command that allows it, kept for review.
            var late = await NoteAsync(phone, Key(), "late", now.AddHours(-80));
            Assert.Equal("errors.sync.outside_backdating_window", late.Text("title"));
            var restoreReview = await SettingAsync("itg.sync.backdating_action", "\"review\"");
            try
            {
                var review = await NoteAsync(phone, Key(), "late review", now.AddHours(-80));
                Assert.True(review.Status == HttpStatusCode.Accepted, review.Body);
                Assert.Equal("in_review", review.Text("outcome"));
            }
            finally
            {
                await restoreReview();
            }

            // A capture later than now is refused; a phone clock two hours fast is taken out and flagged (OFF-14), and recorded on the phone.
            Assert.Equal("errors.sync.capture_in_future", (await NoteAsync(phone, Key(), "future", now.AddMinutes(10))).Text("title"));
            var fast = await NoteAsync(phone, Key(), "fast clock", now.AddHours(1.5), deviceTime: now.AddHours(2));
            Assert.True(fast.Status == HttpStatusCode.Created, fast.Body);
            Assert.True(fast.Json.GetProperty("clockFlagged").GetBoolean());
            Assert.Equal(7200, await ScalarAsync<int>("select clock_skew_seconds from iam.devices where id = $1", phone.Device));

            // A time the server cannot read is refused.
            var bad = await SendAsync(HttpMethod.Post, "/api/test/sync/notes", phone.Token, new { title = "x" }, Key(), headers: new Dictionary<string, string> { ["X-Captured-At"] = "yesterday" });
            Assert.Equal("errors.sync.header_invalid", bad.Text("title"));
        }
        finally
        {
            await restoreOffline();
        }
    }

    // ------------------------------------------------------------------ authority and employment at the capture time (Build item 8)

    [Fact]
    [Trait("Requirement", "FR-HRM-OFF-04")]
    [Trait("Requirement", "FR-HRM-API-05")]
    [Trait("Requirement", "FR-KRN-SYN-06")]
    public async Task FR_HRM_OFF_04_a_queued_action_is_judged_by_the_authority_and_employment_at_its_capture_time()
    {
        // The same customer behind a host with the real access engine and the test's employment reader.
        await using var real = await fx.StartAppAsync(SyncTestSupport.Map, Ct, services =>
        {
            Services(services, h.Clock);
            TestWorkforce.Register(services);
        }, realAccess: true);
        var restoreOffline = await SettingAsync("itg.mobile.max_offline_hours", "72");
        try
        {
            var today = DateOnly.FromDateTime(h.Clock.UtcNow.UtcDateTime);
            var captured = h.Clock.UtcNow.AddHours(-30); // a day or two ago
            var role = await RoleWithPermissionAsync(SyncTestSupport.Permission);

            // The person held the permission until yesterday: an action captured while they held it is accepted; one sent now without a capture time is refused.
            var (lost, lostName, _) = await h.ActiveUserAsync(C, Ct);
            await GrantAsync(lost, role, today.AddDays(-10), today);
            var lostPhone = await SignInAsync(lost, lostName);
            var atCapture = await NoteAsync(lostPhone, Key(), "held then", captured, app: real);
            Assert.True(atCapture.Status == HttpStatusCode.Created, atCapture.Body);
            var nowRefused = await NoteAsync(lostPhone, Key(), "not now", app: real);
            Assert.Equal(HttpStatusCode.Forbidden, nowRefused.Status);
            Assert.Equal("1", nowRefused.Header("Api-Version")); // S1.76a (R-1796): a refusal the filter records keeps the headers of every answer (FR-HRM-API-01)
            Assert.NotNull(nowRefused.Header("Api-Supported-Versions"));
            Assert.Equal(1L, await h.CountAsync(C, "select count(*) from itg.client_actions where device_id = $1 and outcome = 'rejected' and error_code = 'errors.access.forbidden'", Ct, lostPhone.Device));

            // A permission given today does not cover an action captured before it.
            var (gained, gainedName, _) = await h.ActiveUserAsync(C, Ct);
            await GrantAsync(gained, role, today, null);
            var gainedPhone = await SignInAsync(gained, gainedName);
            Assert.Equal(HttpStatusCode.Forbidden, (await NoteAsync(gainedPhone, Key(), "before the grant", captured, app: real)).Status);
            Assert.Equal(HttpStatusCode.Created, (await NoteAsync(gainedPhone, Key(), "after the grant", app: real)).Status);

            // An action captured before the person was hired is rejected; after the hire it is accepted.
            TestWorkforce.HiredOn[gained] = today;
            var beforeHire = await NoteAsync(gainedPhone, Key(), "before hire", captured, "/api/test/sync/hired-notes", app: real);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, beforeHire.Status);
            Assert.Equal("errors.sync.not_employed_at_capture", beforeHire.Text("title"));
            Assert.Equal(HttpStatusCode.Created, (await NoteAsync(gainedPhone, Key(), "after hire", h.Clock.UtcNow.AddMinutes(-1), "/api/test/sync/hired-notes", app: real)).Status);
        }
        finally
        {
            await restoreOffline();
        }
    }

    private async Task<Guid> RoleWithPermissionAsync(string permission)
    {
        var id = Guid.CreateVersion7();
        await ExecAsync("""
            insert into iam.roles (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by)
            values ($1, $2, '{"en":"Note taker"}', 'tenant', now(), $3, now(), $3)
            """, id, "r" + Guid.NewGuid().ToString("N")[..12], BaselineSeed.SystemUserId);
        await ExecAsync("insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = $2", id, permission);
        return id;
    }

    private Task GrantAsync(Guid user, Guid role, DateOnly from, DateOnly? to) => ExecAsync("""
        insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, valid_to, created_at, created_by, updated_at, updated_by)
        values ($1, $2, $3, null, 'test', $4, $5, now(), $6, now(), $6)
        """, Guid.CreateVersion7(), user, role, from, to, BaselineSeed.SystemUserId);

    // ------------------------------------------------------------------ conflicts and delta sync (Build item 9)

    [Fact]
    [Trait("Requirement", "FR-KRN-SYN-02")]
    [Trait("Requirement", "FR-KRN-SYN-04")]
    [Trait("Requirement", "FR-KRN-SYN-05")]
    [Trait("Requirement", "FR-KRN-SYN-11")]
    [Trait("Requirement", "FR-HRM-API-09")]
    [Trait("Requirement", "FR-HRM-API-08")]
    [Trait("Requirement", "FR-HRM-OFF-07")]
    public async Task FR_KRN_SYN_02_delta_sync_pages_resumes_by_token_never_sends_masked_fields_and_applies_the_conflict_rule()
    {
        var phone = await PhoneAsync();
        var other = await SignInAsync(phone.User, phone.Username); // signed in before the test clock moves on
        var ids = new List<string>();
        foreach (var n in new[] { "one", "two", "three" })
        {
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            ids.Add((await NoteAsync(phone, Key(), n)).Text("resultRef")!);
        }

        var entities = await SendAsync(HttpMethod.Get, "/api/sync/entities", phone.Token);
        Assert.Contains(entities.Json.EnumerateArray(), e => e.GetProperty("entity").GetString() == SyncTestSupport.Entity && e.GetProperty("conflict").GetString() == "last_write_wins");

        var first = await SendAsync(HttpMethod.Get, "/api/sync/test.notes?limit=2", phone.Token, headers: new Dictionary<string, string> { ["Accept-Encoding"] = "gzip" });
        Assert.True(first.Status == HttpStatusCode.OK, first.Body);
        Assert.Equal("gzip", first.Header("Content-Encoding")); // compressed (SYN-02)
        Assert.True(first.Json.GetProperty("reset").GetBoolean());
        Assert.True(first.Json.GetProperty("hasMore").GetBoolean());
        var rows = first.Json.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal("one", rows[0].GetProperty("data").GetProperty("title").GetString());
        Assert.DoesNotContain("private", first.Body, StringComparison.Ordinal); // the masked body never leaves the server (SYN-05)
        Assert.DoesNotContain("never sent", first.Body, StringComparison.Ordinal); // nor an undeclared column

        var second = await SendAsync(HttpMethod.Get, $"/api/sync/test.notes?token={first.Text("token")}", phone.Token);
        Assert.False(second.Json.GetProperty("reset").GetBoolean());
        Assert.False(second.Json.GetProperty("hasMore").GetBoolean());
        Assert.Equal(["three"], second.Json.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("data").GetProperty("title").GetString()));
        // The last page holds its position back by the overlap (itg.sync.settle_seconds, review S1.61b M1): once that time has passed, the next call sends the
        // recent window again once (the app applies a row it has as the same row), and then nothing.
        h.Clock.Advance(TimeSpan.FromSeconds(121));
        var third = await SendAsync(HttpMethod.Get, $"/api/sync/test.notes?token={second.Text("token")}", phone.Token);
        Assert.Equal(["one", "two", "three"], third.Json.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("data").GetProperty("title").GetString()));
        var settled = await SendAsync(HttpMethod.Get, $"/api/sync/test.notes?token={third.Text("token")}", phone.Token);
        Assert.Empty(settled.Json.GetProperty("rows").EnumerateArray());
        Assert.NotNull(await ScalarAsync<DateTime?>("select last_sync_at from iam.devices where id = $1", phone.Device));

        // A change under the conflict rule: the title (low risk, last write wins) applies though the note changed since; the body is a conflict with choices.
        var version = second.Json.GetProperty("rows")[0].GetProperty("data").GetProperty("version").GetInt64();
        await ExecAsync("update ntf.in_app_items set row_version = row_version + 1, updated_at = $2 where id = $1", Guid.Parse(ids[2]), h.Clock.UtcNow); // someone else changed it
        var stale = new Dictionary<string, string> { ["If-Match"] = $"\"{version}\"" };
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        var lww = await SendAsync(HttpMethod.Put, $"/api/test/sync/notes/{ids[2]}", phone.Token, new { title = "three changed" }, Key(), headers: stale);
        Assert.True(lww.Status == HttpStatusCode.OK, lww.Body);
        var conflictKey = Key();
        var conflict = await SendAsync(HttpMethod.Put, $"/api/test/sync/notes/{ids[2]}", phone.Token, new { body = "mine" }, conflictKey, headers: stale);
        Assert.Equal(HttpStatusCode.Conflict, conflict.Status);
        Assert.Equal("errors.sync.conflict", conflict.Text("title"));
        Assert.Equal(["keep_server", "resubmit"], conflict.Json.GetProperty("receipt").GetProperty("choices").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("last_write_wins", await ScalarAsync<string>("select conflict_rule from itg.client_actions where idempotency_key = $1 and outcome = 'conflict'", conflictKey));

        // The changed note comes with the next delta; an unchanged answer is 304 with its ETag (FR-HRM-API-08).
        var changed = await SendAsync(HttpMethod.Get, $"/api/sync/test.notes?token={settled.Text("token")}", phone.Token);
        Assert.Equal(["three changed"], changed.Json.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("data").GetProperty("title").GetString()));
        var policy = await SendAsync(HttpMethod.Get, "/api/iam/me/devices", phone.Token);
        var tag = policy.Header("ETag");
        Assert.NotNull(tag);
        Assert.Equal(HttpStatusCode.NotModified, (await SendAsync(HttpMethod.Get, "/api/iam/me/devices", phone.Token, headers: new Dictionary<string, string> { ["If-None-Match"] = tag! })).Status);

        // Another phone's token, a damaged token and an unknown entity are refused; a change of what the person may hold starts again.
        Assert.Equal("errors.sync.token_invalid", (await SendAsync(HttpMethod.Get, $"/api/sync/test.notes?token={third.Text("token")}", other.Token)).Text("title"));
        Assert.Equal("errors.sync.token_invalid", (await SendAsync(HttpMethod.Get, $"/api/sync/test.notes?token={third.Text("token")![..^4]}AAAA", phone.Token)).Text("title"));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, "/api/sync/test.unknown", phone.Token)).Status);
        SyncTestSupport.ScopeKeys[phone.User] = "team changed";
        var reset = await SendAsync(HttpMethod.Get, $"/api/sync/test.notes?token={third.Text("token")}", phone.Token);
        Assert.True(reset.Json.GetProperty("reset").GetBoolean());
        Assert.Equal(3, reset.Json.GetProperty("rows").GetArrayLength());

        // A browser has no phone: the sync is refused.
        Assert.Equal("errors.sync.device_required", (await SendAsync(HttpMethod.Get, "/api/sync/test.notes", fx.Token(C, user: phone.User))).Text("title"));
    }

    /// <summary>
    /// Review S1.61b M1: a change whose transaction commits after a later change was synced is still sent. The note is changed in a transaction that stays open
    /// while another note is created and synced; after the commit, the next sync carries the change.
    /// </summary>
    [Fact]
    [Trait("Requirement", "FR-KRN-SYN-02")]
    [Trait("Requirement", "FR-HRM-API-09")]
    public async Task S161b_M1_a_change_committed_after_a_later_one_is_still_synced()
    {
        var phone = await PhoneAsync();
        var x = Guid.Parse((await NoteAsync(phone, Key(), "x before")).Text("resultRef")!);
        var first = await SendAsync(HttpMethod.Get, "/api/sync/test.notes", phone.Token);
        Assert.Equal(["x before"], first.Json.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("data").GetProperty("title").GetString()));

        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await using (var slow = await h.OwnerAsync(C, Ct))
        {
            await using var tx = await slow.BeginTransactionAsync(Ct);
            await using (var update = new Npgsql.NpgsqlCommand("update ntf.in_app_items set title = 'x after', updated_at = $2, row_version = row_version + 1 where id = $1", slow, tx))
            {
                update.Parameters.Add(new Npgsql.NpgsqlParameter { Value = x });
                update.Parameters.Add(new Npgsql.NpgsqlParameter { Value = h.Clock.UtcNow });
                await update.ExecuteNonQueryAsync(Ct);
            }

            h.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(HttpStatusCode.Created, (await NoteAsync(phone, Key(), "y")).Status); // a later change, committed first
            var middle = await SendAsync(HttpMethod.Get, $"/api/sync/test.notes?token={first.Text("token")}", phone.Token);
            var titles = middle.Json.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("data").GetProperty("title").GetString()).ToList();
            Assert.Contains("y", titles);
            Assert.DoesNotContain("x after", titles); // not committed yet
            await tx.CommitAsync(Ct);

            var after = await SendAsync(HttpMethod.Get, $"/api/sync/test.notes?token={middle.Text("token")}", phone.Token);
            Assert.Contains("x after", after.Json.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("data").GetProperty("title").GetString()));
        }
    }

    /// <summary>
    /// Review S1.61b H1: more parallel keyed commands than the customer's connection pool holds, each keeping its transaction open, all succeed (the filter holds
    /// no connection across the command); parallel copies of one slow key still make one result.
    /// </summary>
    [Fact]
    [Trait("Requirement", "FR-HRM-API-03")]
    [Trait("Requirement", "FR-HRM-OFF-06")]
    [Trait("Requirement", "FR-KRN-SYN-03")]
    public async Task S161b_H1_a_burst_of_keyed_commands_larger_than_the_pool_never_exhausts_it()
    {
        var phones = new List<Phone>();
        for (var i = 0; i < 4; i++)
        {
            phones.Add(await PhoneAsync());
        }

        var tag = Guid.NewGuid().ToString("N")[..8];
        var distinct = phones.SelectMany((p, i) => Enumerable.Range(0, 20).Select(n => (Phone: p, Key: Key(), Title: $"burst {tag} {i}-{n}"))).ToList(); // 80 > pool of 20
        var sameKey = Key();
        var copies = Enumerable.Range(0, 10).Select(_ => (Phone: phones[0], Key: sameKey, Title: $"burst {tag} same")).ToList();
        var replies = await Task.WhenAll(distinct.Concat(copies).Select(r => NoteAsync(r.Phone, r.Key, r.Title, path: "/api/test/sync/slow-notes")));

        Assert.All(replies, r => Assert.True(r.Status == HttpStatusCode.Created, $"{(int)r.Status} {r.Body}"));
        Assert.Equal(81L, await h.CountAsync(C, "select count(*) from ntf.in_app_items where title like $1", Ct, $"burst {tag} %")); // 80 actions and the copied one once
        Assert.Single(replies.Skip(distinct.Count).Select(r => r.Text("resultRef")).Distinct());
        Assert.Equal(9, replies.Skip(distinct.Count).Count(r => r.Header("Idempotent-Replayed") == "true"));
        Assert.Equal(81L, await h.CountAsync(C, "select count(*) from itg.client_actions where device_id = any($1)", Ct, phones.Select(p => p.Device).ToArray()));
    }

    // ------------------------------------------------------------------ chunked uploads (Build item 10)

    [Fact]
    [Trait("Requirement", "FR-KRN-SYN-07")]
    [Trait("Requirement", "FR-KRN-DOC-13")]
    [Trait("Requirement", "FR-HRM-OFF-13")]
    public async Task FR_KRN_SYN_07_an_interrupted_upload_resumes_and_a_wrong_checksum_is_refused()
    {
        var phone = await PhoneAsync();
        var company = await ScalarAsync<Guid>("select id from org.companies order by created_at limit 1");
        var record = _book.Add(company, [phone.User], [phone.User]);
        var restore = await SettingAsync("itg.upload.chunk_bytes", "65536");
        try
        {
            var file = Png(200_000);
            var open = await OpenUploadAsync(phone, record, file, out var openKey);
            Assert.True(open.Status == HttpStatusCode.Created, open.Body);
            var id = Guid.Parse(open.Text("resultRef")!);
            Assert.Equal(id.ToString("D"), (await OpenUploadAsync(phone, record, file, openKey)).Text("resultRef")); // the open is a command: a retry is the same upload
            Assert.Equal(1L, await h.CountAsync(C, "select count(*) from itg.upload_sessions where device_id = $1", Ct, phone.Device));

            // Two of four pieces arrive, then the connection drops; the phone asks what is missing and resumes.
            Assert.Equal(HttpStatusCode.OK, (await ChunkAsync(phone, id, 0, file)).Status);
            Assert.Equal(HttpStatusCode.OK, (await ChunkAsync(phone, id, 1, file)).Status);
            var state = await SendAsync(HttpMethod.Get, $"/api/sync/uploads/{id}", phone.Token);
            Assert.Equal([2, 3], state.Json.GetProperty("missing").EnumerateArray().Select(e => e.GetInt32()));
            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, $"/api/sync/uploads/{id}/complete", phone.Token)).Status); // not all pieces yet
            Assert.Equal(HttpStatusCode.OK, (await ChunkAsync(phone, id, 1, file)).Status); // the same piece again changes nothing
            var other = Piece(Png(200_000), 1);
            Assert.Equal("errors.sync.upload.chunk_mismatch", (await ChunkAsync(phone, id, 1, other, Sha(other))).Text("title"));
            Assert.Equal("errors.sync.upload.checksum_mismatch", (await ChunkAsync(phone, id, 2, Piece(file, 2), new string('0', 64))).Text("title")); // damaged on the way
            Assert.Equal("errors.sync.upload.chunk_length", (await ChunkAsync(phone, id, 2, Piece(file, 2)[..100], Sha(Piece(file, 2)[..100]))).Text("title"));
            Assert.Equal(HttpStatusCode.OK, (await ChunkAsync(phone, id, 2, file)).Status);
            Assert.Equal(HttpStatusCode.OK, (await ChunkAsync(phone, id, 3, file)).Status);

            // The pieces are sealed in the file store, never kept in the clear.
            var stored = Directory.EnumerateFiles(_files, "*", SearchOption.AllDirectories).Where(f => f.Contains(id.ToString("N"), StringComparison.Ordinal)).ToList();
            Assert.Equal(4, stored.Count);
            Assert.DoesNotContain(stored, f => File.ReadAllBytes(f).AsSpan().IndexOf(Piece(file, 1).AsSpan(0, 64)) >= 0);

            var done = await SendAsync(HttpMethod.Post, $"/api/sync/uploads/{id}/complete", phone.Token);
            Assert.True(done.Status == HttpStatusCode.OK, done.Body);
            var fileId = Guid.Parse(done.Text("fileId")!);
            Assert.Equal(200_000L, await ScalarAsync<long>("select size_bytes from doc.files where id = $1", fileId));
            Assert.Equal(Sha(file), await ScalarAsync<string>("select checksum from doc.files where id = $1", fileId));
            Assert.Equal(fileId.ToString(), (await SendAsync(HttpMethod.Post, $"/api/sync/uploads/{id}/complete", phone.Token)).Text("fileId")); // again: the same file
            Assert.DoesNotContain(Directory.EnumerateFiles(_files, "*", SearchOption.AllDirectories), f => f.Contains(id.ToString("N"), StringComparison.Ordinal)); // pieces removed

            // A whole file that does not match its declared checksum is refused and the upload ends.
            var wrong = await SendAsync(HttpMethod.Post, "/api/sync/uploads", phone.Token, new { ownerType = Documents.TestRecordBook.OwnerType, ownerId = record, fileName = "b.png", size = 1000, sha256 = new string('a', 64) }, Key());
            var wrongId = Guid.Parse(wrong.Text("resultRef")!);
            var small = Png(1000);
            Assert.Equal(HttpStatusCode.OK, (await ChunkAsync(phone, wrongId, 0, small, chunkBytes: 65536)).Status);
            var refused = await SendAsync(HttpMethod.Post, $"/api/sync/uploads/{wrongId}/complete", phone.Token);
            Assert.Equal("errors.sync.upload.checksum_mismatch", refused.Text("title"));
            Assert.Equal("aborted", await ScalarAsync<string>("select status from itg.upload_sessions where id = $1", wrongId));

            // A record the person may not attach files to is refused at the open; another phone never sees the upload.
            var closed = _book.Add(company, [phone.User], []);
            Assert.Equal(HttpStatusCode.Forbidden, (await OpenUploadAsync(phone, closed, file, out _)).Status);
            var second = await SignInAsync(phone.User, phone.Username);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/sync/uploads/{id}", second.Token)).Status);

            // A phone keeps at most itg.upload.max_open_per_device uploads open (review S1.61b L5).
            var restoreOpen = await SettingAsync("itg.upload.max_open_per_device", "1");
            try
            {
                var busy = await PhoneAsync(); // another person: a further phone of this one would end an earlier phone's session
                var own = _book.Add(company, [busy.User], [busy.User]);
                Assert.Equal(HttpStatusCode.Created, (await OpenUploadAsync(busy, own, file, out _)).Status);
                var over = await OpenUploadAsync(busy, own, file, out _);
                Assert.Equal(HttpStatusCode.TooManyRequests, over.Status);
                Assert.Equal("errors.sync.upload.too_many_open", over.Text("title"));
            }
            finally
            {
                await restoreOpen();
            }

            // An unfinished upload expires by the job and its pieces go.
            var leftOpen = await OpenUploadAsync(phone, record, file, out _);
            Assert.True(leftOpen.Status == HttpStatusCode.Created, leftOpen.Body);
            var left = Guid.Parse(leftOpen.Text("resultRef")!);
            Assert.Equal(HttpStatusCode.OK, (await ChunkAsync(phone, left, 0, file)).Status);
            h.Clock.Advance(TimeSpan.FromHours(25));
            await using var rig = await JobRig.ForExistingAsync(fx, C, h.Clock, Ct);
            var worker = rig.Worker(extra: s => Documents.DocumentTestServices.Register(s, _files));
            await rig.QueueAsync("kernel.upload_expiry", ct: Ct);
            await rig.RunUntilIdleAsync(worker, Ct);
            Assert.Equal("expired", await ScalarAsync<string>("select status from itg.upload_sessions where id = $1", left));
            Assert.DoesNotContain(Directory.EnumerateFiles(_files, "*", SearchOption.AllDirectories), f => f.Contains(left.ToString("N"), StringComparison.Ordinal));
        }
        finally
        {
            await restore();
        }
    }

    private Task<Reply> OpenUploadAsync(Phone phone, Guid record, byte[] file, out string key)
    {
        key = Key();
        return OpenUploadAsync(phone, record, file, key);
    }

    private Task<Reply> OpenUploadAsync(Phone phone, Guid record, byte[] file, string key) =>
        SendAsync(HttpMethod.Post, "/api/sync/uploads", phone.Token, new { ownerType = Documents.TestRecordBook.OwnerType, ownerId = record, fileName = "photo.png", size = file.Length, sha256 = Sha(file) }, key);

    private Task<Reply> ChunkAsync(Phone phone, Guid id, int index, byte[] fileOrPiece, string? sha = null, int chunkBytes = 65536)
    {
        var piece = sha is null && fileOrPiece.Length > chunkBytes ? Piece(fileOrPiece, index, chunkBytes) : fileOrPiece;
        var content = new ByteArrayContent(piece);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return SendAsync(HttpMethod.Put, $"/api/sync/uploads/{id}/chunks/{index}", phone.Token, content: content,
            headers: new Dictionary<string, string> { ["X-Chunk-Sha256"] = sha ?? Sha(piece) });
    }

    private static byte[] Piece(byte[] file, int index, int chunkBytes = 65536) => file.AsSpan(index * chunkBytes, Math.Min(chunkBytes, file.Length - (index * chunkBytes))).ToArray();

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>A file the attachment checks accept as an image (PNG signature) with random content.</summary>
    private static byte[] Png(int size)
    {
        var bytes = RandomNumberGenerator.GetBytes(size);
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(bytes, 0);
        return bytes;
    }

    // ------------------------------------------------------------------ many phones at once (S1.76c, R-1812, R-1813)

    /// <summary>
    /// Putting a file together holds one connection for the upload and needs others for the attachment service: more phones finishing at once than the customer's pool holds connections took them all and
    /// waited for each other until they timed out. They now take turns (the lanes of phone writes) and every file is stored once.
    /// </summary>
    [Fact]
    [Trait("Requirement", "FR-HRM-OFF-13")]
    [Trait("Requirement", "FR-HRM-API-07")]
    public async Task FR_HRM_OFF_13_S176c_more_uploads_finishing_at_once_than_the_pool_has_connections_are_all_stored()
    {
        const int uploads = 40; // twice the pool of 20
        var company = await ScalarAsync<Guid>("select id from org.companies order by created_at limit 1");
        var open = new List<(Phone Phone, Guid Id)>();
        for (var p = 0; p < uploads / 10; p++) // a phone keeps at most ten open
        {
            var phone = await PhoneAsync();
            var record = _book.Add(company, [phone.User], [phone.User]);
            for (var i = 0; i < 10; i++)
            {
                var file = Png(1_000 + (p * 10) + i);
                var opened = await OpenUploadAsync(phone, record, file, out _);
                Assert.True(opened.Status == HttpStatusCode.Created, opened.Body);
                var id = Guid.Parse(opened.Text("resultRef")!);
                Assert.Equal(HttpStatusCode.OK, (await ChunkAsync(phone, id, 0, file)).Status);
                open.Add((phone, id));
            }
        }

        var done = await Task.WhenAll(open.Select(u => SendAsync(HttpMethod.Post, $"/api/sync/uploads/{u.Id}/complete", u.Phone.Token)));
        Assert.All(done, r => Assert.True(r.Status == HttpStatusCode.OK, $"{(int)r.Status} {r.Body}"));
        Assert.Equal(uploads, done.Select(r => r.Text("fileId")).Distinct().Count());
    }

    /// <summary>
    /// The pipeline itself takes the lanes (review S1.76c M2) and the wait for one is no difference of the phone's clock (M1): with every lane held, a phone's command and the end of its upload wait
    /// while reads go on and a browser is answered at once; 25 seconds later both are done, and the command's receipt keeps the moment it arrived and the moment it was made.
    /// </summary>
    [Fact]
    [Trait("Requirement", "FR-HRM-API-07")]
    [Trait("Requirement", "FR-HRM-OFF-08")]
    public async Task FR_HRM_API_07_S176c_a_command_and_an_uploads_end_wait_for_a_lane_and_the_wait_never_moves_the_capture_time()
    {
        var lanes = Assert.IsType<PhoneWriteLanes>(h.App.Services.GetRequiredService<IPhoneWriteLanes>());
        var phone = await PhoneAsync();
        var file = Png(2_000);
        var record = _book.Add(await ScalarAsync<Guid>("select id from org.companies order by created_at limit 1"), [phone.User], [phone.User]);
        var upload = Guid.Parse((await OpenUploadAsync(phone, record, file, out _)).Text("resultRef")!);
        Assert.Equal(HttpStatusCode.OK, (await ChunkAsync(phone, upload, 0, file)).Status);

        var made = h.Clock.UtcNow;
        var key = Key();
        var held = await HoldLanesAsync(lanes, h.App);
        Task<Reply> note, completed;
        try
        {
            note = NoteAsync(phone, key, "in the queue", made, deviceTime: made); // the phone's clock is exactly right
            completed = SendAsync(HttpMethod.Post, $"/api/sync/uploads/{upload}/complete", phone.Token);
            while (lanes.Waiting(C) < 2)
            {
                Assert.False(note.IsCompleted || completed.IsCompleted, "answered without a lane");
                await Task.Delay(10, Ct);
            }

            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/sync/entities", phone.Token)).Status); // reads take no lane
            var browser = await SendAsync(HttpMethod.Post, "/api/test/sync/notes", fx.Token(C, user: phone.User), new { title = "browser" }, Key());
            Assert.Equal((HttpStatusCode.BadRequest, "errors.sync.device_required"), (browser.Status, browser.Text("title"))); // refused without waiting
            Assert.False(note.IsCompleted || completed.IsCompleted);
            h.Clock.Advance(TimeSpan.FromSeconds(25));
        }
        finally
        {
            held.ForEach(l => l.Dispose());
        }

        Assert.Equal(HttpStatusCode.Created, (await note).Status);
        Assert.Equal(HttpStatusCode.OK, (await completed).Status);
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from itg.client_actions where device_id = $1 and idempotency_key = $2 and received_at = $3 and clock_skew_seconds = 0", Ct, phone.Device, key, made));
        Assert.Equal(0, await ScalarAsync<int>("select clock_skew_seconds from iam.devices where id = $1", phone.Device));
    }

    /// <summary>With no lane free in time the phone is told to come back; nothing is kept of the action, and the same key works afterwards (review S1.76c M2).</summary>
    [Fact]
    [Trait("Requirement", "FR-HRM-API-07")]
    public async Task FR_HRM_API_07_S176c_a_busy_answer_leaves_no_receipt_and_the_same_key_is_taken_later()
    {
        await using var app = await fx.StartAppAsync(SyncTestSupport.Map, Ct, services =>
        {
            Services(services, h.Clock);
            services.RemoveAll<IPhoneWriteLanes>();
            services.AddSingleton<IPhoneWriteLanes>(sp => new PhoneWriteLanes(sp.GetRequiredService<ControlPlaneOptions>(), TimeSpan.Zero)); // no waiting
        });
        var phone = await PhoneAsync();
        var key = Key();
        var held = await HoldLanesAsync((PhoneWriteLanes)app.Services.GetRequiredService<IPhoneWriteLanes>(), app);
        var busy = await NoteAsync(phone, key, "too many at once", app: app);
        Assert.Equal((HttpStatusCode.TooManyRequests, "errors.api.rate_limited", "busy", "5"), (busy.Status, busy.Text("title"), busy.Text("limit"), busy.Header("Retry-After")));
        Assert.Equal(0L, await h.CountAsync(C, "select count(*) from itg.client_actions where device_id = $1", Ct, phone.Device));

        held.ForEach(l => l.Dispose());
        var done = await NoteAsync(phone, key, "too many at once", app: app);
        Assert.Equal(HttpStatusCode.Created, done.Status);
        Assert.Null(done.Header("Idempotent-Replayed"));
    }

    /// <summary>Takes every lane of the customer on this host.</summary>
    private async Task<List<IDisposable>> HoldLanesAsync(PhoneWriteLanes lanes, Microsoft.AspNetCore.Builder.WebApplication app)
    {
        var held = new List<IDisposable>();
        for (var i = PhoneWriteLanes.LanesFor(app.Services.GetRequiredService<ControlPlaneOptions>().MaxPoolSizePerTenant); i > 0; i--)
        {
            held.Add((await lanes.EnterAsync(C, PhoneWriteKind.Command, Ct))!);
        }

        return held;
    }

    /// <summary>Queues <paramref name="messages"/> pushes for a new phone; whatever other tests left waiting is taken out of the queue first.</summary>
    private async Task<string> QueuePushesAsync(int messages)
    {
        var phone = await PhoneAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/ntf/push-tokens", phone.Token, new { provider = RecordingPushProvider.ProviderCode, token = "tok-" + Guid.NewGuid().ToString("N") })).Status);
        await ExecAsync("update ntf.outbound_messages set status = 'failed' where channel = 'push' and status = 'queued'");
        var batch = "b" + Guid.NewGuid().ToString("N");
        await ExecAsync("""
            insert into ntf.outbound_messages (id, created_at, channel, recipient, payload, dedup_key, attempts, status, user_id, event_code, created_by, updated_at, updated_by, row_version)
            select gen_random_uuid(), $5, 'push', t.id::text, '{"titleKey":"notifications.push.test"}'::jsonb, $4 || '-' || g, 0, 'queued', t.user_id, 'test', $1, $5, $1, 1
            from ntf.push_tokens t cross join generate_series(1, $3) g where t.device_id = $2
            """, BaselineSeed.SystemUserId, phone.Device, messages, batch, h.Clock.UtcNow);
        return batch;
    }

    private Task<long> PushesAsync(string batch, string where) => h.CountAsync(C, $"select count(*) from ntf.outbound_messages where dedup_key like $1 || '-%' and {where}", Ct, batch);

    /// <summary>
    /// The provider's limit costs no alert (review S1.76c H1): with 100 a minute and more than one page waiting, every run sends what the limit allows and ends, and nothing loses a try. Before the
    /// fix 200 of the 700 were given up.
    /// </summary>
    [Fact]
    [Trait("Requirement", "FR-KRN-NTF-08")]
    public async Task FR_KRN_NTF_08_S176c_a_rate_limit_costs_no_message_a_try()
    {
        var batch = await QueuePushesAsync(700);
        var provider = new TroubledPushProvider(h.Clock) { PerMinute = 100 };
        await using var rig = await JobRig.ForExistingAsync(fx, C, h.Clock, Ct);
        var worker = rig.Provider(extra: s => s.AddSingleton<IPushProvider>(provider)).GetRequiredService<JobWorker>();
        for (var minute = 1; minute <= 7; minute++)
        {
            await rig.QueueAsync("kernel.push_send", ct: Ct);
            await rig.RunUntilIdleAsync(worker, Ct);
            Assert.Equal(minute * 100L, await PushesAsync(batch, "status = 'sent'"));
            h.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Equal(700L, await PushesAsync(batch, "status = 'sent' and attempts = 1"));
    }

    /// <summary>
    /// A provider that is down for 20 minutes (review S1.76c H1): each run asks it with one group and ends, so the queue keeps its tries and goes out when the provider is back. Before the fix all
    /// 1,000 were given up. A group a minute can lose at most the few messages that used up their five tries.
    /// </summary>
    [Fact]
    [Trait("Requirement", "FR-KRN-NTF-08")]
    public async Task FR_KRN_NTF_08_S176c_an_outage_of_the_provider_does_not_spend_the_queues_tries()
    {
        var batch = await QueuePushesAsync(1_000);
        var provider = new TroubledPushProvider(h.Clock) { Down = true };
        await using var rig = await JobRig.ForExistingAsync(fx, C, h.Clock, Ct);
        var worker = rig.Provider(extra: s => s.AddSingleton<IPushProvider>(provider)).GetRequiredService<JobWorker>();
        async Task RunAsync()
        {
            await rig.QueueAsync("kernel.push_send", ct: Ct);
            await rig.RunUntilIdleAsync(worker, Ct);
            h.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        for (var minute = 1; minute <= 20; minute++)
        {
            await RunAsync();
            Assert.Equal(minute * PushSendJob.AtOnce, provider.Calls); // one group a run
        }

        provider.Down = false;
        for (var minute = 0; minute < 10 && await PushesAsync(batch, "status = 'queued'") > 0; minute++)
        {
            await RunAsync();
        }

        var dead = await PushesAsync(batch, "status = 'dead'");
        Assert.InRange(dead, 0, 20 * PushSendJob.AtOnce / 5);
        Assert.Equal(1_000 - dead, await PushesAsync(batch, "status = 'sent'"));
    }

    /// <summary>A message nobody could take for a day is given up, so an outage of days does not end in old alerts (review S1.76c H1).</summary>
    [Fact]
    [Trait("Requirement", "FR-KRN-NTF-08")]
    public async Task FR_KRN_NTF_08_S176c_a_message_that_waited_a_day_without_a_try_is_given_up_and_a_younger_one_goes_out()
    {
        var batch = await QueuePushesAsync(2);
        await ExecAsync("update ntf.outbound_messages set updated_at = $2 where dedup_key = $1 || '-1'", batch, h.Clock.UtcNow.AddHours(-25));
        await ExecAsync("update ntf.outbound_messages set updated_at = $2 where dedup_key = $1 || '-2'", batch, h.Clock.UtcNow.AddHours(-23));
        await using var rig = await JobRig.ForExistingAsync(fx, C, h.Clock, Ct);
        await rig.QueueAsync("kernel.push_send", ct: Ct);
        await rig.RunUntilIdleAsync(rig.Provider(extra: RecordingPushProvider.Register).GetRequiredService<JobWorker>(), Ct);
        Assert.Equal(1L, await PushesAsync(batch, "dedup_key like '%-1' and status = 'dead' and error = 'expired' and attempts = 0"));
        Assert.Equal(1L, await PushesAsync(batch, "dedup_key like '%-2' and status = 'sent'"));
    }

    /// <summary>A worker that is stopped while one of a group's calls is open records the answers it has: the next worker sends only that one and the rest (review S1.76c L1).</summary>
    [Fact]
    [Trait("Requirement", "FR-KRN-NTF-08")]
    public async Task FR_KRN_NTF_08_S176c_a_stopped_worker_sends_no_alert_twice()
    {
        var batch = await QueuePushesAsync(40);
        var provider = new TroubledPushProvider(h.Clock) { HangsOnce = true };
        await using var rig = await JobRig.ForExistingAsync(fx, C, h.Clock, Ct);
        void Register(IServiceCollection s) => s.AddSingleton<IPushProvider>(provider);
        var stopped = rig.Provider(extra: Register).GetRequiredService<JobWorker>();
        await rig.QueueAsync("kernel.push_send", ct: Ct);
        await rig.PollAsync(stopped, Ct);
        while (provider.Delivered.Count < PushSendJob.AtOnce - 1)
        {
            await Task.Delay(10, Ct);
        }

        await stopped.KillAsync();
        Assert.Equal(PushSendJob.AtOnce - 1L, await PushesAsync(batch, "status = 'sent'"));
        Assert.Equal(40L - PushSendJob.AtOnce + 1, await PushesAsync(batch, "status = 'queued' and attempts = 0")); // the open call's message lost no try

        h.Clock.Advance(TimeSpan.FromMinutes(5)); // its lease ends
        await rig.RunUntilIdleAsync(rig.Provider(extra: Register).GetRequiredService<JobWorker>(), Ct);
        Assert.Equal(40L, await PushesAsync(batch, "status = 'sent'"));
        Assert.Equal(40, provider.Delivered.Count);
        Assert.Equal(40, provider.Delivered.Distinct().Count());
    }

    /// <summary>One run of the push job empties the queue, however long it is (it stopped after 500 messages, one run a minute), and hands every message over once.</summary>
    [Fact]
    [Trait("Requirement", "FR-KRN-NTF-08")]
    public async Task FR_KRN_NTF_08_S176c_one_run_of_the_push_job_empties_a_queue_of_more_than_one_page()
    {
        const int messages = 1_203;
        var phone = await PhoneAsync();
        var secret = "tok-" + Guid.NewGuid().ToString("N");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/ntf/push-tokens", phone.Token, new { provider = RecordingPushProvider.ProviderCode, token = secret })).Status);
        await ExecAsync("""
            insert into ntf.outbound_messages (id, created_at, channel, recipient, payload, dedup_key, attempts, status, user_id, event_code, created_by, updated_at, updated_by, row_version)
            select gen_random_uuid(), now(), 'push', t.id::text, '{"titleKey":"notifications.push.test"}'::jsonb, 'page-' || t.id || '-' || g, 0, 'queued', t.user_id, 'test', $1, now(), $1, 1
            from ntf.push_tokens t cross join generate_series(1, $3) g where t.device_id = $2
            """, BaselineSeed.SystemUserId, phone.Device, messages);
        await using var rig = await JobRig.ForExistingAsync(fx, C, h.Clock, Ct);
        await rig.QueueAsync("kernel.push_send", ct: Ct);
        await rig.RunUntilIdleAsync(rig.Provider(extra: RecordingPushProvider.Register).GetRequiredService<JobWorker>(), Ct);

        var sent = RecordingPushProvider.Sent.Where(m => m.Token == secret).ToList();
        Assert.Equal(messages, sent.Count);
        Assert.Equal(messages, sent.Select(m => m.NotificationId).Distinct().Count()); // each once
        Assert.Equal((long)messages, await h.CountAsync(C, "select count(*) from ntf.outbound_messages where dedup_key like 'page-%' and status = 'sent' and attempts = 1", Ct));
    }

    /// <summary>Part G12 (R-3640, R-3641): a person switches phone alerts off by group (a choice made for "system" holds for the groups split from it), quiet hours hold an alert, a mandatory notice ignores both.</summary>
    [Fact]
    [Trait("Requirement", "FR-HRM-NTF-04")]
    [Trait("Requirement", "FR-KRN-NTF-04")]
    public async Task FR_HRM_NTF_04_FR_KRN_NTF_04_G12_phone_alerts_follow_the_persons_choice_and_quiet_hours()
    {
        var phone = await PhoneAsync();
        await ExecAsync("update iam.users set time_zone = 'UTC' where id = $1", phone.User);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/ntf/push-tokens", phone.Token, new { provider = RecordingPushProvider.ProviderCode, token = "tok-" + Guid.NewGuid().ToString("N") })).Status);
        // The answer to a request (an optional notice, pushed with the general title "request"): the choice and the hours apply.
        async Task<long> RaiseAsync()
        {
            var before = await h.CountAsync(C, "select count(*) from ntf.outbound_messages where channel = 'push' and user_id = $1", Ct, phone.User);
            await ExecAsync("""
                insert into wf.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload, headers, published_at)
                values ($1, now(), 'kernel.workflow.instance_completed', 'wf.workflow_instance', $1,
                  jsonb_build_object('recipients', jsonb_build_array($2::text), 'requester_user_id', $2::text, 'outcome', 'approved', 'document_type', 'test.request', 'link', '/approvals'), '{}'::jsonb, null)
                """, Guid.CreateVersion7(), phone.User.ToString());
            await using var rig = await JobRig.ForExistingAsync(fx, C, h.Clock, Ct);
            foreach (var _ in await rig.Provider(extra: RecordingPushProvider.Register).GetRequiredService<EventDispatcher>().DispatchOnceAsync(C, Ct))
            {
            }

            return await h.CountAsync(C, "select count(*) from ntf.outbound_messages where channel = 'push' and user_id = $1", Ct, phone.User) - before;
        }

        async Task ChooseAsync(object body) => Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/ntf/centre/preferences", phone.Token, body)).Status);

        Assert.Equal(1, await RaiseAsync());
        Assert.Equal("notifications.push.request", await ScalarAsync<string>("select payload ->> 'titleKey' from ntf.outbound_messages where channel = 'push' and user_id = $1 order by created_at desc, id desc limit 1", phone.User));
        await ChooseAsync(new { preferences = new[] { new { eventGroup = "my_requests", channel = "push", enabled = false } } });
        Assert.Equal(0, await RaiseAsync());
        await ChooseAsync(new { preferences = new[] { new { eventGroup = "system", channel = "push", enabled = false } } });

        // What was chosen for "system" holds for a group split from it until the person chooses for that group.
        var view = await SendAsync(HttpMethod.Get, "/api/ntf/centre/preferences", phone.Token);
        bool On(string group, string channel) => view.Json.GetProperty("preferences").EnumerateArray().Single(p => p.GetProperty("eventGroup").GetString() == group && p.GetProperty("channel").GetString() == channel).GetProperty("enabled").GetBoolean();
        Assert.False(On("pay", "push"));
        Assert.True(On("pay", "email"));
        Assert.True(On("approvals", "push"));
        Assert.Equal("Time and attendance", view.Json.GetProperty("groupNames").GetProperty("time").GetProperty("en").GetString());
        await ChooseAsync(new { preferences = new[] { new { eventGroup = "pay", channel = "push", enabled = true } } });
        view = await SendAsync(HttpMethod.Get, "/api/ntf/centre/preferences", phone.Token);
        Assert.True(On("pay", "push"));
        Assert.False(On("time", "push"));

        // Quiet hours hold the alert to their end.
        var now = h.Clock.UtcNow;
        var ends = now.AddHours(2);
        await ChooseAsync(new
        {
            preferences = new[] { new { eventGroup = "my_requests", channel = "push", enabled = true } },
            quietHours = new { enabled = true, from = now.AddHours(-1).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), to = ends.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) },
        });
        Assert.Equal(1, await RaiseAsync());
        var held = await ScalarAsync<DateTime>("select max(next_attempt_at) from ntf.outbound_messages where channel = 'push' and user_id = $1", phone.User);
        Assert.InRange((held - ends.UtcDateTime).TotalMinutes, -1, 0);

        // A mandatory notice (a new phone on the account) ignores both.
        await ChooseAsync(new { preferences = new[] { new { eventGroup = "system", channel = "push", enabled = false } } });
        var rule = Guid.CreateVersion7();
        await ExecAsync("""
            insert into ntf.subscriptions (id, event_code, audience, channels, company_id, is_mandatory, name, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, 'iam.device.registered', jsonb_build_object('users', jsonb_build_array($2::text)), array['push'], null, false, 'push test', now(), $3, now(), $3, 1)
            """, rule, phone.User.ToString(), BaselineSeed.SystemUserId);
        await SignInAsync(phone.User, phone.Username);
        await using (var rig = await JobRig.ForExistingAsync(fx, C, h.Clock, Ct))
        {
            foreach (var _ in await rig.Provider(extra: RecordingPushProvider.Register).GetRequiredService<EventDispatcher>().DispatchOnceAsync(C, Ct))
            {
            }
        }

        Assert.True(await h.CountAsync(C, "select count(*) from ntf.outbound_messages where channel = 'push' and user_id = $1 and event_code = 'iam.device.registered' and next_attempt_at is null", Ct, phone.User) > 0);
        await ExecAsync("delete from ntf.subscriptions where id = $1", rule);
    }

    // ------------------------------------------------------------------ push tokens (Build item 11)

    [Fact]
    [Trait("Requirement", "FR-KRN-NTF-08")]
    [Trait("Requirement", "FR-HRM-NTF-15")]
    [Trait("Requirement", "FR-HRM-API-13")]
    public async Task FR_KRN_NTF_08_push_tokens_are_sealed_follow_the_phone_and_push_carries_only_a_title_key_and_a_link()
    {
        var phone = await PhoneAsync();
        var secret = "tok-" + Guid.NewGuid().ToString("N");
        Assert.Equal("errors.ntf.push.provider_unknown", (await SendAsync(HttpMethod.Put, "/api/ntf/push-tokens", phone.Token, new { provider = "fcm", token = secret })).Text("title")); // none ships (R-716)
        var put = await SendAsync(HttpMethod.Put, "/api/ntf/push-tokens", phone.Token, new { provider = RecordingPushProvider.ProviderCode, token = secret });
        Assert.True(put.Status == HttpStatusCode.OK, put.Body);
        Assert.DoesNotContain(secret, put.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, (await SendAsync(HttpMethod.Get, "/api/ntf/push-tokens", phone.Token)).Body, StringComparison.Ordinal);
        var stored = await ScalarAsync<byte[]>("select token from ntf.push_tokens where device_id = $1", phone.Device);
        Assert.True(stored.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)) < 0); // sealed, never in the clear

        // The person's rule adds push to the "new phone" notice; a second phone registers and the first phone's token is told.
        var rule = Guid.CreateVersion7();
        await ExecAsync("""
            insert into ntf.subscriptions (id, event_code, audience, channels, company_id, is_mandatory, name, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, 'iam.device.registered', jsonb_build_object('users', jsonb_build_array($2::text)), array['push'], null, false, 'push test', now(), $3, now(), $3, 1)
            """, rule, phone.User.ToString(), BaselineSeed.SystemUserId);
        try
        {
            var second = await SignInAsync(phone.User, phone.Username);
            await using var rig = await JobRig.ForExistingAsync(fx, C, h.Clock, Ct);
            var provider = rig.Provider(extra: RecordingPushProvider.Register);
            foreach (var _ in await provider.GetRequiredService<EventDispatcher>().DispatchOnceAsync(C, Ct))
            {
            }

            var before = RecordingPushProvider.Sent.Count;
            await rig.QueueAsync("kernel.push_send", ct: Ct);
            await rig.RunUntilIdleAsync(provider.GetRequiredService<JobWorker>(), Ct);
            var sent = RecordingPushProvider.Sent.Skip(before).Where(m => m.Token == secret).ToList();
            // The rule tells the person of every phone registered in the customer (earlier tests' too): one push per notice, each a key and a link only.
            var queued = await h.CountAsync(C, "select count(*) from ntf.outbound_messages where channel = 'push' and recipient = (select id::text from ntf.push_tokens where device_id = $1)", Ct, phone.Device);
            Assert.True(queued >= 2, $"queued {queued}"); // at least the first phone's own notice and the second phone's
            Assert.Equal(queued, sent.Count);
            Assert.All(sent, m => Assert.Equal("notifications.push.iam.device.registered", m.TitleKey)); // no text or personal data
            Assert.Equal(0L, await h.CountAsync(C, "select count(*) from ntf.outbound_messages where channel = 'push' and status <> 'sent' and recipient = (select id::text from ntf.push_tokens where device_id = $1)", Ct, phone.Device));
            _ = await provider.GetRequiredService<EventDispatcher>().DispatchOnceAsync(C, Ct); // a second dispatch adds nothing
            Assert.Equal(queued, await h.CountAsync(C, "select count(*) from ntf.outbound_messages where channel = 'push' and recipient = (select id::text from ntf.push_tokens where device_id = $1)", Ct, phone.Device));

            // The same token registered on the second phone ends it on the first (a phone passed on).
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/ntf/push-tokens", second.Token, new { provider = RecordingPushProvider.ProviderCode, token = secret })).Status);
            Assert.Equal("moved", await ScalarAsync<string>("select end_reason from ntf.push_tokens where device_id = $1", phone.Device));

            // Provider feedback: an invalid token ends.
            var bad = "invalid-" + Guid.NewGuid().ToString("N");
            var third = await SignInAsync(phone.User, phone.Username);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/ntf/push-tokens", third.Token, new { provider = RecordingPushProvider.ProviderCode, token = bad })).Status);
            await ExecAsync("""
                insert into ntf.outbound_messages (id, created_at, channel, recipient, payload, dedup_key, attempts, status, user_id, event_code, created_by, updated_at, updated_by, row_version)
                select $1, now(), 'push', id::text, '{"titleKey":"notifications.push.test"}'::jsonb, $1::text, 0, 'queued', user_id, 'test', $2, now(), $2, 1 from ntf.push_tokens where device_id = $3
                """, Guid.CreateVersion7(), BaselineSeed.SystemUserId, third.Device);
            await rig.QueueAsync("kernel.push_send", ct: Ct);
            await rig.RunUntilIdleAsync(provider.GetRequiredService<JobWorker>(), Ct);
            Assert.Equal("invalid", await ScalarAsync<string>("select status from ntf.push_tokens where device_id = $1", third.Device));

            // Revoking a phone and signing out on one end their tokens (FR-HRM-NTF-15).
            Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, $"/api/iam/devices/{second.Device}/revoke", new { reason = "lost" }, h.AdminToken(C), Ct)).Status);
            Assert.Equal("device_revoked", await ScalarAsync<string>("select end_reason from ntf.push_tokens where device_id = $1", second.Device));
            var fourth = await SignInAsync(phone.User, phone.Username);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/ntf/push-tokens", fourth.Token, new { provider = RecordingPushProvider.ProviderCode, token = "tok-" + Guid.NewGuid().ToString("N") })).Status);
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, "/api/iam/auth/sign-out", fourth.Token)).Status);
            Assert.Equal("signed_out", await ScalarAsync<string>("select end_reason from ntf.push_tokens where device_id = $1", fourth.Device));

            // Every registration and ending is a security event on the phone's history, with the reason and never the token (review S1.61b M3).
            async Task<long> EventsAsync(string type, Guid device, string? reason = null) => await h.CountAsync(C,
                "select count(*) from aud.security_events where event_type = $1 and subject = 'iam.device:' || $2 and coalesce(details->'payload'->>'reason', '') = $3", Ct,
                type, device.ToString(), reason ?? string.Empty);
            Assert.Equal(1L, await EventsAsync("ntf.push_token.registered", phone.Device));
            Assert.Equal(1L, await EventsAsync("ntf.push_token.ended", phone.Device, "moved"));
            Assert.Equal(1L, await EventsAsync("ntf.push_token.ended", third.Device, "provider_invalid"));
            Assert.Equal(1L, await EventsAsync("ntf.push_token.ended", second.Device, "device_revoked"));
            Assert.Equal(1L, await EventsAsync("ntf.push_token.ended", fourth.Device, "signed_out"));

            // One message whose adapter fails is tried again later; it never stops the queue (review S1.61b L3).
            var fifth = await PhoneAsync(); // another person: this one's phones reached the limit
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/ntf/push-tokens", fifth.Token, new { provider = RecordingPushProvider.ProviderCode, token = "boom-" + Guid.NewGuid().ToString("N") })).Status);
            var sixth = await SignInAsync(fifth.User, fifth.Username);
            var good = "tok-" + Guid.NewGuid().ToString("N");
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/ntf/push-tokens", sixth.Token, new { provider = RecordingPushProvider.ProviderCode, token = good })).Status);
            foreach (var d in new[] { fifth.Device, sixth.Device })
            {
                await ExecAsync("""
                    insert into ntf.outbound_messages (id, created_at, channel, recipient, payload, dedup_key, attempts, status, user_id, event_code, created_by, updated_at, updated_by, row_version)
                    select $1, now() - interval '1 day', 'push', id::text, '{"titleKey":"notifications.push.test"}'::jsonb, $1::text, 0, 'queued', user_id, 'test', $2, now(), $2, 1
                    from ntf.push_tokens where device_id = $3 and status = 'active'
                    """, Guid.CreateVersion7(), BaselineSeed.SystemUserId, d);
            }

            await rig.QueueAsync("kernel.push_send", ct: Ct);
            await rig.RunUntilIdleAsync(provider.GetRequiredService<JobWorker>(), Ct);
            Assert.Contains(RecordingPushProvider.Sent, m => m.Token == good);
            Assert.Equal(1L, await h.CountAsync(C, """
                select count(*) from ntf.outbound_messages m join ntf.push_tokens t on t.id::text = m.recipient
                where t.device_id = $1 and m.status = 'queued' and m.attempts = 1 and m.error = 'provider_unavailable'
                """, Ct, fifth.Device));

            // No token or key in any change-log entry, security event or answer of the person's phones.
            Assert.Equal(0L, await h.CountAsync(C, "select count(*) from aud.change_log where changes::text like '%' || $1 || '%'", Ct, secret));
            Assert.Equal(0L, await h.CountAsync(C, "select count(*) from aud.security_events where details::text like '%' || $1 || '%'", Ct, secret));
            Assert.DoesNotContain(phone.Install, (await SendAsync(HttpMethod.Get, "/api/iam/me/devices", fourth.Token)).Body, StringComparison.Ordinal);
        }
        finally
        {
            await ExecAsync("delete from ntf.subscriptions where id = $1", rule);
        }
    }

    // ------------------------------------------------------------------ conventions and health (Build items 6 and 11)

    [Fact]
    [Trait("Requirement", "FR-HRM-API-07")]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    public async Task FR_HRM_API_07_a_phone_over_its_rate_is_answered_429_with_the_seconds_to_wait()
    {
        var phone = await PhoneAsync();
        var restore = await SettingAsync("itg.mobile.rate_per_minute.device", "10");
        try
        {
            h.Clock.Advance(TimeSpan.FromSeconds(60 - h.Clock.UtcNow.Second)); // the start of a minute window
            for (var i = 0; i < 10; i++)
            {
                Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/kernel/mobile/policy", phone.Token)).Status);
            }

            var limited = await SendAsync(HttpMethod.Get, "/api/kernel/mobile/policy", phone.Token);
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);
            Assert.Equal("errors.api.rate_limited", limited.Text("title"));
            Assert.Equal("device", limited.Text("limit"));
            Assert.Equal("60", limited.Header("Retry-After"));
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await SendAsync(HttpMethod.Get, "/api/kernel/me", fx.Token(C, user: phone.User))).Status); // a browser is not counted
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/kernel/mobile/policy", phone.Token)).Status);
        }
        finally
        {
            await restore();
        }
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-SYN-08")]
    [Trait("Requirement", "FR-KRN-SYN-11")]
    [Trait("Requirement", "FR-KRN-INT-11")]
    public async Task FR_KRN_SYN_08_sync_health_and_the_policy_answer_show_what_administrators_and_the_app_need()
    {
        var phone = await PhoneAsync();
        await NoteAsync(phone, Key(), "health", h.Clock.UtcNow.AddHours(-2)); // refused: offline is off
        var health = await SendAsync(HttpMethod.Get, "/api/jobs/sync-health", h.AdminToken(C));
        Assert.True(health.Status == HttpStatusCode.OK, health.Body);
        Assert.True(health.Json.GetProperty("rejected").GetInt32() >= 1);
        Assert.Contains(health.Json.GetProperty("topErrors").EnumerateArray(), e => e.GetProperty("errorCode").GetString() == "errors.sync.online_only");
        Assert.Contains(health.Json.GetProperty("devices").EnumerateArray(), d => d.GetProperty("deviceId").GetString() == phone.Device.ToString());
        Assert.True(health.Json.GetProperty("deviceDetails").GetBoolean());
        Assert.DoesNotContain(phone.Install, health.Body, StringComparison.Ordinal);

        // Review S1.61b M2: a reader of the job centre without the phone permission sees the counts, never the phones or the people behind them.
        await using (var real = await fx.StartAppAsync(SyncTestSupport.Map, Ct, services => Services(services, h.Clock), realAccess: true))
        {
            var (reader, _, _) = await h.ActiveUserAsync(C, Ct);
            await GrantAsync(reader, await RoleWithPermissionAsync("job.runs.read"), DateOnly.FromDateTime(h.Clock.UtcNow.UtcDateTime).AddDays(-1), null);
            var counts = await SendAsync(HttpMethod.Get, "/api/jobs/sync-health", fx.Token(C, user: reader), app: real);
            Assert.True(counts.Status == HttpStatusCode.OK, counts.Body);
            Assert.False(counts.Json.GetProperty("deviceDetails").GetBoolean());
            Assert.Empty(counts.Json.GetProperty("devices").EnumerateArray());
            Assert.True(counts.Json.GetProperty("rejected").GetInt32() >= 1);
            Assert.DoesNotContain(phone.Device.ToString(), counts.Body, StringComparison.Ordinal);
        }

        var policy = await SendAsync(HttpMethod.Get, "/api/kernel/mobile/policy", phone.Token);
        var sync = policy.Json.GetProperty("sync");
        Assert.Equal(200, sync.GetProperty("pageSize").GetInt32());
        Assert.Equal(90, sync.GetProperty("maxAgeDays").GetInt32());
        Assert.Equal(262144, sync.GetProperty("uploadChunkBytes").GetInt32());
        Assert.Equal("reject", sync.GetProperty("backdatingAction").GetString());
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-SYN-01")]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    public async Task S161b_a_revoked_phone_is_refused_by_every_sync_endpoint_and_receipts_are_purged_after_the_window()
    {
        var phone = await PhoneAsync();
        var key = Key();
        Assert.Equal(HttpStatusCode.Created, (await NoteAsync(phone, key, "before revoke")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, $"/api/iam/devices/{phone.Device}/revoke", new { reason = "lost" }, h.AdminToken(C), Ct)).Status);
        foreach (var path in new[] { "/api/sync/entities", "/api/sync/test.notes", "/api/ntf/push-tokens", $"/api/sync/receipts?key={key}" })
        {
            var refused = await SendAsync(HttpMethod.Get, path, phone.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.Status);
            Assert.Equal("errors.iam.device.wipe_required", refused.Text("title"));
        }

        Assert.Equal("errors.iam.device.wipe_required", (await NoteAsync(phone, Key(), "after revoke")).Text("title"));

        // The purge removes receipts older than the window (72 h) plus the margin (24 h), never younger ones.
        h.Clock.Advance(TimeSpan.FromHours(97));
        await using var rig = await JobRig.ForExistingAsync(fx, C, h.Clock, Ct);
        await rig.QueueAsync("kernel.client_action_purge", ct: Ct);
        await rig.RunUntilIdleAsync(rig.Worker(), Ct);
        Assert.Equal(0L, await h.CountAsync(C, "select count(*) from itg.client_actions where idempotency_key = $1", Ct, key));
    }
}
