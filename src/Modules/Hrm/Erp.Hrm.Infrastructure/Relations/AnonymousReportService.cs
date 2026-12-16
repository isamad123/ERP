using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Recruitment;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>
/// The public anonymous-report API (slice S1.72b Build item 10, finding 5; FR-HRM-ERL-03, BR-14; R-1290 to R-1309; threat model
/// <c>docs/security/employee-relations-threat-model.md</c>). Closed (the uniform 404 of the careers page) until <c>hrm.erl.anonymous_reporting_enabled</c> is on and the
/// notice and both call limits are set. A report opens a case of a type that allows anonymous reports, owned by the type's intake, with no opener, no party and no
/// identifier: the reporter receives a 128-bit code once, stored only as a keyed hash, which is the only way back to the report (its status and the team's messages,
/// and an answer to them). No address, agent, account or cookie is stored or logged: the per-address call limit lives in the serving host's memory for one minute
/// (a hash of the address), the per-customer limit in the database under a fixed key; the request's audit context carries no address (kernel
/// <c>WithheldClientAddressMetadata</c>). No file is taken from the public page (R-1291).
/// </summary>
internal sealed class AnonymousReportService(
    HrmDbContext db,
    ISettings settings,
    IClock clock,
    IFieldEncryptorProvider keys,
    CareersGate gate,
    CareersKeys macs,
    AnonymousReportLimiter limiter,
    IOrgStructure org,
    ITenantContext tenant,
    IServiceProvider services) : IAnonymousReports
{
    /// <summary>The longest report or message a reporter or the team writes.</summary>
    public const int MaxText = 5000;

    /// <summary>The addressee of a team message to the reporter, in the note's sealed body.</summary>
    public const string Reporter = "reporter";

    public const string CodePurpose = "hrm.case_anonymous_reporters.code_hash";
    public const string FormPurpose = "hrm.case_anonymous_reporters.form_token";
    public const string CounterKey = "relations-anonymous";

    public const string FormInvalid = "errors.hrm.relations.form_invalid";
    public const string TextInvalid = "errors.hrm.relations.text_invalid";
    public const string TypeInvalid = "errors.hrm.relations.type_invalid";
    public const string Unavailable = "errors.hrm.relations.unavailable";
    public const string ReportClosed = "errors.hrm.relations.report_closed";
    public const string TooMany = "errors.hrm.relations.too_many";

    /// <summary>A form token is accepted from 3 seconds to 2 hours after the page gave it (as the careers page's, R-700).</summary>
    public static readonly TimeSpan FormMinAge = TimeSpan.FromSeconds(3);

    public static readonly TimeSpan FormMaxAge = TimeSpan.FromHours(2);

    private static readonly CareersResult Closed = CareersResult.NotFound;

    public async Task<CareersResult> SiteAsync(AnonymousCaller caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (await EnterAsync(caller, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal.Result;
        }

        var types = await db.Set<CaseType>().AsNoTracking().Where(t => t.Status == "active" && t.AnonymousAllowed).OrderBy(t => t.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        types = [.. types.Where(t => CaseKinds.Anonymous.Contains(t.Kind))];
        var companies = await org.FindAsync(OrgRecordKind.Company, [.. types.Select(t => t.CompanyId).Distinct()], cancellationToken).ConfigureAwait(false);
        var notice = caller.Language == "ur" ? await TextAsync(HrmSettingKeys.HrmErlAnonymousNoticeUr, cancellationToken).ConfigureAwait(false) : string.Empty;
        if (notice.Length == 0)
        {
            notice = await TextAsync(HrmSettingKeys.HrmErlAnonymousNoticeEn, cancellationToken).ConfigureAwait(false);
        }

        return new CareersResult(200, Body: new
        {
            notice,
            formToken = await FormTokenAsync(clock.UtcNow, cancellationToken).ConfigureAwait(false),
            types = types.Select(t => new
            {
                id = t.Id,
                name = t.NameI18n.RootElement,
                kind = t.Kind,
                company = companies.FirstOrDefault(c => c.Id == t.CompanyId)?.Name,
            }).ToList(),
        });
    }

    public async Task<CareersResult> SubmitAsync(AnonymousCaller caller, AnonymousReportSubmit submit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(submit);
        if (await EnterAsync(caller, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal.Result;
        }

        if (!string.IsNullOrEmpty(submit.Website))
        {
            // A filled honeypot gets the normal answer with a code that leads nowhere; nothing is stored (as the careers page).
            return new CareersResult(202, Body: new { code = AnonymousCodes.New().Display, status = "received" });
        }

        if (!await FormTokenValidAsync(submit.FormToken, cancellationToken).ConfigureAwait(false))
        {
            return CareersResult.Invalid(FormInvalid);
        }

        var summary = submit.Summary?.Trim();
        if (string.IsNullOrEmpty(summary) || summary.Length > MaxText)
        {
            return CareersResult.Invalid(TextInvalid, new Dictionary<string, string[]> { ["summary"] = [TextInvalid] });
        }

        var type = submit.TypeId is { } t ? await db.Set<CaseType>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == t, cancellationToken).ConfigureAwait(false) : null;
        if (type is null || type.Status != "active" || !type.AnonymousAllowed || !CaseKinds.Anonymous.Contains(type.Kind))
        {
            return CareersResult.Invalid(TypeInvalid, new Dictionary<string, string[]> { ["typeId"] = [TypeInvalid] });
        }

        var cases = (CaseService)services.GetRequiredService<ICaseService>();
        if (await cases.IntakeOwnerAsync(type, type.CompanyId, null, null, cancellationToken).ConfigureAwait(false) is not { } owner)
        {
            return new CareersResult(400, Error: Unavailable); // nobody of the type's intake can take it in: refused, never lost (R-1207)
        }

        var (display, normal) = AnonymousCodes.New();
        var hash = await CodeHashAsync(normal, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var day = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero); // the report keeps the day only (review R-1309, M4)
        // Everything the report writes, its ids included (time-ordered UUIDs), carries the start of its UTC day only; the team is told by the daily job (R-1309, M4).
        var opened = await cases.StartCaseAsync(type.CompanyId, type.Id, null, null, summary, "anonymous", owner, declareOwner: false, raisedBy: null, cancellationToken,
            alsoInTransaction: c => db.Add(new CaseAnonymousReporter
            {
                Id = Guid.CreateVersion7(day),
                CompanyId = c.CompanyId,
                CaseId = c.Id,
                CodeHash = hash,
                NoticePendingOn = DateOnly.FromDateTime(day.UtcDateTime),
                CreatedAt = day,
                CreatedBy = PublicRequestActor.SystemUserId,
                UpdatedAt = day,
                UpdatedBy = PublicRequestActor.SystemUserId,
            }), at: day).ConfigureAwait(false);
        return opened.Outcome == PeopleOutcome.Created
            ? new CareersResult(202, Body: new { code = display, status = "received" })
            : new CareersResult(400, Error: Unavailable);
    }

    public async Task<CareersResult> StatusAsync(AnonymousCaller caller, AnonymousReportCode code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(code);
        if (await EnterAsync(caller, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal.Result;
        }

        if (await FindAsync(code.Code, cancellationToken).ConfigureAwait(false) is not { } found)
        {
            return Closed; // a wrong, ended or purged code: the same answer as a closed page
        }

        var (reporter, c) = found;
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        if (reporter.LastCheckedOn != today)
        {
            // A date only, never a time, so a visit cannot be matched with an office's own records (finding 5).
            // Review S1.72 part b M4: the row keeps no time of a visit; updated_at is left as it was (the day the report came in).
            await db.Database.ExecuteSqlInterpolatedAsync($"update hrm.case_anonymous_reporters set last_checked_on = {today}, row_version = row_version + 1 where id = {reporter.Id}",
                cancellationToken).ConfigureAwait(false);
        }

        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var notes = await db.Set<CaseNote>().AsNoTracking().Where(n => n.CaseId == c.Id && n.PurgedAt == null && (n.Kind == CaseNoteKinds.Notice || (n.Kind == CaseNoteKinds.Reply && n.AuthorUserId == null)))
            .OrderBy(n => n.Seq).ToListAsync(cancellationToken).ConfigureAwait(false);
        var messages = new List<object>();
        foreach (var n in notes)
        {
            using var body = JsonDocument.Parse(CaseSeal.Open(enc, n.Body, CaseNames.NoteBodyPurpose));
            var root = body.RootElement;
            var toReporter = n.Kind == CaseNoteKinds.Notice && root.TryGetProperty("to", out var to) && to.ValueKind == JsonValueKind.String && to.GetString() == Reporter;
            var fromReporter = n.Kind == CaseNoteKinds.Reply && root.TryGetProperty("from", out var from) && from.ValueKind == JsonValueKind.String && from.GetString() == Reporter;
            if ((toReporter || fromReporter) && root.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            {
                // Only the words exchanged with the reporter, never who on the team wrote them.
                messages.Add(new { from = toReporter ? "team" : "you", on = DateOnly.FromDateTime(n.CapturedAt.UtcDateTime), text = text.GetString() });
            }
        }

        var type = await db.Set<CaseType>().AsNoTracking().FirstAsync(t => t.Id == c.TypeId, cancellationToken).ConfigureAwait(false);
        var first = CaseTypeRows.Config(type).Stages[0].Code == c.Stage;
        return new CareersResult(200, Body: new
        {
            status = AnonymousCodes.Status(c.Status, first),
            canReply = CaseStatuses.Working.Contains(c.Status),
            formToken = await FormTokenAsync(clock.UtcNow, cancellationToken).ConfigureAwait(false),
            messages,
        });
    }

    public async Task<CareersResult> MessageAsync(AnonymousCaller caller, AnonymousReportMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(message);
        if (await EnterAsync(caller, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal.Result;
        }

        if (!string.IsNullOrEmpty(message.Website))
        {
            return CareersResult.Received;
        }

        if (!await FormTokenValidAsync(message.FormToken, cancellationToken).ConfigureAwait(false))
        {
            return CareersResult.Invalid(FormInvalid);
        }

        var text = message.Text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxText)
        {
            return CareersResult.Invalid(TextInvalid, new Dictionary<string, string[]> { ["text"] = [TextInvalid] });
        }

        if (await FindAsync(message.Code, cancellationToken).ConfigureAwait(false) is not { } found)
        {
            return Closed;
        }

        CareersResult? answer = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
            var c = await db.Set<Case>().FromSqlInterpolated($"select * from hrm.cases where id = {found.Case.Id} for update").FirstAsync(cancellationToken).ConfigureAwait(false);
            if (!CaseStatuses.Working.Contains(c.Status))
            {
                answer = new CareersResult(409, Error: ReportClosed);
                return;
            }

            var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
            var utc = clock.UtcNow;
            var day = new DateTimeOffset(utc.UtcDateTime.Date, TimeSpan.Zero); // the reply carries its day only; the team is told by the daily job (R-1309, M4)
            await CaseNoteRows.AppendAsync(db, c, CaseNoteKinds.Reply, JsonSerializer.Serialize(new { from = Reporter, text }, JsonSerializerOptions.Web), null, null, [], enc, day, cancellationToken)
                .ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"update hrm.case_anonymous_reporters set notice_pending_on = {DateOnly.FromDateTime(day.UtcDateTime)}, row_version = row_version + 1 where id = {found.Reporter.Id}",
                cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            answer = CareersResult.Received;
        }).ConfigureAwait(false);
        return answer!;
    }

    // ------------------------------------------------------------------ the gate

    private sealed record Refusal(CareersResult Result);

    /// <summary>
    /// The switch, the notice and both limits: per address in this host's memory (never stored), and for the whole customer in the database under a fixed key (so no
    /// host can be used to flood the customer). Every call counts one.
    /// </summary>
    private async Task<Refusal?> EnterAsync(AnonymousCaller caller, CancellationToken ct)
    {
        var enabled = (await settings.GetAsync(HrmSettingKeys.HrmErlAnonymousReportingEnabled, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        var perAddress = await IntAsync(HrmSettingKeys.HrmErlAnonymousAddressRatePerMinute, ct).ConfigureAwait(false);
        var perCustomer = await IntAsync(HrmSettingKeys.HrmErlAnonymousRatePerMinute, ct).ConfigureAwait(false);
        var notice = await TextAsync(HrmSettingKeys.HrmErlAnonymousNoticeEn, ct).ConfigureAwait(false);
        if (enabled.ValueKind != JsonValueKind.True || perAddress <= 0 || perCustomer <= 0 || notice.Length == 0)
        {
            return new Refusal(Closed);
        }

        var now = clock.UtcNow;
        if (!limiter.TryEnter(tenant.TenantCode, caller.Address, perAddress, now))
        {
            return new Refusal(new CareersResult(429, Error: TooMany, RetryAfter: Math.Max(1, 60 - now.Second)));
        }

        var minute = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero);
        var key = (await keys.GetAsync(ct).ConfigureAwait(false)).BlindIndex(Encoding.UTF8.GetBytes(CounterKey), CareersGate.KeyPurpose);
        var calls = await gate.CountAsync(key, minute, 1, now, ct).ConfigureAwait(false);
        return calls > perCustomer ? new Refusal(new CareersResult(429, Error: TooMany, RetryAfter: Math.Max(1, 60 - now.Second))) : null;
    }

    /// <summary>The reporter and the case of a code, or null for a code that is malformed, unknown or whose case was purged.</summary>
    private async Task<(CaseAnonymousReporter Reporter, Case Case)?> FindAsync(string? typed, CancellationToken ct)
    {
        if (AnonymousCodes.Normalize(typed) is not { } normal)
        {
            return null;
        }

        var hash = await CodeHashAsync(normal, ct).ConfigureAwait(false);
        var reporter = await db.Set<CaseAnonymousReporter>().AsNoTracking().FirstOrDefaultAsync(r => r.CodeHash == hash, ct).ConfigureAwait(false);
        var c = reporter is null ? null : await db.Set<Case>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == reporter.CaseId, ct).ConfigureAwait(false);
        return reporter is null || c is null || c.PurgedAt is not null ? null : (reporter, c);
    }

    private async Task<byte[]> CodeHashAsync(string normal, CancellationToken ct) =>
        (await keys.GetAsync(ct).ConfigureAwait(false)).BlindIndex(Encoding.UTF8.GetBytes("code:" + normal), CodePurpose);

    /// <summary>The page's form token: the time it was given and a keyed MAC of it (the careers page's pattern, R-700; no cookie, nothing stored).</summary>
    private async Task<string> FormTokenAsync(DateTimeOffset at, CancellationToken ct)
    {
        var issued = at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return issued + "." + await macs.MacAsync("relations-report|" + issued, FormPurpose, ct).ConfigureAwait(false);
    }

    private async Task<bool> FormTokenValidAsync(string? token, CancellationToken ct)
    {
        if (token is null || token.Length > 100 || token.Split('.') is not [var issued, var mac]
            || !long.TryParse(issued, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return false;
        }

        var age = clock.UtcNow - DateTimeOffset.FromUnixTimeSeconds(seconds);
        return age >= FormMinAge && age <= FormMaxAge && await macs.MacMatchesAsync("relations-report|" + issued, FormPurpose, mac, ct).ConfigureAwait(false);
    }

    private async Task<int> IntAsync(string key, CancellationToken ct)
    {
        var v = (await settings.GetAsync(key, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
    }

    private async Task<string> TextAsync(string key, CancellationToken ct)
    {
        var v = (await settings.GetAsync(key, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        return v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : string.Empty;
    }
}

/// <summary>
/// The per-address call limit of the anonymous-report API (S1.72b, finding 5; R-1292): counted in this host's memory only, per customer and minute, under a SHA-256 hash
/// of the customer's code and the address (an IPv6 address by its /64, as the careers page counts), so one customer's callers never use up another's; never written anywhere, forgotten after the minute. A restart forgets it too; the per-customer
/// limit in the database still holds.
/// </summary>
internal sealed class AnonymousReportLimiter
{
    /// <summary>The most addresses counted in one minute; past it every further address is refused for the rest of the minute (fails closed).</summary>
    public const int MaxEntries = 100_000;

    private readonly Lock _gate = new();
    private ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);
    private long _minute = long.MinValue;

    public bool TryEnter(string tenant, string? address, int perMinute, DateTimeOffset now)
    {
        // One map per minute: a new minute drops the whole previous one, so no hash outlives its minute (review S1.72 part b L1).
        var minute = now.ToUnixTimeSeconds() / 60;
        var calls = _calls;
        if (Interlocked.Read(ref _minute) != minute)
        {
            lock (_gate)
            {
                if (_minute != minute)
                {
                    _calls = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
                    Interlocked.Exchange(ref _minute, minute);
                }

                calls = _calls;
            }
        }

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tenant + "|" + CareersGate.AddressKey(address))));
        if (calls.Count >= MaxEntries && !calls.ContainsKey(key))
        {
            return false;
        }

        return calls.AddOrUpdate(key, 1, (_, n) => n + 1) <= perMinute;
    }
}
