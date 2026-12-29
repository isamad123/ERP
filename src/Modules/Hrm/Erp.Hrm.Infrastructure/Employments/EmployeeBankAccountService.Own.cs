using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.SelfService;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>
/// A person's own payment accounts (slice S1.68c, R-1113: read masked, one in full, logged) and their request to change them (slice G4, R-3620 to R-3623; FR-HRM-MOB-62, FR-HRM-EMP-06,
/// FR-XM-32): the employment comes from the sign-in, the change takes the same checks as HR's and always waits for a second person, whatever the customer's setting says for HR.
/// </summary>
internal sealed partial class EmployeeBankAccountService
{
    public const string OwnRequestsOff = "errors.hrm.bank_account.own_requests_off";
    public const string OwnWaiting = "errors.hrm.bank_account.own_waiting";
    public const string OwnNotWaiting = "errors.hrm.bank_account.own_not_waiting";
    public const string OwnNoneLeft = "errors.hrm.bank_account.own_none_left";
    public const string OwnChange = "errors.hrm.bank_account.own_change";

    /// <summary>How long the answer to a request stays on the person's page.</summary>
    private const int AnswerShownDays = 30;

    public async Task<PeopleResult> OwnAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        var employment = await OwnEmploymentAsync(employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return PeopleResult.NotFound;
        }

        var today = await applier.TodayAsync(employment.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var rows = await db.Set<EmployeeBankAccount>().AsNoTracking().Where(a => a.EmploymentId == employment.Id && (a.ValidTo == null || a.ValidTo > today))
            .OrderBy(a => a.Priority).ThenBy(a => a.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = employment.Id,
            // S1.100 (R-3141): how long a page shows a full number, the same for the phone and the web.
            revealSeconds = await RevealSecondsAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false),
            items = rows.Where(r => r.ValidFrom <= today).Select(r => OwnView(r, enc)),
            // G4: what starts later (an approved change), the first day a change may have, whether the person may ask here, and what came of their last request.
            upcoming = rows.Where(r => r.ValidFrom > today).OrderBy(r => r.ValidFrom).ThenBy(r => r.Priority).Select(r => OwnView(r, enc)),
            firstDay = await FirstDayAsync(employment, cancellationToken).ConfigureAwait(false),
            mayAsk = await permissions.HasPermissionAsync(SelfServicePermissions.ChangeCreate, cancellationToken).ConfigureAwait(false)
                && await MayAskAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false),
            request = await LastRequestAsync(employment, cancellationToken).ConfigureAwait(false),
        });
    }

    private static object OwnView(EmployeeBankAccount r, IFieldEncryptor enc) => new
    {
        id = r.Id,
        paymentMode = r.PaymentMode,
        bankId = r.BankId,
        accountTitle = r.AccountTitle,
        accountNumber = Masked(r.AccountNumber, BankAccountPlanner.NumberPurpose, enc),
        iban = Masked(r.Iban, BankAccountPlanner.IbanPurpose, enc),
        splitKind = r.SplitKind,
        splitValue = r.SplitValue,
        validFrom = r.ValidFrom,
        validTo = r.ValidTo,
        rowVersion = r.RowVersion,
    };

    /// <summary>The first day a new account may start without a special reason: today in the company, or the joining date when that is later.</summary>
    private async Task<DateOnly> FirstDayAsync(Employment employment, CancellationToken ct)
    {
        var today = await applier.TodayAsync(employment.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        return today > employment.JoiningDate ? today : employment.JoiningDate;
    }

    /// <summary>Whether the company takes such requests here (R-3623). That they wait for a second person is not a setting.</summary>
    private async Task<bool> MayAskAsync(Guid companyId, CancellationToken ct) =>
        (await settings.GetAsync(HrmSettingKeys.HrmSspBankAccountRequests, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value.ValueKind != JsonValueKind.False;

    /// <summary>
    /// The person's last request about their accounts, asked from the sign-in they use now (R-3711), while it waits and for a month after it was answered: what was asked, with the last characters of a number
    /// only, and why it was refused. One approved after the day it asked for shows the day it started (R-3715).
    /// </summary>
    private async Task<object?> LastRequestAsync(Employment employment, CancellationToken ct)
    {
        if (await held.LatestAsync(BankAccountPlanner.OwnKind, employment.Id, ct, requestedBy: actor.UserId).ConfigureAwait(false) is not { } r
            || (r.Status != "pending" && (r.DecidedAt ?? r.ExpiresAt).AddDays(AnswerShownDays) < clock.UtcNow))
        {
            return null;
        }

        DateOnly? started = r is { Status: "approved", DecidedAt: { } decided } ? await applier.TodayAsync(employment.CompanyId, decided, ct).ConfigureAwait(false) : null;
        DateOnly? Began(DateOnly? asked) => asked < started ? started : asked;
        return new
        {
            id = r.RequestId,
            status = r.Status,
            requestedAt = r.RequestedAt,
            expiresAt = r.ExpiresAt,
            decidedAt = r.DecidedAt,
            reason = r.Status is "pending" or "rejected" ? r.Reason : null, // once it is refused, the reason is the one of whoever refused it
            changes = (BankPlan.Read(r.Payload)?.Ops ?? []).Select(o => new
            {
                action = o.Action,
                accountId = o.Action == "add" ? (Guid?)null : o.Id,
                paymentMode = o.PaymentMode,
                bankId = o.BankId,
                accountTitle = o.AccountTitle,
                last4 = o.IbanLast4 ?? o.AccountNumberLast4,
                splitKind = o.SplitKind,
                splitValue = o.SplitValue,
                from = Began(o.From),
                validTo = o.Action == "end" ? Began(o.ValidTo) : o.ValidTo,
            }),
        };
    }

    // ================================================================== the person's own request (G4, CR-250; FR-HRM-MOB-62, EMP-06, FR-XM-32)

    public async Task<PeopleResult> RequestOwnAsync(OwnBankAccountsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(SelfServicePermissions.ChangeCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var inputs = request.Changes ?? [];
        var reason = request.Reason?.Trim();
        if (Shape(inputs, reason, null) is { } wrong)
        {
            return wrong;
        }

        var employment = await OwnEmploymentAsync(request.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return PeopleResult.NotFound;
        }

        return await MayAskAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false)
            ? await RunAsync(employment, inputs, reason, null, own: true, cancellationToken).ConfigureAwait(false)
            : PeopleResult.Conflict(OwnRequestsOff);
    }

    public async Task<PeopleResult> WithdrawOwnAsync(Guid requestId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SelfServicePermissions.ChangeCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var me = actor.UserId;
        foreach (var employment in await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == me).Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await held.LatestAsync(BankAccountPlanner.OwnKind, employment, cancellationToken, requestedBy: me).ConfigureAwait(false) is not { } last || last.RequestId != requestId)
            {
                continue;
            }

            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await held.WithdrawAsync(BankAccountPlanner.OwnKind, employment, requestId, tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false))
            {
                return await RollbackAsync(tx, PeopleResult.Conflict(OwnNotWaiting), cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = requestId, status = "withdrawn" });
        }

        return PeopleResult.NotFound; // somebody else's request, or none
    }

    /// <summary>Tells the people who decide that a request waits: ids and the employee number, never an account.</summary>
    private void TellHr(Employment employment, Guid requestId) =>
        applier.RaiseFor(EmploymentEvents.OwnBankAccountRequested, "hrm.employment", employment.Id, clock.UtcNow, actor.UserId, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["request_id"] = requestId,
            ["employment_id"] = employment.Id,
            ["company_id"] = employment.CompanyId,
            ["employee_no"] = employment.EmployeeNo,
            ["requested_by"] = actor.UserId,
        });

    private async Task<int> RevealSecondsAsync(Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(HrmSettingKeys.HrmMobileBankRevealSeconds, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var seconds) ? seconds : 15; // the setting's own default
    }

    public async Task<PeopleResult> RevealOwnAsync(Guid accountId, CancellationToken cancellationToken)
    {
        var row = await db.Set<EmployeeBankAccount>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken).ConfigureAwait(false);
        var employment = row is null ? null : await OwnEmploymentAsync(row.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (row is null || employment is null)
        {
            return PeopleResult.NotFound; // another person's account is "not found", never "forbidden"
        }

        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        string? Plain(byte[]? value, string purpose) => value is null ? null : Encoding.UTF8.GetString(enc.Decrypt(value, purpose));
        string? number, iban;
        try
        {
            number = Plain(row.AccountNumber, BankAccountPlanner.NumberPurpose);
            iban = Plain(row.Iban, BankAccountPlanner.IbanPurpose);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return PeopleResult.Conflict(Unreadable);
        }

        var shown = new List<string>();
        if (row.AccountNumber is not null)
        {
            shown.Add("account_number");
        }

        if (row.Iban is not null)
        {
            shown.Add("iban");
        }

        if (shown.Count > 0)
        {
            await accessLog.RecordAsync(EmployeeBankAccountAccess.Fields.Resource, row.Id, shown, "view", 1, cancellationToken).ConfigureAwait(false); // before the answer (GHR-02)
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, accountNumber = number, iban });
    }

    private async Task<Employment?> OwnEmploymentAsync(Guid? employmentId, CancellationToken ct)
    {
        var user = actor.UserId;
        var query = db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == user && CurrentStatuses.Contains(e.Status));
        if (employmentId is { } id && id != Guid.Empty)
        {
            query = query.Where(e => e.Id == id);
        }

        return await query.OrderByDescending(e => e.IsPrimary).ThenBy(e => e.EmployeeNo).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }
}
