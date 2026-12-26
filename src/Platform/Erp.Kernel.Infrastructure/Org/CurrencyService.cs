using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Application.Org;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Org;

/// <summary>
/// Currencies and exchange rates of S1.74c (FR-KRN-LOC-04, R-1708). Currencies are tenant-wide reference data; a change is written to the change log. A rate is
/// never changed: a new row for the same type, pair and date supersedes the old one (the database also refuses a change). An import is all or nothing.
/// </summary>
public sealed class CurrencyService(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, ICallerAccess caller, ITabularFiles files) : ICurrencyService
{
    public const string CurrenciesTable = "ref.currencies";
    public const string RateTypesTable = "ref.exchange_rate_types";
    public const string RatesTable = "ref.exchange_rates";
    private const string RatesRead = "ref.exchange_rates.read"; // the generated read right of the rates
    public const string Code = "errors.org.currency_code";
    public const string Duplicate = "errors.org.currency_duplicate";
    public const string Unknown = "errors.org.currency_unknown";
    public const string RateTypeInvalid = "errors.org.rate_type_invalid";
    public const string RateTypeDuplicate = "errors.org.rate_type_duplicate";
    public const string RateTypeUnknown = "errors.org.rate_type_unknown";
    public const string RateTypeRetired = "errors.org.rate_type_retired";
    public const string ExpectedInvalid = "errors.org.rate_expected_invalid";
    public const string GapPeriod = "errors.org.rate_gap_period";
    public const string RateInvalid = "errors.org.rate_invalid";
    public const string ImportFile = "errors.org.rate_file";

    private static readonly string[] ImportColumns = ["rate_type", "from", "to", "date", "rate"];

    private const int MaxImportRows = 5000;
    private const long MaxImportBytes = 2 * 1024 * 1024;

    /// <summary>Null when the caller may not read currencies.</summary>
    public async Task<IReadOnlyList<CurrencyView>?> CurrenciesAsync(CancellationToken cancellationToken)
    {
        if (!await caller.HoldsAsync(CurrencyPermissions.CurrenciesRead, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, null, "select code, name_i18n::text, symbol, decimals, rounding_increment, is_active from ref.currencies order by code");
        await using var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<CurrencyView>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new CurrencyView(r.GetString(0).Trim(), JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(1)) ?? [], r.GetString(2), r.GetInt32(3),
                r.IsDBNull(4) ? null : r.GetDecimal(4), r.GetBoolean(5)));
        }

        return list;
    }

    public async Task<AccessResult> SaveCurrencyAsync(string? code, CurrencyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await DeniedAsync(CurrencyPermissions.CurrenciesManage, cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        var creating = code is null;
        var key = (code ?? request.Code ?? string.Empty).Trim();
        if (key.Length != 3 || !key.All(char.IsAsciiLetterUpper) || request.Name is null || !request.Name.TryGetValue("en", out var english) || string.IsNullOrWhiteSpace(english)
            || string.IsNullOrWhiteSpace(request.Symbol) || request.Symbol.Length > 10 || request.Decimals is < 0 or > 4
            || request.RoundingIncrement is { } step && (step <= 0 || decimal.Round(step, request.Decimals) != step))
        {
            return AccessResult.Invalid(Code);
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var exists = await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from ref.currencies where code = $1 for update)", cancellationToken, key).ConfigureAwait(false);
        if (creating && exists)
        {
            return AccessResult.Conflict(Duplicate);
        }

        if (!creating && !exists)
        {
            return AccessResult.NotFound;
        }

        var name = JsonSerializer.Serialize(request.Name);
        await IdentityDb.ExecuteAsync(c, tx, creating
            ? "insert into ref.currencies (code, name_i18n, symbol, decimals, rounding_increment, is_active) values ($1, $2::jsonb, $3, $4, $5, $6)"
            : "update ref.currencies set name_i18n = $2::jsonb, symbol = $3, decimals = $4, rounding_increment = $5, is_active = $6 where code = $1",
            cancellationToken, key, name, request.Symbol.Trim(), request.Decimals, request.RoundingIncrement, request.IsActive).ConfigureAwait(false);
        await ChangesAsync(c, tx, CurrenciesTable, CurrencyId(key), creating ? "create" : "update", now,
            [("code", null, key, false), ("symbol", null, request.Symbol.Trim(), false), ("decimals", null, request.Decimals, false),
             ("rounding_increment", null, request.RoundingIncrement, false), ("is_active", null, request.IsActive, false)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AccessResult.Done(CurrencyId(key));
    }

    public async Task<AccessResult> CreateRateTypeAsync(RateTypeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await DeniedAsync(CurrencyPermissions.RatesManage, cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        var code = request.Code?.Trim() ?? string.Empty;
        if (code.Length is 0 or > 40 || request.Name is null || !request.Name.TryGetValue("en", out var english) || string.IsNullOrWhiteSpace(english))
        {
            return AccessResult.Invalid(RateTypeInvalid);
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var id = Guid.CreateVersion7(now);
        try
        {
            await IdentityDb.ExecuteAsync(c, tx, "insert into ref.exchange_rate_types (id, code, name_i18n, is_active, created_at, created_by, updated_at, updated_by) values ($1, $2, $3::jsonb, true, $4, $5, $4, $5)",
                cancellationToken, id, code, JsonSerializer.Serialize(request.Name), now, actor.UserId).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return AccessResult.Conflict(RateTypeDuplicate);
        }

        await ChangesAsync(c, tx, RateTypesTable, id, "create", now, [("code", null, code, false)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AccessResult.Done(id);
    }

    /// <summary>Renames a rate type, retires it or takes it into use again (S1.74d, FR-ADM-LOC-03, R-2079). It takes the lock of the rate writes, so no rate slips in beside a retirement.</summary>
    public async Task<AccessResult> ChangeRateTypeAsync(Guid id, RateTypeChange request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await DeniedAsync(CurrencyPermissions.RatesManage, cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        if (request.Name is null || !request.Name.TryGetValue("en", out var english) || string.IsNullOrWhiteSpace(english))
        {
            return AccessResult.Invalid(RateTypeInvalid);
        }

        var weekdays = RateGapRules.Weekdays(request.ExpectedWeekdays);
        if (request.ExpectedInterval switch
            {
                null or RateGapRules.Day or RateGapRules.Month => request.ExpectedWeekdays is { Count: > 0 } || request.CalendarId is not null,
                RateGapRules.WorkingDay => weekdays is null || request.CalendarId is null,
                _ => true,
            })
        {
            return AccessResult.Invalid(ExpectedInvalid);
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockAsync(c, tx, cancellationToken).ConfigureAwait(false);
        if (request.CalendarId is { } calendar && !await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from ref.calendars where id = $1 and is_active)", cancellationToken, calendar).ConfigureAwait(false))
        {
            return AccessResult.Invalid(ExpectedInvalid);
        }

        string before;
        bool active;
        (string? Interval, string? Weekdays, Guid? Calendar) expected;
        await using (var command = IdentityDb.Command(c, tx, "select name_i18n::text, is_active, expected_interval, expected_weekdays, calendar_id from ref.exchange_rate_types where id = $1 for update", id))
        await using (var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.NotFound;
            }

            (before, active) = (r.GetString(0), r.GetBoolean(1));
            expected = (r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetGuid(4));
        }

        var name = JsonSerializer.Serialize(request.Name);
        await IdentityDb.ExecuteAsync(c, tx, """
            update ref.exchange_rate_types set name_i18n = $2::jsonb, is_active = $3, expected_interval = $4, expected_weekdays = $5, calendar_id = $6, updated_at = $7, updated_by = $8, row_version = row_version + 1 where id = $1
            """, cancellationToken, id, name, request.IsActive, request.ExpectedInterval, weekdays, request.CalendarId, now, actor.UserId).ConfigureAwait(false);
        await ChangesAsync(c, tx, RateTypesTable, id, "update", now, [("name_i18n", before, name, false), ("is_active", active, request.IsActive, false), ("expected_interval", expected.Interval, request.ExpectedInterval, false),
            ("expected_weekdays", expected.Weekdays, weekdays, false), ("calendar_id", expected.Calendar, request.CalendarId, false)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AccessResult.Done(id);
    }

    public async Task<AccessResult> SetRateAsync(ExchangeRateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await DeniedAsync(CurrencyPermissions.RatesManage, cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockAsync(c, tx, cancellationToken).ConfigureAwait(false);
        if (await CheckAsync(c, tx, request, cancellationToken).ConfigureAwait(false) is { } problem)
        {
            return problem == RateTypeUnknown ? AccessResult.NotFound : AccessResult.Invalid(problem);
        }

        var id = await WriteRateAsync(c, tx, request, "manual", now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AccessResult.Done(id);
    }

    public Task<RateImportResult> ImportRatesAsync(byte[] content, string fileName, CancellationToken cancellationToken) => ImportAsync(content, fileName, "import", cancellationToken);

    public Task<RateImportResult> ImportFeedAsync(byte[] content, string fileName, CancellationToken cancellationToken) => ImportAsync(content, fileName, "feed", cancellationToken);

    private async Task<RateImportResult> ImportAsync(byte[] content, string fileName, string source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(fileName);
        if (await DeniedAsync(CurrencyPermissions.RatesManage, cancellationToken).ConfigureAwait(false) is { } denied)
        {
            return new RateImportResult(denied, 0, []);
        }

        var rows = new List<(int Row, string?[] Cells)>();
        int[] columns;
        try
        {
            if (files.Detect(content, fileName) is not { } format)
            {
                return Refused(ImportFile);
            }

            using var file = files.Open(content, format, null, null, MaxImportBytes, MaxImportRows);
            var headers = file.Headers.Select(h => h.ToLowerInvariant()).ToList();
            columns = [.. ImportColumns.Select(n => headers.IndexOf(n))];
            if (columns.Any(i => i < 0))
            {
                return Refused(ImportFile);
            }

            rows.AddRange(file.Rows().Select(r => (r.RowNo, r.Cells)));
        }
        catch (TabularFileException)
        {
            return Refused(ImportFile);
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockAsync(c, tx, cancellationToken).ConfigureAwait(false);
        var types = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        await using (var command = IdentityDb.Command(c, tx, "select code, id from ref.exchange_rate_types"))
        await using (var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                types[r.GetString(0)] = r.GetGuid(1);
            }
        }

        var problems = new List<RateImportProblem>();
        var rates = new List<ExchangeRateRequest>();
        var seen = new HashSet<(Guid, string, string, DateOnly)>();
        foreach (var (row, cells) in rows)
        {
            string Cell(int i) => columns[i] < cells.Length ? cells[columns[i]]?.Trim() ?? string.Empty : string.Empty;
            if (!types.TryGetValue(Cell(0), out var type))
            {
                problems.Add(new(row, RateTypeUnknown));
                continue;
            }

            if (!DateOnly.TryParseExact(Cell(3), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                || !decimal.TryParse(Cell(4), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rate))
            {
                problems.Add(new(row, RateInvalid));
                continue;
            }

            var request = new ExchangeRateRequest(type, Cell(1), Cell(2), date, rate);
            if (await CheckAsync(c, tx, request, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                problems.Add(new(row, problem));
            }
            else if (!seen.Add((type, request.FromCurrency, request.ToCurrency, date)))
            {
                problems.Add(new(row, RateInvalid));
            }
            else
            {
                rates.Add(request);
            }
        }

        if (problems.Count > 0 || rates.Count == 0)
        {
            return new RateImportResult(AccessResult.Invalid(ImportFile), 0, problems);
        }

        foreach (var rate in rates)
        {
            await WriteRateAsync(c, tx, rate, source, now, cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new RateImportResult(AccessResult.Done(null), rates.Count, []);
    }

    /// <summary>The rate gap report (R-2080). Only currencies in use are expected; a superseded rate counts no more than none, which cannot happen alone (its successor has the same date).</summary>
    public async Task<(AccessResult Result, RateGapReport? Report)> GapsAsync(Guid? rateTypeId, DateOnly firstDay, DateOnly lastDay, CancellationToken cancellationToken)
    {
        if (!await caller.HoldsAsync(RatesRead, cancellationToken).ConfigureAwait(false))
        {
            return (AccessResult.Forbidden("errors.access.forbidden"), null);
        }

        if (firstDay > lastDay || lastDay.DayNumber - firstDay.DayNumber >= RateGapRules.MaxDays || firstDay.Year < 1900 || lastDay.Year > 2200)
        {
            return (AccessResult.Invalid(GapPeriod), null);
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var types = await Access.ApiClientService.ReadAsync(c, null, """
            select id, code, name_i18n::text, expected_interval, expected_weekdays, calendar_id from ref.exchange_rate_types where is_active and ($1::uuid is null or id = $1) order by lower(code)
            """, r => (Id: r.GetGuid(0), Code: r.GetString(1), Name: JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(2)) ?? [], Interval: r.IsDBNull(3) ? null : r.GetString(3), Weekdays: r.IsDBNull(4) ? null : r.GetString(4),
                Calendar: r.IsDBNull(5) ? (Guid?)null : r.GetGuid(5)), cancellationToken, rateTypeId).ConfigureAwait(false);
        if (rateTypeId is not null && types.Count == 0)
        {
            return (AccessResult.NotFound, null);
        }

        // The customer's own day, not the UTC one (re-check of S1.74d, N4); rates belong to no company, so it is the customer's time zone.
        var now = clock.UtcNow;
        var zone = await Entitlements.CustomerLicence.TimeZoneAsync(c, null, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false);
        var today = Erp.Kernel.Domain.Entitlements.LicenceStates.Today(now, Erp.Kernel.Domain.Entitlements.LicenceStates.Zone(zone));
        var result = new List<RateGapType>();
        foreach (var type in types)
        {
            if (type.Interval is null)
            {
                result.Add(new RateGapType(type.Id, type.Code, type.Name, null, false, []));
                continue;
            }

            var closed = type.Calendar is null ? [] : (await Access.ApiClientService.ReadAsync(c, null, "select holiday_date, kind from ref.holidays where calendar_id = $1 and holiday_date between $2 and $3",
                r => (Date: r.GetFieldValue<DateOnly>(0), Kind: r.GetString(1)), cancellationToken, type.Calendar, firstDay, lastDay).ConfigureAwait(false)).Where(h => RateGapRules.IsClosed(h.Kind)).Select(h => h.Date).ToHashSet();
            var expected = RateGapRules.Expected(type.Interval, type.Weekdays, closed, firstDay, lastDay, today).ToList();
            var (first, last) = expected.Count == 0 ? (firstDay, lastDay) : (expected[0].From, expected[^1].To); // whole months reach beyond the period
            var pairs = await Access.ApiClientService.ReadAsync(c, null, """
                select r.from_currency, r.to_currency, min(r.rate_date), coalesce(array_agg(r.rate_date) filter (where r.rate_date between $2 and $3), '{}')
                from ref.exchange_rates r join ref.currencies f on f.code = r.from_currency and f.is_active join ref.currencies t on t.code = r.to_currency and t.is_active
                where r.rate_type_id = $1 and r.superseded_at is null group by r.from_currency, r.to_currency order by r.from_currency, r.to_currency
                """, r => (From: r.GetString(0).Trim(), To: r.GetString(1).Trim(), First: r.GetFieldValue<DateOnly>(2), Dates: r.GetFieldValue<DateOnly[]>(3)), cancellationToken, type.Id, first, last).ConfigureAwait(false);
            result.Add(new RateGapType(type.Id, type.Code, type.Name, type.Interval, true, [.. pairs.Select(p =>
            {
                var (count, missing, gaps) = RateGapRules.Gaps(expected, p.Dates.ToHashSet(), p.First);
                return new RateGapPair(p.From, p.To, count, missing, [.. gaps.Select(g => new RateGap(g.From, g.To))]);
            })]));
        }

        return (AccessResult.Done(null), new RateGapReport(firstDay, lastDay, result));
    }

    /// <summary>Currencies and rates apply to every company, so changing them needs the permission for all companies.</summary>
    private async Task<AccessResult?> DeniedAsync(string permission, CancellationToken ct) =>
        await caller.CoversCompanyAsync(permission, null, ct).ConfigureAwait(false) ? null : AccessResult.Forbidden("errors.access.forbidden");

    private static RateImportResult Refused(string error) => new(AccessResult.Invalid(error), 0, []);

    /// <summary>A currency has no uuid key, so its change-log entries use one derived from the code.</summary>
    private static Guid CurrencyId(string code) => new(SHA256.HashData(Encoding.ASCII.GetBytes("ref.currencies:" + code)).AsSpan(0, 16));

    private static Task<int> LockAsync(NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct) =>
        IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtext('ref.exchange_rates'))", ct);

    private static async Task<string?> CheckAsync(NpgsqlConnection c, NpgsqlTransaction tx, ExchangeRateRequest r, CancellationToken ct)
    {
        var inUse = await IdentityDb.ScalarAsync<bool?>(c, tx, "select is_active from ref.exchange_rate_types where id = $1", ct, r.RateTypeId).ConfigureAwait(false);
        if (inUse is not true)
        {
            return inUse is null ? RateTypeUnknown : RateTypeRetired;
        }

        foreach (var currency in new[] { r.FromCurrency, r.ToCurrency })
        {
            if (!await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from ref.currencies where code = $1 and is_active)", ct, currency).ConfigureAwait(false))
            {
                return Unknown;
            }
        }

        return r.FromCurrency != r.ToCurrency && r.Rate > 0 && decimal.Round(r.Rate, 10) == r.Rate && r.Rate < 1_000_000_000m && r.RateDate.Year is >= 1900 and <= 2200 ? null : RateInvalid;
    }

    private async Task<Guid> WriteRateAsync(NpgsqlConnection c, NpgsqlTransaction tx, ExchangeRateRequest r, string source, DateTimeOffset now, CancellationToken ct)
    {
        await IdentityDb.ExecuteAsync(c, tx, """
            update ref.exchange_rates set superseded_at = $5, updated_at = $5, updated_by = $6, row_version = row_version + 1
            where rate_type_id = $1 and from_currency = $2 and to_currency = $3 and rate_date = $4 and superseded_at is null
            """, ct, r.RateTypeId, r.FromCurrency, r.ToCurrency, r.RateDate, now, actor.UserId).ConfigureAwait(false);
        var id = Guid.CreateVersion7(now);
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into ref.exchange_rates (id, rate_type_id, from_currency, to_currency, rate_date, rate, source, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $8, $9)
            """, ct, id, r.RateTypeId, r.FromCurrency, r.ToCurrency, r.RateDate, r.Rate, source, now, actor.UserId).ConfigureAwait(false);
        await ChangesAsync(c, tx, RatesTable, id, "create", now,
            [("from_currency", null, r.FromCurrency, false), ("to_currency", null, r.ToCurrency, false), ("rate_date", null, r.RateDate, false), ("rate", null, r.Rate, false), ("source", null, source, false)], ct).ConfigureAwait(false);
        return id;
    }

    private Task<int> ChangesAsync(NpgsqlConnection c, NpgsqlTransaction tx, string table, Guid id, string action, DateTimeOffset now,
        IEnumerable<(string Field, object? Before, object? After, bool Redacted)> fields, CancellationToken ct) =>
        OrganizationAdministrationService.WriteChangesAsync(c, tx, [OrganizationAdministrationService.Entry(table, id, null, action, now, actor.UserId, fields)], ct);
}
