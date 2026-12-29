using System.Globalization;
using System.Text;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Payments;

/// <summary>A company bank account as the payment batch needs it: its company, currency and the code of its bank file template.</summary>
internal sealed record CompanyAccountRow(Guid Id, Guid CompanyId, string CurrencyCode, string? FileFormat, string BankCode, string AccountTitle);

/// <summary>
/// Reads of the company's bank accounts and bank file templates (kernel tables, read as the HR module reads other kernel facts, see <c>org.companies</c>) and the permission
/// the file store asks when the payment service stores a bank file (slice S1.40a): a person who may download the bank file may read it again, and the service alone may add it.
/// </summary>
internal sealed record BankTemplateChoice(Guid Id, string Code, string Language);

internal sealed class PaymentFiles(HrmDbContext db, IFieldEncryptorProvider keys)
{
    private readonly HashSet<Guid> _allowed = [];

    public void Allow(Guid batchId) => _allowed.Add(batchId);

    public void Revoke(Guid batchId) => _allowed.Remove(batchId);

    public bool Allows(Guid batchId) => _allowed.Contains(batchId);

    public async Task<CompanyAccountRow?> CompanyAccountAsync(Guid id, CancellationToken ct) =>
        (await db.Database.SqlQuery<CompanyAccountRow>($"""
            select id as "Id", company_id as "CompanyId", currency_code::text as "CurrencyCode", salary_file_format as "FileFormat", bank_code::text as "BankCode", account_title as "AccountTitle"
            from org.company_bank_accounts where id = {id} and not is_deleted
            """).ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault();

    /// <summary>The company account's number and IBAN decrypted for the check only; null for a value that is absent or cannot be read.</summary>
    public async Task<(string? Number, string? Iban)> CompanyAccountValuesAsync(Guid id, CancellationToken ct)
    {
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        var number = (await db.Database.SqlQuery<byte[]>($"select account_number as \"Value\" from org.company_bank_accounts where id = {id}").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault();
        var iban = (await db.Database.SqlQuery<byte[]?>($"select iban as \"Value\" from org.company_bank_accounts where id = {id}").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault();
        string? Plain(byte[]? cipher, string purpose)
        {
            try
            {
                return cipher is null ? null : Encoding.UTF8.GetString(enc.Decrypt(cipher, purpose));
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return null;
            }
        }

        return (Plain(number, "org.company_bank_accounts.account_number"), Plain(iban, "org.company_bank_accounts.iban"));
    }

    /// <summary>The active bank file layouts this company may use, by name (gap part G2).</summary>
    public async Task<List<BankTemplateChoice>> BankTemplatesAsync(Guid companyId, CancellationToken ct) =>
        await db.Database.SqlQuery<BankTemplateChoice>($"""
            select id as "Id", code::text as "Code", language::text as "Language" from doc.templates
            where kind = 'bank_file' and entity_type = {PaymentEvents.OwnerType} and is_active and active_version_id is not null and (company_id is null or company_id = {companyId})
            order by code, language, id
            """).ToListAsync(ct).ConfigureAwait(false);

    /// <summary>Whether the template is an active bank file template of the batch's record type that this company may use (its own or one for all companies).</summary>
    public async Task<bool> IsBankTemplateAsync(Guid templateId, Guid companyId, CancellationToken ct) =>
        (await db.Database.SqlQuery<int>($"""
            select 1 as "Value" from doc.templates
            where id = {templateId} and kind = 'bank_file' and entity_type = {PaymentEvents.OwnerType} and is_active and active_version_id is not null and (company_id is null or company_id = {companyId})
            """).ToListAsync(ct).ConfigureAwait(false)).Count > 0;
}

/// <summary>Files of a payment batch (owner type <c>hrm.payment_batches</c>): the bank file. Whoever may download the bank file reads it again; only the payment service adds it.</summary>
internal sealed class PaymentFileOwner(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope, PaymentFiles files) : IAttachmentOwner, IDeviceGatedAttachmentOwner
{
    public string OwnerType => PaymentEvents.OwnerType;

    /// <summary>A bank file states what every person in it is paid (S1.76b, FR-HRM-MSEC-09, R-2318).</summary>
    public string DeviceFunction => "hrm.payslip.view";

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var batch = await db.Set<PaymentBatch>().AsNoTracking().FirstOrDefaultAsync(b => b.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (batch is null)
        {
            return null;
        }

        var read = files.Allows(ownerId)
            || (await permissions.HasPermissionAsync(PaymentPermissions.BankFileDownload, cancellationToken).ConfigureAwait(false)
                && await scope.AllowsActionAsync(batch, PaymentBatchAccess.Scope, PaymentPermissions.BankFileDownload, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false));
        return new AttachmentOwnerAccess(batch.CompanyId, read, files.Allows(ownerId), read);
    }
}

/// <summary>
/// The bank file template's data (kernel template mechanism, entity type <c>hrm.payment_batches</c>, kind <c>bank_file</c>): the batch's values and its lines, taken from the lines' own
/// snapshot of the account. A bank's layout is the template's Scriban text (delimiter or fixed width, header, detail and trailer, padding and number formats are template code), so no
/// bank's format is in the product (R-177). Amounts are salary-class, account numbers personal-class; the template service logs a rendering that uses them.
/// </summary>
internal sealed class PaymentBatchTemplateData(HrmDbContext db, IFieldEncryptorProvider keys, IClock clock, EmploymentApplier applier, PaymentFiles files) : ITemplateDataProvider
{
    public string EntityType => PaymentEvents.OwnerType;

    public IReadOnlyList<TemplateFieldDefinition> Fields { get; } =
    [
        new("batch.number", "text", TemplateFieldClasses.General),
        new("batch.date", "date", TemplateFieldClasses.General),
        new("batch.value_date", "date", TemplateFieldClasses.General),
        new("batch.currency", "text", TemplateFieldClasses.General),
        new("batch.count", "int", TemplateFieldClasses.General),
        new("batch.total", "money", TemplateFieldClasses.Salary),
        new("batch.total_minor", "int", TemplateFieldClasses.Salary),
        new("batch.run_no", "text", TemplateFieldClasses.General),
        new("batch.narration", "text", TemplateFieldClasses.General),
        new("company.account_title", "text", TemplateFieldClasses.General),
        new("company.bank_code", "text", TemplateFieldClasses.General),
        new("company.account_number", "text", TemplateFieldClasses.Personal),
        new("company.iban", "text", TemplateFieldClasses.Personal),
        new("lines[].no", "int", TemplateFieldClasses.General),
        new("lines[].reference", "text", TemplateFieldClasses.General),
        new("lines[].amount", "money", TemplateFieldClasses.Salary),
        new("lines[].amount_minor", "int", TemplateFieldClasses.Salary),
        new("lines[].account_title", "text", TemplateFieldClasses.Personal),
        new("lines[].account_number", "text", TemplateFieldClasses.Personal),
        new("lines[].iban", "text", TemplateFieldClasses.Personal),
        new("lines[].iban_if_any", "text", TemplateFieldClasses.Personal), // G23 (R-3630): one of the two is enough for a layout that prints these
        new("lines[].account_number_if_any", "text", TemplateFieldClasses.Personal),
        new("lines[].bank_code", "text", TemplateFieldClasses.General),
        new("lines[].bank_name", "text", TemplateFieldClasses.General),
        new("lines[].employee_no", "text", TemplateFieldClasses.General),
        new("lines[].mode", "text", TemplateFieldClasses.General),
    ];

    public async Task<TemplateData?> LoadAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        if (!files.Allows(ownerId))
        {
            return null; // the bank file is made only by the payment service's download, which validates, records who and when and applies the data scope (review S1.40a M2)
        }

        return await ReadAsync(ownerId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The names and numbers of a batch the layout prints that people typed, as the file would hold them (review point R-3795): for the check of the batch only, never answered or logged.</summary>
    internal async Task<IReadOnlyList<(string Path, int? LineNo, string? Value)>> TypedTextsAsync(Guid batchId, IReadOnlyCollection<string> printed, CancellationToken ct)
    {
        var values = (await ReadAsync(batchId, ct).ConfigureAwait(false))?.Values;
        var typed = printed.Where(p => Array.Exists(Typed, t => p.EndsWith(t, StringComparison.Ordinal))).ToList();
        if (values is null || typed.Count == 0)
        {
            return [];
        }

        var company = (Dictionary<string, object?>)values["company"]!;
        var lines = ((List<object?>)values["lines"]!).Cast<Dictionary<string, object?>>().ToList();
        return
        [
            .. typed.Where(p => p.StartsWith("company.", StringComparison.Ordinal)).Select(p => (p, (int?)null, company[p["company.".Length..]] as string)),
            .. typed.Where(p => p.StartsWith("lines[].", StringComparison.Ordinal)).SelectMany(p => lines.Select(l => (p, (int?)l["no"], l[p["lines[].".Length..]] as string))),
        ];
    }

    /// <summary>The fields whose text somebody types; the references, amounts and dates are the system's own.</summary>
    private static readonly string[] Typed = [".account_title", ".account_number", ".account_number_if_any", ".iban", ".iban_if_any", ".bank_code", ".bank_name", ".employee_no"];

    private async Task<TemplateData?> ReadAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var batch = await db.Set<PaymentBatch>().AsNoTracking().FirstOrDefaultAsync(b => b.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (batch is null)
        {
            return null;
        }

        var decimals = Math.Clamp((await db.Database.SqlQuery<int>($"select decimals as \"Value\" from ref.currencies where code = {batch.CurrencyCode}").ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(2), 0, 4);
        var factor = (decimal)Math.Pow(10, decimals);
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        string? Plain(byte[]? cipher, string purpose)
        {
            try
            {
                return cipher is null ? null : Encoding.UTF8.GetString(enc.Decrypt(cipher, purpose));
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return null; // not written by the service that owns it, or under another key: the field is left empty, the validation names it
            }
        }
        var company = batch.CompanyBankAccountId is { } account ? await files.CompanyAccountAsync(account, cancellationToken).ConfigureAwait(false) : null;
        var companyNumber = batch.CompanyBankAccountId is { } id
            ? (await db.Database.SqlQuery<byte[]>($"select account_number as \"Value\" from org.company_bank_accounts where id = {id}").ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault()
            : null;
        var companyIban = batch.CompanyBankAccountId is { } id2
            ? (await db.Database.SqlQuery<byte[]?>($"select iban as \"Value\" from org.company_bank_accounts where id = {id2}").ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault()
            : null;
        var rows = await (from l in db.Set<PaymentLine>().AsNoTracking()
                          join r in db.Set<PayResult>().AsNoTracking() on l.ResultId equals r.Id
                          join e in db.Set<Employment>().AsNoTracking() on r.EmploymentId equals e.Id
                          where l.BatchId == ownerId
                          orderby l.LineNo
                          select new { Line = l, e.EmployeeNo }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var bankIds = rows.Select(r => r.Line.BankId).Where(b => b is not null).Select(b => b!.Value).Distinct().ToList();
        var banks = bankIds.Count == 0 ? [] : (await db.Database.SqlQuery<BankRow>($"""
            select id as "Id", code as "Code", coalesce(name_i18n ->> 'en', code) as "Name" from ref.banks where id = any({bankIds.ToArray()})
            """).ToListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(b => b.Id);
        var today = await applier.TodayAsync(batch.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var run = batch.PayRunId is { } runId ? await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false) : null;
        DateTime? Date(DateOnly? d) => d?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["batch"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["number"] = batch.BatchNo, ["date"] = Date(today), ["value_date"] = Date(batch.ValueDate), ["currency"] = batch.CurrencyCode, ["count"] = batch.LineCount, ["total"] = batch.TotalAmount,
                ["total_minor"] = (long)Math.Round(batch.TotalAmount * factor, MidpointRounding.AwayFromZero), ["run_no"] = run?.RunNo ?? string.Empty,
                ["narration"] = string.Create(CultureInfo.InvariantCulture, $"{run?.RunNo ?? batch.BatchNo}"),
            },
            ["company"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["account_title"] = company?.AccountTitle, ["bank_code"] = company?.BankCode,
                ["account_number"] = Plain(companyNumber, "org.company_bank_accounts.account_number"), ["iban"] = Plain(companyIban, "org.company_bank_accounts.iban"),
            },
            ["lines"] = rows.Select(x =>
            {
                var number = Plain(x.Line.AccountNumber, PaymentBatchService.NumberPurpose);
                var iban = Plain(x.Line.Iban, PaymentBatchService.IbanPurpose);
                return (object?)new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["no"] = x.Line.LineNo, ["reference"] = x.Line.PaymentReference, ["amount"] = x.Line.Amount, ["amount_minor"] = (long)Math.Round(x.Line.Amount * factor, MidpointRounding.AwayFromZero),
                    ["account_title"] = x.Line.AccountTitle, ["account_number"] = number, ["iban"] = iban, ["account_number_if_any"] = number, ["iban_if_any"] = iban,
                    ["bank_code"] = x.Line.BankId is { } b && banks.TryGetValue(b, out var bank) ? bank.Code : null, ["bank_name"] = x.Line.BankId is { } b2 && banks.TryGetValue(b2, out var bank2) ? bank2.Name : null,
                    ["employee_no"] = x.EmployeeNo, ["mode"] = x.Line.PaymentMode,
                };
            }).ToList(),
        };
        return new TemplateData(batch.CompanyId, values);
    }

    private sealed record BankRow(Guid Id, string Code, string Name);
}
