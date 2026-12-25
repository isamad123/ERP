using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Expenses;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Expenses;

/// <summary>
/// Corporate card statements (slice S1.75d, FR-HRM-EXP-08, FR-XM-32, R-2050, R-2051). An import stores the statement and its transactions and matches each by the claim number it names,
/// or by amount and date (the tolerance is <c>hrm.exp.card_match_days</c>), on its own only when the pair is the only one both ways. The rest wait for a person to choose a claim line,
/// ignore the transaction with a reason or run the matching again after more claims arrive. A claim line is matched at most once (database rule). On a statement the company pays, a match
/// takes the line out of what the claim pays (<see cref="ExpenseSettlement"/>), or lists the transaction as already reimbursed. The caller's data scope covers the statement's company on
/// every call; nobody handles a transaction on their own card, or a claim line of their own whether or not the statement names a cardholder. Amounts follow the salary class.
/// </summary>
internal sealed class CardStatementService(HrmDbContext db, IClock clock, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, ISettings settings, ITabularFiles files) : ICardStatementService
{
    private const int TextLength = 200;
    private static readonly string[] OpenClaimStates = ["submitted", "approved", "reimbursed"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ImportAsync(CardStatementInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(CardStatementPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.CompanyId is null)
        {
            errors["companyId"] = ["errors.data.required"];
        }

        var reference = input.StatementRef?.Trim();
        if (string.IsNullOrEmpty(reference) || reference.Length > TextLength)
        {
            errors["statementRef"] = ["errors.data.required"];
        }

        var currency = input.CurrencyCode?.Trim().ToUpperInvariant();
        if (currency is not { Length: 3 })
        {
            errors["currencyCode"] = ["errors.data.required"];
        }

        if (input.PaidBy is not (CardMatchRules.PaidByCompany or CardMatchRules.PaidByEmployee))
        {
            errors["paidBy"] = [CardMatchRules.PaidByRequired];
        }

        if (input.PeriodStart is { } start && input.PeriodEnd is { } end && end < start)
        {
            errors["periodEnd"] = ["errors.data.invalid_request"];
        }

        if (input.Lines is null or { Count: 0 })
        {
            errors["lines"] = [CardMatchRules.NoLines];
        }
        else if (input.Lines.Count > CardMatchRules.MaxLines)
        {
            errors["lines"] = [CardMatchRules.TooManyLines];
        }
        else
        {
            for (var i = 0; i < input.Lines.Count; i++)
            {
                var l = input.Lines[i];
                if (l.Date is null || l.Amount is null or 0m || (l.CurrencyCode is { } c && c.Trim().Length != 3))
                {
                    errors[$"lines[{i}]"] = ["errors.data.invalid_request"];
                }
            }
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var company = input.CompanyId!.Value;
        if (!await InScopeAsync(new CardStatement { CompanyId = company, StatementRef = reference!, CurrencyCode = currency!, PaidBy = input.PaidBy! }, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound; // another company's statements are never confirmed to exist
        }

        try
        {
            PeopleResult? result = null;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                var existing = await db.Set<CardStatement>().AsNoTracking().Where(s => s.CompanyId == company).Select(s => s.StatementRef).ToListAsync(cancellationToken).ConfigureAwait(false);
                if (existing.Exists(r => string.Equals(r, reference, StringComparison.OrdinalIgnoreCase)))
                {
                    result = PeopleResult.Conflict(CardMatchRules.StatementExists);
                    return;
                }

                var now = clock.UtcNow;
                var statement = new CardStatement
                {
                    Id = Guid.CreateVersion7(now), CompanyId = company, StatementRef = reference!, CardIssuer = Clip(input.CardIssuer), CurrencyCode = currency!, PaidBy = input.PaidBy!,
                    PeriodStart = input.PeriodStart, PeriodEnd = input.PeriodEnd, LineCount = input.Lines!.Count,
                    CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
                };
                db.Add(statement);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); // the statement first: the model has no navigation to order the lines after it
                foreach (var l in input.Lines)
                {
                    db.Add(new CardStatementLine
                    {
                        Id = Guid.CreateVersion7(now), CompanyId = company, StatementId = statement.Id, EmploymentId = l.EmploymentId, TxnDate = l.Date!.Value, Amount = l.Amount!.Value,
                        CurrencyCode = (l.CurrencyCode?.Trim().ToUpperInvariant()) ?? currency!, Merchant = Clip(l.Merchant), Reference = Clip(l.Reference), MatchStatus = "unmatched",
                        CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
                    });
                }

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                var counts = await MatchStatementAsync(statement, now, cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                result = new PeopleResult(PeopleOutcome.Created, Body: new { id = statement.Id, lineCount = statement.LineCount, matched = counts.Matched, unmatched = counts.Unmatched, alreadyReimbursed = counts.AlreadyReimbursed });
            }).ConfigureAwait(false);
            return result!;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }

    public async Task<PeopleResult> ReadFileAsync(CardFileRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CardStatementPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        static PeopleResult File(string key) => PeopleResult.Fields(new Dictionary<string, string[]> { ["file"] = [key] });
        if (files.Detect(request.Content, request.FileName) is not { } format)
        {
            return File("errors.import.unsupported_file");
        }

        try
        {
            using var file = files.Open(request.Content, format, null, null, CardFileRules.MaxBytes, CardMatchRules.MaxLines + 1);
            if (request.Columns is null)
            {
                return new PeopleResult(PeopleOutcome.Done, Body: new { headers = file.Headers, columns = CardFileRules.Suggest(file.Headers) });
            }

            var rows = file.Rows().Take(CardMatchRules.MaxLines + 1).ToList();
            if (rows.Count > CardMatchRules.MaxLines)
            {
                return File(CardMatchRules.TooManyLines);
            }

            var read = CardFileRules.Read(file.Headers, rows, request.Columns, request.DateFormat);
            return read.FieldErrors.Count > 0 ? PeopleResult.Fields(read.FieldErrors) : new PeopleResult(PeopleOutcome.Done, Body: new
            {
                lines = read.Lines.Select(l => new { l.RowNo, date = l.Date, amount = l.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture), l.CurrencyCode, l.Merchant, l.Reference }),
                problems = read.Problems.Take(50).Select(p => new { p.RowNo, p.Column, error = p.Key }),
                problemCount = read.Problems.Count,
            });
        }
        catch (TabularFileException ex)
        {
            return File(ex.ErrorKey);
        }
    }

    public async Task<PeopleResult> LinesAsync(Guid statementId, string? status, CancellationToken cancellationToken)
    {
        var statement = await ReadableAsync(statementId, cancellationToken).ConfigureAwait(false);
        if (statement is null)
        {
            return await DeniedAsync(cancellationToken).ConfigureAwait(false);
        }

        var query = db.Set<CardStatementLine>().AsNoTracking().Where(l => l.StatementId == statementId);
        if (status is "unmatched" or "matched" or "ignored")
        {
            query = query.Where(l => l.MatchStatus == status);
        }

        var rows = await query.OrderBy(l => l.TxnDate).ThenBy(l => l.Id).Take(CardMatchRules.MaxLines).ToListAsync(cancellationToken).ConfigureAwait(false);
        var map = await fields.ForAsync(CardStatementLineAccess.Fields, "read", statement.CompanyId, cancellationToken).ConfigureAwait(false);
        var showAmount = map.Of("amount") >= FieldAccessLevel.ReadOnly;
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            statement = new { statement.Id, statement.StatementRef, statement.CardIssuer, statement.CurrencyCode, statement.PaidBy, statement.PeriodStart, statement.PeriodEnd, statement.LineCount },
            items = rows.Select(l => new
            {
                l.Id, l.EmploymentId, date = l.TxnDate, amount = showAmount ? l.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture) : null, l.CurrencyCode, l.Merchant, l.Reference,
                status = l.MatchStatus, method = l.MatchMethod, l.ClaimLineId, l.MatchedAt, l.AlreadyReimbursed, l.IgnoreReason,
            }),
        });
    }

    public async Task<PeopleResult> RematchAsync(Guid statementId, CancellationToken cancellationToken)
    {
        var statement = await WritableAsync(statementId, cancellationToken).ConfigureAwait(false);
        if (statement is null)
        {
            return await DeniedAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            PeopleResult? result = null;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                var counts = await MatchStatementAsync(statement, clock.UtcNow, cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                result = new PeopleResult(PeopleOutcome.Done, Body: new { id = statement.Id, matched = counts.Matched, unmatched = counts.Unmatched, alreadyReimbursed = counts.AlreadyReimbursed });
            }).ConfigureAwait(false);
            return result!;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }

    public async Task<PeopleResult> CandidatesAsync(Guid lineId, CancellationToken cancellationToken)
    {
        var line = await LineAsync(lineId, track: false, cancellationToken).ConfigureAwait(false);
        if (line is null)
        {
            return await DeniedAsync(cancellationToken).ConfigureAwait(false);
        }

        var claimLines = await ClaimLinesAsync(line.CompanyId, [line.Amount], cancellationToken).ConfigureAwait(false);
        var own = await OwnEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var map = await fields.ForAsync(CardStatementLineAccess.Fields, "read", line.CompanyId, cancellationToken).ConfigureAwait(false);
        var showAmount = map.Of("amount") >= FieldAccessLevel.ReadOnly;
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = claimLines.Where(c => CardMatchRules.Fits(Transaction(line), c) && !own.Contains(c.EmploymentId)).OrderBy(c => c.Date).ThenBy(c => c.LineId).Select(c => new
            {
                claimLineId = c.LineId, claimId = c.ClaimId, claimNo = c.ClaimNo, employmentId = c.EmploymentId, date = c.Date,
                amount = showAmount ? c.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture) : null, currencyCode = c.CurrencyCode,
            }),
        });
    }

    public async Task<PeopleResult> MatchAsync(Guid lineId, CardMatchBody body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (body.ClaimLineId is not { } claimLineId)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["claimLineId"] = ["errors.data.required"] });
        }

        return await ChangeAsync(lineId, async (line, statement, own, now, ct) =>
        {
            if (line.MatchStatus != "unmatched")
            {
                return PeopleResult.Conflict(CardMatchRules.NotUnmatched);
            }

            var chosen = (await ClaimLinesAsync(line.CompanyId, [line.Amount], ct).ConfigureAwait(false)).Find(c => c.LineId == claimLineId && CardMatchRules.Fits(Transaction(line), c));
            if (chosen is null)
            {
                return PeopleResult.Conflict(CardMatchRules.LineNotMatchable);
            }

            if (own.Contains(chosen.EmploymentId))
            {
                return PeopleResult.Forbidden(CardMatchRules.OwnCard);
            }

            await ApplyAsync(line, statement, CardMatchRules.Manual, claimLineId, now, ct).ConfigureAwait(false);
            return null;
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<PeopleResult> UnmatchAsync(Guid lineId, CancellationToken cancellationToken) =>
        ChangeAsync(lineId, async (line, statement, own, now, ct) =>
        {
            if (line.MatchStatus == "unmatched")
            {
                return PeopleResult.Conflict(CardMatchRules.NotMatched);
            }

            if (line.ClaimLineId is { } claimLineId)
            {
                var person = await (from l in db.Set<ExpenseClaimLine>().AsNoTracking() join c in db.Set<ExpenseClaim>().AsNoTracking() on l.ClaimId equals c.Id where l.Id == claimLineId select (Guid?)c.EmploymentId)
                    .FirstOrDefaultAsync(ct).ConfigureAwait(false);
                if (person is { } p && own.Contains(p))
                {
                    return PeopleResult.Forbidden(CardMatchRules.OwnCard);
                }

                if (!await ExpenseSettlement.RestoreAsync(db, claimLineId, statement.StatementRef, now, actor.UserId, ct).ConfigureAwait(false))
                {
                    return PeopleResult.Conflict(CardMatchRules.ClaimFinished);
                }
            }

            ExpenseSettlement.Unmatch(line, now, actor.UserId);
            return null;
        }, cancellationToken);

    public Task<PeopleResult> IgnoreAsync(Guid lineId, CardMatchBody body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        var reason = body.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 500)
        {
            return Task.FromResult(PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = ["errors.data.required"] }));
        }

        return ChangeAsync(lineId, (line, _, _, now, _) =>
        {
            if (line.MatchStatus != "unmatched")
            {
                return Task.FromResult<PeopleResult?>(PeopleResult.Conflict(CardMatchRules.NotUnmatched));
            }

            line.MatchStatus = "ignored";
            line.IgnoreReason = reason;
            Stamp(line, now);
            return Task.FromResult<PeopleResult?>(null);
        }, cancellationToken);
    }

    private async Task<PeopleResult> ChangeAsync(Guid lineId, Func<CardStatementLine, CardStatement, HashSet<Guid>, DateTimeOffset, CancellationToken, Task<PeopleResult?>> change, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CardStatementPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        try
        {
            PeopleResult? result = null;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                var line = await LineAsync(lineId, track: true, cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    result = PeopleResult.NotFound;
                    return;
                }

                var own = await OwnEmploymentsAsync(cancellationToken).ConfigureAwait(false);
                if (line.EmploymentId is { } holder && own.Contains(holder))
                {
                    result = PeopleResult.Forbidden(CardMatchRules.OwnCard);
                    return;
                }

                var statement = await db.Set<CardStatement>().AsNoTracking().FirstAsync(s => s.Id == line.StatementId, cancellationToken).ConfigureAwait(false);
                var refusal = await change(line, statement, own, clock.UtcNow, cancellationToken).ConfigureAwait(false);
                if (refusal is not null)
                {
                    result = refusal;
                    return;
                }

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                result = new PeopleResult(PeopleOutcome.Done, Body: new { id = line.Id, status = line.MatchStatus, method = line.MatchMethod, claimLineId = line.ClaimLineId, alreadyReimbursed = line.AlreadyReimbursed });
            }).ConfigureAwait(false);
            return result!;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return pg.SqlState == PostgresErrorCodes.UniqueViolation ? PeopleResult.Conflict(CardMatchRules.ClaimLineTaken) : PersonService.Refusal(pg);
        }
    }

    private async Task<(int Matched, int Unmatched, int AlreadyReimbursed)> MatchStatementAsync(CardStatement statement, DateTimeOffset now, CancellationToken ct)
    {
        var lines = await db.Set<CardStatementLine>().Where(l => l.StatementId == statement.Id && l.MatchStatus == "unmatched").OrderBy(l => l.TxnDate).ThenBy(l => l.Id).ToListAsync(ct).ConfigureAwait(false);
        var tolerance = await ToleranceAsync(statement.CompanyId, ct).ConfigureAwait(false);
        var own = await OwnEmploymentsAsync(ct).ConfigureAwait(false);
        var claimLines = await ClaimLinesAsync(statement.CompanyId, [.. lines.Select(l => l.Amount).Distinct()], ct).ConfigureAwait(false);
        var byId = lines.ToDictionary(l => l.Id);
        var person = claimLines.ToDictionary(c => c.LineId, c => c.EmploymentId);
        var matched = 0;
        var late = 0;
        // The caller's own claim lines take part in the rule (they can make a pair ambiguous), but a match of one is left for somebody else (FR-XM-32).
        foreach (var match in CardMatchRules.MatchAll([.. lines.Select(Transaction)], claimLines, tolerance).Where(m => !own.Contains(person[m.ClaimLineId])))
        {
            var line = byId[match.TransactionId];
            await ApplyAsync(line, statement, match.Method, match.ClaimLineId, now, ct).ConfigureAwait(false);
            matched++;
            late += line.AlreadyReimbursed ? 1 : 0;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return (matched, lines.Count - matched, late);
    }

    private static CardTransaction Transaction(CardStatementLine l) => new(l.Id, l.EmploymentId, l.TxnDate, l.Amount, l.CurrencyCode.Trim(), l.Reference);

    private async Task ApplyAsync(CardStatementLine line, CardStatement statement, string method, Guid claimLineId, DateTimeOffset now, CancellationToken ct)
    {
        line.AlreadyReimbursed = statement.PaidBy == CardMatchRules.PaidByCompany
            && !await ExpenseSettlement.ExcludeAsync(db, claimLineId, statement.StatementRef, now, actor.UserId, ct).ConfigureAwait(false);
        line.MatchStatus = "matched";
        line.MatchMethod = method;
        line.ClaimLineId = claimLineId;
        line.MatchedAt = now;
        Stamp(line, now);
    }

    private void Stamp(CardStatementLine line, DateTimeOffset now)
    {
        line.UpdatedAt = now;
        line.UpdatedBy = actor.UserId;
        line.RowVersion++;
    }

    /// <summary>The claim lines of this company for one of the amounts: of a claim that was submitted, approved or reimbursed, in the currency and for the amount paid, not matched to a transaction.</summary>
    private async Task<List<CardClaimLine>> ClaimLinesAsync(Guid companyId, decimal[] amounts, CancellationToken ct)
    {
        var rows = await (
            from l in db.Set<ExpenseClaimLine>().AsNoTracking()
            join c in db.Set<ExpenseClaim>().AsNoTracking() on l.ClaimId equals c.Id
            where c.CompanyId == companyId && OpenClaimStates.Contains(c.Status) && amounts.Contains(l.OriginalAmount ?? l.Amount)
                && !db.Set<CardStatementLine>().Any(m => m.ClaimLineId == l.Id && m.MatchStatus == "matched")
            select new { l.Id, l.ClaimId, c.ClaimNo, c.EmploymentId, l.ExpenseDate, Amount = l.OriginalAmount ?? l.Amount, Currency = l.OriginalCurrencyCode ?? c.CurrencyCode }).ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(r => new CardClaimLine(r.Id, r.ClaimId, r.ClaimNo, r.EmploymentId, r.ExpenseDate, r.Amount, r.Currency.Trim())).ToList();
    }

    /// <summary>Every employment of the caller: a transaction or a claim line of theirs is somebody else's to handle (FR-XM-32).</summary>
    private async Task<HashSet<Guid>> OwnEmploymentsAsync(CancellationToken ct) =>
        [.. await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false)];

    private async Task<bool> InScopeAsync(CardStatement statement, CancellationToken ct) =>
        await scope.AllowsAsync(statement, CardStatementAccess.Scope, "manage", Source, ct).ConfigureAwait(false);

    private async Task<int> ToleranceAsync(Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(Contracts.Generated.HrmSettingKeys.HrmExpCardMatchDays, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
    }

    /// <summary>A transaction the caller may work on: the right to manage statements, whose data scope covers the statement's company.</summary>
    private async Task<CardStatementLine?> LineAsync(Guid lineId, bool track, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(CardStatementPermissions.Manage, ct).ConfigureAwait(false))
        {
            return null;
        }

        var query = track ? db.Set<CardStatementLine>() : db.Set<CardStatementLine>().AsNoTracking();
        var line = await query.FirstOrDefaultAsync(l => l.Id == lineId, ct).ConfigureAwait(false);
        var statement = line is null ? null : await db.Set<CardStatement>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == line.StatementId, ct).ConfigureAwait(false);
        return statement is not null && await InScopeAsync(statement, ct).ConfigureAwait(false) ? line : null;
    }

    private async Task<CardStatement?> ReadableAsync(Guid id, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync("hrm.card_statements.read", ct).ConfigureAwait(false))
        {
            return null;
        }

        var row = await db.Set<CardStatement>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false);
        return row is not null && await scope.AllowsAsync(row, CardStatementAccess.Scope, "read", Source, ct).ConfigureAwait(false) ? row : null;
    }

    private async Task<CardStatement?> WritableAsync(Guid id, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(CardStatementPermissions.Manage, ct).ConfigureAwait(false))
        {
            return null;
        }

        var row = await db.Set<CardStatement>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false);
        return row is not null && await InScopeAsync(row, ct).ConfigureAwait(false) ? row : null;
    }

    private async Task<PeopleResult> DeniedAsync(CancellationToken ct) =>
        await permissions.HasPermissionAsync(CardStatementPermissions.Manage, ct).ConfigureAwait(false) ? PeopleResult.NotFound : PeopleResult.Forbidden();

    private static string? Clip(string? value)
    {
        var v = value?.Trim();
        return string.IsNullOrEmpty(v) ? null : v.Length > TextLength ? v[..TextLength] : v;
    }
}
