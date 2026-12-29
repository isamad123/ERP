using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>The careers page's settings as the gate read them for this request.</summary>
internal sealed record CareersSettings(string NoticeVersion, string NoticeEn, string NoticeUr, int PoolMonths, int UploadMaxMb, IReadOnlyList<string> NationalIdKinds, string IntroEn, string IntroUr, string Group);

/// <summary>
/// The gate every public careers call passes first (slice S1.66 Build item 5, finding 3; R-692, R-694): the page is open only while <c>hrm.rec.careers_enabled</c>
/// is on and the privacy notice and both call limits are set (otherwise every address answers the uniform "not found"); then the call is counted in the
/// customer's database, per client address (a keyed hash, never the address) and for the whole customer, one row per key and minute, so every host sees the same
/// count; over either limit the answer is 429 with the seconds left in the minute. Rows older than an hour are removed now and then by the same path.
/// </summary>
internal sealed class CareersGate(HrmDbContext db, ISettings settings, IClock clock, IFieldEncryptorProvider encryptors)
{
    internal const string KeyPurpose = "hrm.public_rate_windows.key_hash";

    public CareersSettings? Current { get; private set; }

    /// <returns>Null when the call may go ahead (with <see cref="Current"/> set), else the answer to give.</returns>
    public async Task<CareersResult?> EnterAsync(string? address, int weight, CancellationToken ct)
    {
        var enabled = await ValueAsync(HrmSettingKeys.HrmRecCareersEnabled, ct).ConfigureAwait(false);
        var perAddress = Int(await ValueAsync(HrmSettingKeys.HrmRecPublicRatePerMinute, ct).ConfigureAwait(false));
        var perCustomer = Int(await ValueAsync(HrmSettingKeys.HrmRecPublicCustomerRatePerMinute, ct).ConfigureAwait(false));
        var version = Text(await ValueAsync(HrmSettingKeys.HrmRecPrivacyNoticeVersion, ct).ConfigureAwait(false));
        var noticeEn = Text(await ValueAsync(HrmSettingKeys.HrmRecPrivacyNoticeEn, ct).ConfigureAwait(false));
        if (enabled.ValueKind != JsonValueKind.True || perAddress <= 0 || perCustomer <= 0 || version.Length == 0 || noticeEn.Length == 0)
        {
            return CareersResult.NotFound;
        }

        var kinds = await ValueAsync(HrmSettingKeys.HrmRecNationalIdKinds, ct).ConfigureAwait(false);
        Current = new CareersSettings(
            version,
            noticeEn,
            Text(await ValueAsync(HrmSettingKeys.HrmRecPrivacyNoticeUr, ct).ConfigureAwait(false)),
            Int(await ValueAsync(HrmSettingKeys.HrmRecPoolDefaultMonths, ct).ConfigureAwait(false)),
            Math.Max(1, Int(await ValueAsync(HrmSettingKeys.HrmRecUploadMaxMb, ct).ConfigureAwait(false))),
            kinds.ValueKind == JsonValueKind.Array ? [.. kinds.EnumerateArray().Where(k => k.ValueKind == JsonValueKind.String).Select(k => k.GetString()!)] : [],
            Text(await ValueAsync(HrmSettingKeys.HrmRecCareersIntroEn, ct).ConfigureAwait(false)).Trim(),
            Text(await ValueAsync(HrmSettingKeys.HrmRecCareersIntroUr, ct).ConfigureAwait(false)).Trim(),
            Text(await ValueAsync(HrmSettingKeys.HrmRecCareersGroup, ct).ConfigureAwait(false)));

        var now = clock.UtcNow;
        var minute = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero);
        var enc = await encryptors.GetAsync(ct).ConfigureAwait(false);
        var customerKey = enc.BlindIndex("customer"u8, KeyPurpose);
        var addressKey = enc.BlindIndex(Encoding.UTF8.GetBytes("address:" + AddressKey(address)), KeyPurpose);
        var customerCalls = await CountAsync(customerKey, minute, weight, now, ct).ConfigureAwait(false);
        var addressCalls = await CountAsync(addressKey, minute, weight, now, ct).ConfigureAwait(false);
        if (addressCalls == weight && RandomNumberGenerator.GetInt32(50) == 0)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"delete from hrm.public_rate_windows where window_start < {minute.AddHours(-1)}", ct).ConfigureAwait(false);
        }

        if (addressCalls > perAddress || customerCalls > perCustomer)
        {
            return new CareersResult(429, Error: "errors.hrm.careers.too_many", RetryAfter: Math.Max(1, 60 - now.Second));
        }

        return null;
    }

    /// <summary>
    /// The caller's address as the call limit counts it: an IPv6 address by its /64 network (one subscriber usually holds a whole /64, review S1.66 L8), an IPv4
    /// address (also one written as IPv6) as it is.
    /// </summary>
    internal static string AddressKey(string? address)
    {
        if (address is null || !System.Net.IPAddress.TryParse(address, out var ip))
        {
            return address ?? "unknown";
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            return ip.MapToIPv4().ToString();
        }

        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return ip.ToString();
        }

        var bytes = ip.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new System.Net.IPAddress(bytes) + "/64";
    }

    /// <summary>Wrong sign-in codes of an address (its keyed e-mail hash) in the current quarter hour (review S1.66 M1).</summary>
    public async Task<int> SignInFailuresAsync(byte[] emailHash, CancellationToken ct)
    {
        var key = await FailureKeyAsync(emailHash, ct).ConfigureAwait(false);
        var window = Quarter(clock.UtcNow);
        return await db.Set<global::Erp.Hrm.Domain.Generated.PublicRateWindow>().AsNoTracking().Where(w => w.KeyHash == key && w.WindowStart == window)
            .Select(w => w.Calls).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Counts one wrong sign-in code of an address, known or not.</summary>
    public async Task CountSignInFailureAsync(byte[] emailHash, CancellationToken ct)
    {
        var now = clock.UtcNow;
        await CountAsync(await FailureKeyAsync(emailHash, ct).ConfigureAwait(false), Quarter(now), 1, now, ct).ConfigureAwait(false);
    }

    private async Task<byte[]> FailureKeyAsync(byte[] emailHash, CancellationToken ct) =>
        (await encryptors.GetAsync(ct).ConfigureAwait(false)).BlindIndex(Encoding.UTF8.GetBytes("sign-in-failures:" + Convert.ToHexString(emailHash)), KeyPurpose);

    private static DateTimeOffset Quarter(DateTimeOffset now) =>
        new(now.Year, now.Month, now.Day, now.Hour, now.Minute / RecruitmentRules.SignInLockMinutes * RecruitmentRules.SignInLockMinutes, 0, TimeSpan.Zero);

    /// <summary>Counts calls for a key in a minute and returns the minute's total (also used by the public ID card check, S1.73a, with its own keys).</summary>
    internal async Task<int> CountAsync(byte[] key, DateTimeOffset minute, int weight, DateTimeOffset now, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        }

        await using var command = connection.CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = """
            insert into hrm.public_rate_windows (id, key_hash, window_start, calls, created_at, created_by, updated_at, updated_by, row_version)
            values (@id, @key, @minute, @weight, @now, @by, @now, @by, 1)
            on conflict (key_hash, window_start) do update set calls = hrm.public_rate_windows.calls + excluded.calls, updated_at = excluded.updated_at, row_version = hrm.public_rate_windows.row_version + 1
            returning calls
            """;
        Add(command, "id", Guid.CreateVersion7(now));
        Add(command, "key", key);
        Add(command, "minute", minute);
        Add(command, "weight", weight);
        Add(command, "now", now);
        Add(command, "by", PublicRequestActor.SystemUserId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void Add(System.Data.Common.DbCommand command, string name, object value)
    {
        var p = command.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        command.Parameters.Add(p);
    }

    private async Task<JsonElement> ValueAsync(string key, CancellationToken ct) => (await settings.GetAsync(key, SettingContext.Customer, ct).ConfigureAwait(false)).Value;

    private static int Int(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;

    private static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : string.Empty;
}

/// <summary>
/// The keyed hashes of the careers page (R-700): the form token (posting or "account", issue time), the candidate session (candidate, epoch, expiry), the e-mail
/// and identifier hashes and the one-time code hash, all with the customer's data key, so nothing is guessable and one customer's tokens never work for another.
/// </summary>
internal sealed class CareersKeys(IFieldEncryptorProvider encryptors)
{
    public const string FormPurpose = "hrm.job_postings.form_token";
    public const string SessionPurpose = "hrm.candidate_accounts.session";
    public const string EmailPurpose = "hrm.candidates.email_hash";
    public const string PhonePurpose = "hrm.candidates.phone_hash";
    public const string NationalIdHashPurpose = "hrm.candidates.national_id_hash";
    public const string CodePurpose = "hrm.candidate_verifications.code_hash";

    public async Task<byte[]> HashAsync(string value, string purpose, CancellationToken ct) =>
        (await encryptors.GetAsync(ct).ConfigureAwait(false)).BlindIndex(Encoding.UTF8.GetBytes(value), purpose);

    public async Task<string> MacAsync(string value, string purpose, CancellationToken ct) =>
        Base64Url((await HashAsync(value, purpose, ct).ConfigureAwait(false))[..18]);

    public async Task<bool> MacMatchesAsync(string value, string purpose, string presented, CancellationToken ct)
    {
        var expected = Encoding.ASCII.GetBytes(await MacAsync(value, purpose, ct).ConfigureAwait(false));
        var given = Encoding.ASCII.GetBytes(presented);
        return expected.Length == given.Length && CryptographicOperations.FixedTimeEquals(expected, given);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
