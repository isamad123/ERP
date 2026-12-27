using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Texts;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Texts;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Texts;

/// <summary>
/// Per-customer overrides of the product's own texts (slice S1.19c, CR-127, ruling R-550; FR-KRN-LOC-07, FR-ADM-LOC-01). The shipped catalogues
/// stay in the build and are the fallback; this service keeps only the customer's own wording per catalogue, key and language in
/// <c>cfg.text_overrides</c>. A change keeps the placeholders, plural and select forms of the shipped text of the same language
/// (<see cref="TextRules"/>), is audited row by row, and waits for a second person while <c>cfg.texts.requires_approval</c> is on.
/// One write path (<see cref="ApplyAsync"/>) serves a direct change and the approver's.
/// </summary>
public sealed class TextOverrideService(
    ITenantConnectionProvider tenant,
    ITenantContext tenantContext,
    ShippedTexts shipped,
    IClock clock,
    ICurrentActor actor,
    ISettings settings,
    IHeldChanges held) : ITextOverrides
{
    /// <summary>The held-change kind of every text change (payload <see cref="TextPlan"/>).</summary>
    public const string HeldKind = "cfg.text.change";

    public const int MaxPage = 200;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>One row change: a null <see cref="Value"/> removes the override of the language.</summary>
    internal sealed record RowChange(string Catalogue, string Key, string Language, string? Value, DateOnly? ReviewedOn);

    /// <summary>What a request asks for, as held for the approver.</summary>
    internal sealed record TextPlan(string Action, IReadOnlyList<RowChange> Rows, string? Reason);

    internal const string ActionSet = "set";
    internal const string ActionReset = "reset";
    internal const string ActionImport = "import";

    // ------------------------------------------------------------------ reads

    public async Task<TextPage> ListAsync(string? catalogue, string? search, bool overriddenOnly, int offset, int limit, CancellationToken cancellationToken)
    {
        var entries = await AllAsync(catalogue, search, overriddenOnly, cancellationToken).ConfigureAwait(false);
        var take = Math.Clamp(limit <= 0 ? 50 : limit, 1, MaxPage);
        var skip = Math.Max(0, offset);
        return new TextPage([.. entries.Skip(skip).Take(take)], entries.Count, skip);
    }

    private async Task<List<TextEntry>> AllAsync(string? catalogue, string? search, bool overriddenOnly, CancellationToken cancellationToken)
    {
        var catalogues = catalogue is null ? TextCatalogues.All : TextCatalogues.All.Contains(catalogue) ? [catalogue] : throw new TextRefusedException(400, "errors.texts.invalid_catalogue", "catalogue");
        var book = Book();
        var rows = await RowsAsync(null, cancellationToken).ConfigureAwait(false);
        var needle = search?.Trim();
        var entries = new List<TextEntry>();
        foreach (var name in catalogues)
        {
            var keys = overriddenOnly
                ? rows.Where(r => r.Catalogue == name).Select(r => r.Key).Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList()
                : book.Keys(name);
            foreach (var key in keys)
            {
                var entry = Entry(book, rows, name, key);
                if (string.IsNullOrEmpty(needle) || Matches(entry, needle))
                {
                    entries.Add(entry);
                }
            }
        }

        return entries;
    }

    public async Task<TextEntry?> GetAsync(string catalogue, string key, CancellationToken cancellationToken)
    {
        RequireCatalogue(catalogue);
        var book = Book();
        return book.Has(catalogue, key) ? Entry(book, await RowsAsync(catalogue, cancellationToken).ConfigureAwait(false), catalogue, key) : null;
    }

    public async Task<IReadOnlyList<TextCatalogueCount>> CountsAsync(CancellationToken cancellationToken)
    {
        var book = Book();
        var rows = await RowsAsync(null, cancellationToken).ConfigureAwait(false);
        return [.. TextCatalogues.All.Select(name => new TextCatalogueCount(name, book.Keys(name).Count,
            rows.Count(r => r.Catalogue == name && r.Language == "en"), rows.Count(r => r.Catalogue == name && r.Language == "ur"),
            rows.Count(r => r.Catalogue == name && r.Language == "ur" && r.ReviewedOn is not null)))];
    }

    public async Task<ServedTexts> ServedAsync(string language, CancellationToken cancellationToken)
    {
        if (!TextCatalogues.Languages.Contains(language))
        {
            throw new TextRefusedException(400, "errors.texts.invalid_language", "language");
        }

        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var web = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var server = new SortedDictionary<string, string>(StringComparer.Ordinal);
        await using var command = IdentityDb.Command(c, null, "select catalogue, key, value from cfg.text_overrides where language = $1 and catalogue in ('web', 'server')", language);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            (reader.GetString(0) == TextCatalogues.Web ? web : server)[reader.GetString(1)] = reader.GetString(2);
        }

        return new ServedTexts(web, server);
    }

    // ------------------------------------------------------------------ writes

    public async Task<TextOverrideResult> SetAsync(TextOverrideWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var catalogue = RequireCatalogue(write.Catalogue);
        var book = Book();
        var key = write.Key?.Trim();
        if (!TextRules.ValidKey(key))
        {
            throw new TextRefusedException(400, "errors.texts.invalid_key", "key");
        }

        if (!book.Has(catalogue, key!))
        {
            throw new TextRefusedException(404, "errors.texts.unknown_key", "key", key);
        }

        if (write.Texts is not { Count: > 0 } texts)
        {
            throw new TextRefusedException(400, "errors.texts.texts_required", "texts");
        }

        var rows = new List<RowChange>();
        foreach (var (language, raw) in texts)
        {
            if (!TextCatalogues.Languages.Contains(language))
            {
                throw new TextRefusedException(400, "errors.texts.invalid_language", "texts." + language);
            }

            var text = string.IsNullOrWhiteSpace(raw) ? null : TextRules.CleanValue(raw) ?? throw new TextRefusedException(400, "errors.texts.text_invalid", "texts." + language, key);
            rows.Add(Normalise(book, catalogue, key!, language, text, write.ReviewedOn));
        }

        return await RunAsync(new TextPlan(ActionSet, rows, Reason(write.Reason)), key, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TextOverrideResult> ResetAsync(string catalogue, string key, string? reason, CancellationToken cancellationToken)
    {
        RequireCatalogue(catalogue);
        if (!TextRules.ValidKey(key))
        {
            throw new TextRefusedException(400, "errors.texts.invalid_key", "key");
        }

        var rows = TextCatalogues.Languages.Select(l => new RowChange(catalogue, key, l, null, null)).ToList();
        return await RunAsync(new TextPlan(ActionReset, rows, Reason(reason)), key, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TextSheet> ExportAsync(string format, bool overriddenOnly, CancellationToken cancellationToken)
    {
        var all = await AllAsync(null, null, overriddenOnly, cancellationToken).ConfigureAwait(false);
        var watermark = "Texts of " + tenantContext.TenantCode + " " + clock.UtcNow.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
        return TextSheetFormat.Write(all, format, watermark);
    }

    public async Task<TextImportResult> ImportAsync(byte[] file, string fileName, bool dryRun, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        var sheet = TextSheetFormat.Read(file, fileName ?? string.Empty) ?? throw new TextRefusedException(400, "errors.texts.file_invalid", "file");
        var book = Book();
        var current = await RowsAsync(null, cancellationToken).ConfigureAwait(false);
        var rows = new List<RowChange>();
        var unchanged = 0;
        foreach (var row in sheet)
        {
            var catalogue = RequireCatalogue(row.Catalogue);
            if (!TextRules.ValidKey(row.Key) || !book.Has(catalogue, row.Key))
            {
                throw new TextRefusedException(400, "errors.texts.file_stale", "file", row.Key);
            }

            var changedHere = false;
            foreach (var (language, cell) in new[] { ("en", row.English), ("ur", row.Urdu) })
            {
                var inForce = current.FirstOrDefault(r => r.Catalogue == catalogue && r.Key == row.Key && r.Language == language)?.Value ?? book.Text(catalogue, language, row.Key);
                var text = string.IsNullOrWhiteSpace(cell) ? null : TextRules.CleanValue(cell) ?? throw new TextRefusedException(400, "errors.texts.text_invalid", "file", row.Key);
                if (text is null || string.Equals(text, inForce, StringComparison.Ordinal))
                {
                    continue; // an empty cell or the same text: nothing to change
                }

                rows.Add(Normalise(book, catalogue, row.Key, language, text, language == "ur" ? row.ReviewedOn : null));
                changedHere = true;
            }

            unchanged += changedHere ? 0 : 1;
        }

        if (dryRun)
        {
            return new TextImportResult(rows.Count, unchanged, false, null, true);
        }

        if (rows.Count == 0)
        {
            throw new TextRefusedException(400, "errors.texts.nothing_changed", "file");
        }

        var result = await RunAsync(new TextPlan(ActionImport, rows, null), null, cancellationToken).ConfigureAwait(false);
        return new TextImportResult(rows.Count, unchanged, result.RequestId is not null, result.RequestId, false);
    }

    // ------------------------------------------------------------------ shared by the direct path and the approver

    /// <summary>
    /// Checks every row against the shipped catalogue now (so a held request is checked again when it is approved): the key exists and the text keeps the shipped
    /// placeholders. Throws <see cref="TextRefusedException"/>.
    /// </summary>
    internal void Check(TextPlan plan)
    {
        var book = Book();
        foreach (var row in plan.Rows)
        {
            RequireCatalogue(row.Catalogue);
            if (!book.Has(row.Catalogue, row.Key))
            {
                throw new TextRefusedException(404, "errors.texts.unknown_key", "key", row.Key);
            }

            if (row.Value is { } value)
            {
                CheckPlaceholders(book, row.Catalogue, row.Key, row.Language, value);
            }
        }
    }

    /// <summary>Writes the rows and one audit entry per row in the caller's transaction (Build item 9: audited).</summary>
    internal async Task<int> ApplyAsync(NpgsqlConnection c, NpgsqlTransaction tx, TextPlan plan, Guid by, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var entries = new List<ChangeEntry>();
        var changed = 0;
        foreach (var row in plan.Rows)
        {
            var existing = await ExistingAsync(c, tx, row, ct).ConfigureAwait(false);
            if (row.Value is null)
            {
                if (existing is null)
                {
                    continue;
                }

                await IdentityDb.ExecuteAsync(c, tx, "delete from cfg.text_overrides where id = $1", ct, existing.Id).ConfigureAwait(false);
                entries.Add(Entry(existing.Id, "delete", now, by, row, [Field("value", existing.Value, null)], plan));
            }
            else if (existing is null)
            {
                var id = Guid.CreateVersion7(now);
                await IdentityDb.ExecuteAsync(c, tx, """
                    insert into cfg.text_overrides (id, catalogue, key, language, value, reviewed_on, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, $4, $5, $6, $7, $8, $7, $8, 1)
                    """, ct, id, row.Catalogue, row.Key, row.Language, row.Value, row.ReviewedOn, now, by).ConfigureAwait(false);
                entries.Add(Entry(id, "create", now, by, row, [Field("value", null, row.Value), Field("reviewed_on", null, row.ReviewedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))], plan));
            }
            else if (!string.Equals(existing.Value, row.Value, StringComparison.Ordinal) || existing.ReviewedOn != row.ReviewedOn)
            {
                await IdentityDb.ExecuteAsync(c, tx, """
                    update cfg.text_overrides set value = $2, reviewed_on = $3, updated_at = $4, updated_by = $5, row_version = row_version + 1 where id = $1
                    """, ct, existing.Id, row.Value, row.ReviewedOn, now, by).ConfigureAwait(false);
                entries.Add(Entry(existing.Id, "update", now, by, row, [Field("value", existing.Value, row.Value), Field("reviewed_on", existing.ReviewedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), row.ReviewedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))], plan));
            }
            else
            {
                continue;
            }

            changed++;
        }

        await AuditDb.AppendChangesAsync(c, tx, entries, ct).ConfigureAwait(false);
        return changed;
    }

    private async Task<TextOverrideResult> RunAsync(TextPlan plan, string? key, CancellationToken ct)
    {
        Check(plan);
        var approval = (await settings.GetAsync(KernelSettingKeys.CfgTextsRequiresApproval, (Guid?)null, ct).ConfigureAwait(false)).Value.ValueKind == JsonValueKind.True;
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (approval)
        {
            var requestId = await held.SubmitAsync(new HeldChangeRequest(HeldKind, "cfg.text_overrides", Guid.CreateVersion7(),
                JsonSerializer.Serialize(plan, Web), plan.Reason), tx, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new TextOverrideResult(null, requestId);
        }

        await ApplyAsync(c, tx, plan, actor.UserId, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new TextOverrideResult(key is null ? null : await GetAsync(plan.Rows[0].Catalogue, key, ct).ConfigureAwait(false), null);
    }

    internal static TextPlan? ReadPlan(string payload)
    {
        try
        {
            return JsonSerializer.Deserialize<TextPlan>(payload, Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ helpers

    private static RowChange Normalise(ShippedCatalogue book, string catalogue, string key, string language, string? text, DateOnly? reviewed)
    {
        if (text is not null)
        {
            CheckPlaceholders(book, catalogue, key, language, text);
            // A text equal to the shipped one is no override: it returns the key to the product's wording.
            if (string.Equals(text, book.Text(catalogue, language, key), StringComparison.Ordinal))
            {
                text = null;
            }
        }

        return new RowChange(catalogue, key, language, text, text is null ? null : reviewed);
    }

    private static void CheckPlaceholders(ShippedCatalogue book, string catalogue, string key, string language, string text)
    {
        var original = book.Text(catalogue, language, key) ?? book.Text(catalogue, language == "en" ? "ur" : "en", key) ?? string.Empty;
        var differences = TextRules.Differences(catalogue, original, text);
        if (differences.Count > 0)
        {
            throw new TextRefusedException(400, "errors.texts.placeholder_mismatch", "texts." + language, key, differences);
        }
    }

    private ShippedCatalogue Book() => shipped.Catalogue() ?? throw new TextRefusedException(503, "errors.texts.catalogue_unavailable");

    private static string RequireCatalogue(string? catalogue) =>
        catalogue is not null && TextCatalogues.All.Contains(catalogue) ? catalogue : throw new TextRefusedException(400, "errors.texts.invalid_catalogue", "catalogue");

    private static string? Reason(string? reason) => string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()[..Math.Min(500, reason.Trim().Length)];

    private static bool Matches(TextEntry e, string needle) =>
        e.Key.Contains(needle, StringComparison.OrdinalIgnoreCase)
        || new[] { e.En.Shipped, e.En.Override, e.Ur.Shipped, e.Ur.Override }.Any(t => t?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true);

    private static TextEntry Entry(ShippedCatalogue book, IReadOnlyList<Row> rows, string catalogue, string key)
    {
        TextLanguageValue Of(string language)
        {
            var row = rows.FirstOrDefault(r => r.Catalogue == catalogue && r.Key == key && r.Language == language);
            return new TextLanguageValue(book.Text(catalogue, language, key), row?.Value, row?.ReviewedOn, row?.RowVersion);
        }

        return new TextEntry(catalogue, key, Of("en"), Of("ur"));
    }

    internal sealed record Row(Guid Id, string Catalogue, string Key, string Language, string Value, DateOnly? ReviewedOn, long RowVersion);

    private async Task<IReadOnlyList<Row>> RowsAsync(string? catalogue, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, null, "select id, catalogue, key, language, value, reviewed_on, row_version from cfg.text_overrides where ($1::text is null or catalogue = $1) order by catalogue, key, language", catalogue);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<Row>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new Row(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3).Trim(), reader.GetString(4), reader.IsDBNull(5) ? null : DateOnly.FromDateTime(reader.GetDateTime(5)), reader.GetInt64(6)));
        }

        return rows;
    }

    private static async Task<Row?> ExistingAsync(NpgsqlConnection c, NpgsqlTransaction tx, RowChange row, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, "select id, catalogue, key, language, value, reviewed_on, row_version from cfg.text_overrides where catalogue = $1 and key = $2 and language = $3 for update", row.Catalogue, row.Key, row.Language);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new Row(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3).Trim(), reader.GetString(4), reader.IsDBNull(5) ? null : DateOnly.FromDateTime(reader.GetDateTime(5)), reader.GetInt64(6))
            : null;
    }

    private static JsonObject Field(string field, string? before, string? after)
    {
        var o = new JsonObject { ["field"] = field };
        if (before is not null)
        {
            o["before"] = before;
        }

        if (after is not null)
        {
            o["after"] = after;
        }

        return o;
    }

    private static ChangeEntry Entry(Guid id, string action, DateTimeOffset now, Guid by, RowChange row, JsonObject[] fields, TextPlan plan)
    {
        var all = new JsonArray { new JsonObject { ["field"] = "catalogue", ["after"] = row.Catalogue }, new JsonObject { ["field"] = "key", ["after"] = row.Key }, new JsonObject { ["field"] = "language", ["after"] = row.Language } };
        foreach (var f in fields)
        {
            all.Add(f);
        }

        if (plan.Reason is { } reason)
        {
            all.Add(new JsonObject { ["field"] = "reason", ["after"] = reason });
        }

        var system = by == BaselineSeed.SystemUserId && AuditAmbient.Current is null;
        return new ChangeEntry(Guid.CreateVersion7(now), now, system ? null : by, system ? ActorKinds.System : ActorKinds.User, "cfg.text_overrides", id, null, action, all,
            null, AuditAmbient.Current?.CorrelationId, AuditAmbient.Current?.IpAddress, system ? AuditSources.System : AuditAmbient.Source, by);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct) => (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
}

/// <summary>
/// Approval of a held text change (kind <see cref="TextOverrideService.HeldKind"/>): the approver needs <see cref="TextPermissions.Approve"/>; the kernel refuses the
/// requester (FR-XM-32). The rows are checked again against the shipped texts and applied as the approver.
/// </summary>
public sealed class TextChangeHandler(IServiceProvider services, ICurrentActor actor) : IHeldChangeHandler, Access.ICustomerWideHeldChange
{
    private TextOverrideService Service => (TextOverrideService)services.GetService(typeof(ITextOverrides))!;

    public string Kind => TextOverrideService.HeldKind;

    public string ApprovePermission => TextPermissions.Approve;

    // It belongs to the whole customer: somebody else must be able to decide it for all companies (R-2980).
    Task<IReadOnlyList<string>?> Access.ICustomerWideHeldChange.NeededForAllCompaniesAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>?>([ApprovePermission]);

    // It belongs to the whole customer, so only an approver for all companies sees or decides it (S1.94, R-2860).
    public Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        services.GetRequiredService<ICallerAccess>().CoversCompanyAsync(ApprovePermission, null, cancellationToken).AsTask();

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => Task.FromResult(Run(change, apply: null));

    public async Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var problem = Run(change, apply: null);
        if (problem is not null)
        {
            return problem;
        }

        var tx = (NpgsqlTransaction)transaction;
        await Service.ApplyAsync(tx.Connection!, tx, TextOverrideService.ReadPlan(change.Payload)!, actor.UserId, cancellationToken).ConfigureAwait(false);
        return null;
    }

    private HeldChangeProblem? Run(HeldChange change, object? apply)
    {
        _ = apply;
        ArgumentNullException.ThrowIfNull(change);
        if (TextOverrideService.ReadPlan(change.Payload) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        try
        {
            Service.Check(plan);
            return null;
        }
        catch (TextRefusedException ex)
        {
            return new HeldChangeProblem(ex.ErrorKey);
        }
    }

    public Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var plan = TextOverrideService.ReadPlan(change.Payload);
        var details = new List<HeldChangeDetail> { new("texts.held.detail.action", "key", Text: "texts.held.action." + (plan?.Action ?? "set")) };
        if (plan is not null)
        {
            details.Add(new HeldChangeDetail("texts.held.detail.rows", "text", Text: plan.Rows.Count.ToString(CultureInfo.InvariantCulture)));
            foreach (var row in plan.Rows.Take(5))
            {
                details.Add(new HeldChangeDetail("texts.held.detail." + row.Language, "text", Text: $"{row.Key}: {row.Value ?? "-"}"));
            }
        }

        return Task.FromResult(new HeldChangeDescription(null, details));
    }
}

/// <summary>Registers the text override service of the API host (slice S1.19c).</summary>
public static class TextRegistration
{
    public static IServiceCollection AddKernelTexts(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<ShippedTexts>();
        services.AddScoped<ITextOverrides, TextOverrideService>();
        services.AddScoped<IHeldChangeHandler, TextChangeHandler>();
        return services;
    }
}
