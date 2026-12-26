using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Expenses;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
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
internal sealed class CardStatementService(HrmDbContext db, IClock clock, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, ISettings settings, ITabularFiles files,
    ISensitiveAccessLog accessLog, EmploymentApplier applier) : ICardStatementService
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

        var holders = await HoldersAsync(company, input.Lines!, cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < holders.Count; i++)
        {
            if (holders[i] is null && !string.IsNullOrWhiteSpace(input.Lines![i].EmployeeNo))
            {
                errors[$"lines[{i}]"] = [CardMatchRules.CardholderUnknown];
            }
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        try
        {
            PeopleResult? result = null;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await ExpenseSettlement.LockAsync(db, company, cancellationToken).ConfigureAwait(false);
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
                foreach (var (l, holder) in input.Lines.Zip(holders))
                {
                    db.Add(new CardStatementLine
                    {
                        Id = Guid.CreateVersion7(now), CompanyId = company, StatementId = statement.Id, EmploymentId = holder, TxnDate = l.Date!.Value, Amount = l.Amount!.Value,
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
                lines = read.Lines.Select(l => new { l.RowNo, date = l.Date, amount = l.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture), l.CurrencyCode, l.Merchant, l.Reference, l.EmployeeNo }),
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
        var numbers = await NumbersAsync(rows.Select(l => l.EmploymentId).OfType<Guid>(), cancellationToken).ConfigureAwait(false);
        await RecordAsync(showAmount, "hrm.card_statement_lines", null, ["amount"], rows.Count, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            statement = new { statement.Id, statement.StatementRef, statement.CardIssuer, statement.CurrencyCode, statement.PaidBy, statement.PeriodStart, statement.PeriodEnd, statement.LineCount },
            items = rows.Select(l => new
            {
                l.Id, l.EmploymentId, employeeNo = l.EmploymentId is { } holder ? numbers.GetValueOrDefault(holder) : null, date = l.TxnDate, amount = showAmount ? l.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture) : null, l.CurrencyCode, l.Merchant, l.Reference,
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
                await ExpenseSettlement.LockAsync(db, statement.CompanyId, cancellationToken).ConfigureAwait(false);
                var now = clock.UtcNow;
                var people = await (from l in db.Set<CardStatementLine>().AsNoTracking()
                                    join c in db.Set<ExpenseClaimLine>().AsNoTracking() on l.ClaimLineId equals c.Id
                                    join k in db.Set<ExpenseClaim>().AsNoTracking() on c.ClaimId equals k.Id
                                    where l.StatementId == statement.Id && l.AlreadyReimbursed
                                    select k.EmploymentId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
                var counts = await MatchStatementAsync(statement, now, cancellationToken).ConfigureAwait(false);
                if (people.Count > 0)
                {
                    // A run may have let one of them go since (review S1.75d M1).
                    var today = await applier.TodayAsync(statement.CompanyId, now, cancellationToken).ConfigureAwait(false);
                    await ExpenseSettlement.RetryLateAsync(db, people, today, now, actor.UserId, cancellationToken).ConfigureAwait(false);
                }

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
        var found = claimLines.Where(c => CardMatchRules.Fits(Transaction(line), c) && !own.Contains(c.EmploymentId)).OrderBy(c => c.Date).ThenBy(c => c.LineId).ToList();
        var numbers = await NumbersAsync(found.Select(c => c.EmploymentId), cancellationToken).ConfigureAwait(false);
        await RecordAsync(showAmount, "hrm.expense_claim_lines", null, ["amount"], found.Count, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = found.Select(c => new
            {
                claimLineId = c.LineId, claimId = c.ClaimId, claimNo = c.ClaimNo, employmentId = c.EmploymentId, employeeNo = numbers.GetValueOrDefault(c.EmploymentId), date = c.Date,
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

            Matched(line, CardMatchRules.Manual, claimLineId, now);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await SettleAsync([line], statement, now, ct).ConfigureAwait(false);
            return line.MatchStatus == "matched" ? null : PeopleResult.Conflict(CardMatchRules.LineNotMatchable); // the claim was returned or cancelled meanwhile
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

                ExpenseSettlement.Unmatch(line, now, actor.UserId);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                var today = await applier.TodayAsync(line.CompanyId, now, ct).ConfigureAwait(false);
                return await ExpenseSettlement.RestoreAsync(db, claimLineId, statement.StatementRef, today, now, actor.UserId, ct).ConfigureAwait(false) is { } refusal ? PeopleResult.Conflict(refusal) : null;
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
                if (await db.Set<CardStatementLine>().AsNoTracking().Where(l => l.Id == lineId).Select(l => (Guid?)l.CompanyId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) is { } company)
                {
                    await ExpenseSettlement.LockAsync(db, company, cancellationToken).ConfigureAwait(false); // the line is read after it: a second person sees what the first one did (N4)
                }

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
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency); // a run that let the claim go changed the transaction at the same moment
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
        var transactions = lines.Select(Transaction).ToList();
        var companyPays = statement.PaidBy == CardMatchRules.PaidByCompany;
        if (companyPays)
        {
            transactions = await TwinsAsync(statement, transactions, ct).ConfigureAwait(false);
        }

        var made = new List<CardStatementLine>();
        // The caller's own claim lines take part in the rule (they can make a pair ambiguous), but a match of one is left for somebody else (FR-XM-32).
        foreach (var match in CardMatchRules.MatchAll(transactions, claimLines, tolerance, companyPays).Where(m => !own.Contains(person[m.ClaimLineId])))
        {
            var line = byId[match.TransactionId];
            Matched(line, match.Method, match.ClaimLineId, now);
            made.Add(line);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await SettleAsync(made, statement, now, ct).ConfigureAwait(false);
        var matched = made.Count(l => l.MatchStatus == "matched");
        return (matched, lines.Count - matched, made.Count(l => l.AlreadyReimbursed));
    }

    /// <summary>
    /// Marks the transactions whose twin (person, day, amount and currency) is on another statement of the company: overlapping statements list one purchase twice. An earlier copy that names nobody
    /// counts once a person has matched or ignored it: it may have been this very purchase, so a person decides again (re-review of S1.75d, N2).
    /// </summary>
    private async Task<List<CardTransaction>> TwinsAsync(CardStatement statement, List<CardTransaction> transactions, CancellationToken ct)
    {
        var people = transactions.Select(t => t.EmploymentId).OfType<Guid>().Distinct().ToList();
        var days = transactions.Select(t => t.Date).Distinct().ToList();
        var elsewhere = (await db.Set<CardStatementLine>().AsNoTracking()
            .Where(l => l.CompanyId == statement.CompanyId && l.StatementId != statement.Id && days.Contains(l.TxnDate) && ((l.EmploymentId == null && l.MatchStatus != "unmatched") || (l.EmploymentId != null && people.Contains(l.EmploymentId.Value))))
            .Select(l => new { l.EmploymentId, l.TxnDate, l.Amount, l.CurrencyCode }).ToListAsync(ct).ConfigureAwait(false)).Select(l => (l.EmploymentId, l.TxnDate, l.Amount, l.CurrencyCode.Trim())).ToHashSet();
        return [.. transactions.Select(t => t with { OnAnotherStatement = elsewhere.Contains((t.EmploymentId, t.Date, t.Amount, t.CurrencyCode)) || elsewhere.Contains((null, t.Date, t.Amount, t.CurrencyCode)) })];
    }

    private static CardTransaction Transaction(CardStatementLine l) => new(l.Id, l.EmploymentId, l.TxnDate, l.Amount, l.CurrencyCode.Trim(), l.Reference);

    /// <summary>What a match on a statement the company pays does to the claims: the line is left out, listed as already reimbursed, or (the claim was returned meanwhile) not matched after all.</summary>
    private async Task SettleAsync(List<CardStatementLine> matched, CardStatement statement, DateTimeOffset now, CancellationToken ct)
    {
        if (statement.PaidBy != CardMatchRules.PaidByCompany || matched.Count == 0)
        {
            return;
        }

        var today = await applier.TodayAsync(statement.CompanyId, now, ct).ConfigureAwait(false);
        foreach (var line in matched)
        {
            switch (await ExpenseSettlement.ExcludeAsync(db, line.ClaimLineId!.Value, statement.StatementRef, today, now, actor.UserId, ct).ConfigureAwait(false))
            {
                case ExpenseSettlement.Exclusion.Late:
                    line.AlreadyReimbursed = true;
                    Stamp(line, now);
                    break;
                case ExpenseSettlement.Exclusion.Gone:
                    ExpenseSettlement.Unmatch(line, now, actor.UserId);
                    break;
                default:
                    break;
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private void Matched(CardStatementLine line, string method, Guid claimLineId, DateTimeOffset now)
    {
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

    /// <summary>
    /// The cardholder of each line: the employment it names, or the one with the employee number in the company (of several, the one employed on the day); null when the line names nobody or
    /// the number is nobody's.
    /// </summary>
    private async Task<List<Guid?>> HoldersAsync(Guid companyId, IReadOnlyList<CardStatementLineInput> lines, CancellationToken ct)
    {
        var asked = lines.Where(l => l.EmploymentId is null && !string.IsNullOrWhiteSpace(l.EmployeeNo)).Select(l => l.EmployeeNo!.Trim()).Distinct().ToList();
        var found = asked.Count == 0 ? [] : await db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == companyId && e.EmployeeNo != null && asked.Contains(e.EmployeeNo))
            .Select(e => new { e.Id, e.EmployeeNo, e.JoiningDate, e.SeparationDate }).ToListAsync(ct).ConfigureAwait(false);
        var byNumber = found.ToLookup(e => e.EmployeeNo!);
        return [.. lines.Select(l =>
        {
            if (l.EmploymentId is not null || string.IsNullOrWhiteSpace(l.EmployeeNo))
            {
                return l.EmploymentId;
            }

            var people = byNumber[l.EmployeeNo.Trim()].ToList();
            var then = people.Count == 1 ? people : people.Where(e => e.JoiningDate <= l.Date && (e.SeparationDate == null || e.SeparationDate >= l.Date)).ToList();
            return then.Count == 1 ? then[0].Id : (Guid?)null;
        })];
    }

    private async Task<Dictionary<Guid, string?>> NumbersAsync(IEnumerable<Guid> employmentIds, CancellationToken ct)
    {
        var ids = employmentIds.Distinct().ToList();
        return await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.EmployeeNo }).ToDictionaryAsync(e => e.Id, e => (string?)e.EmployeeNo, ct).ConfigureAwait(false);
    }

    /// <summary>One access-log row for an answer that shows somebody's amounts (GHR-02; review S1.75d M4).</summary>
    private async Task RecordAsync(bool shown, string resource, Guid? id, IReadOnlyList<string> names, int count, CancellationToken ct)
    {
        if (shown && count > 0)
        {
            await accessLog.RecordAsync(resource, id, names, "view", count, ct).ConfigureAwait(false);
        }
    }

    private static string? Clip(string? value)
    {
        var v = value?.Trim();
        return string.IsNullOrEmpty(v) ? null : v.Length > TextLength ? v[..TextLength] : v;
    }
}
