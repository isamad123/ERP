using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Choices;
using Erp.Hrm.Application.Expenses;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Contracts.Payroll;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Erp.BuildingBlocks.Contracts.Api;

namespace Erp.Hrm.Api.Expenses;

/// <summary>
/// The expense claim endpoints of slice S1.42 (FR-HRM-EXP-02, EXP-03, EXP-05, GHR-06, FR-XM-29, FR-XM-32): make and change a draft claim with its lines,
/// submit it to its route, cancel a draft, read the claim as an approver or claimant may see it, record an approver's decision on each line, and list the
/// open claims of an employment for clearance. The generated reads (<c>/api/hrm/expense-claims</c>, <c>/api/hrm/expense-claim-lines</c>) list the claims in
/// the caller's data scope with amounts for holders of salary-class access only; their generated writes are closed. A claim is decided, and a submitted claim
/// withdrawn, through the shared approval endpoints (<c>/api/wf</c>). Receipts are uploaded to <c>/api/doc/attachments</c> with owner type
/// <c>hrm.expense_claims</c>. Answers are as for the person endpoints; a claim that waits for a decision is 202.
/// </summary>
public static class ExpenseEndpoints
{
    private const string Claims = "hrm.expense_claims";
    private const string Cards = "hrm.card_statements";
    private const string CardLines = "hrm.card_statement_lines";
    private const string Trips = "hrm.travel_requests";
    private static readonly EntitlementMetadata Payroll = new("hrm.payroll", "hrm");

    public static IEndpointRouteBuilder MapHrmExpenseEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapGet("/api/hrm/expense-categories/choices", async (Guid companyId, IFormChoiceService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ExpenseCategoryAsync(companyId, ct).ConfigureAwait(false))), "catalog", "hrm.expense_categories", "hrm.expense_categories.create");
        Tag(app.MapPost("/api/hrm/expense-claims", async (ExpenseClaimInput body, IExpenseClaimService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", Claims, ExpensePermissions.Create);
        Tag(app.MapGet("/api/hrm/expense-claims/new-context", async (Guid? employmentId, IExpenseClaimService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.NewClaimContextAsync(employmentId, ct).ConfigureAwait(false))), "catalog", Claims, ExpensePermissions.Create);
        Tag(app.MapPut("/api/hrm/expense-claims/{id:guid}", async (Guid id, ExpenseClaimInput body, IExpenseClaimService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), "record_action", Claims, ExpensePermissions.Create);
        Tag(app.MapPost("/api/hrm/expense-claims/{id:guid}/submit", async (Guid id, ExpenseRowVersion? body, IExpenseClaimService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(id, body?.RowVersion, ct).ConfigureAwait(false))), "record_action", Claims, ExpensePermissions.Create);
        Tag(app.MapPost("/api/hrm/expense-claims/{id:guid}/cancel", async (Guid id, ExpenseRowVersion? body, IExpenseClaimService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, body?.RowVersion, ct).ConfigureAwait(false))), "record_action", Claims, ExpensePermissions.Create);
        Tag(app.MapGet("/api/hrm/expense-claims/{id:guid}/detail", async (Guid id, IExpenseClaimService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Claims, ExpensePermissions.Read); // S1.68d review M3 (R-1224): own pay figures, behind the payslip gate on a phone
        Tag(app.MapPost("/api/hrm/expense-claims/{id:guid}/line-decisions", async (Guid id, ExpenseDecisionsInput body, IExpenseClaimService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DecideLinesAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Claims, ExpensePermissions.Decide);
        Tag(app.MapPost("/api/hrm/expense-claims/{id:guid}/payment", async (Guid id, ExpenseClaimMove body, IExpenseClaimService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MovePaymentAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Claims, OffCyclePermissions.ExpensePaymentCreate); // X3, R-3355
        Tag(app.MapGet("/api/hrm/employments/{id:guid}/open-expense-claims", async (Guid id, IExpenseClaimService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OpenClaimsAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.employments", ExpensePermissions.Read);

        // Part G29 (R-3939): who the claims and trips of a page belong to.
        Tag(app.MapGet("/api/hrm/expense-claims/people", async (Guid[] ids, IRecordPeople s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OfClaimsAsync(ids, ct).ConfigureAwait(false))), "catalog", Claims, ExpensePermissions.Read);
        Tag(app.MapGet("/api/hrm/travel-requests/people", async (Guid[] ids, IRecordPeople s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.OfTripsAsync(ids, ct).ConfigureAwait(false))), "catalog", Trips, TravelPermissions.Read);

        // S1.75d (FR-HRM-EXP-08): corporate card statements and their matching to claim lines.
        Tag(app.MapPost("/api/hrm/card-statements", async (CardStatementInput body, ICardStatementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ImportAsync(body, ct).ConfigureAwait(false))), "create", Cards, CardStatementPermissions.Manage);
        Tag(app.MapPost("/api/hrm/card-statements/read-file", async (HttpRequest request, ICardStatementService s, CancellationToken ct) =>
        {
            if (!request.HasFormContentType || (await request.ReadFormAsync(ct).ConfigureAwait(false)) is not { } form || form.Files.GetFile("file") is not { Length: > 0 and <= CardFileRules.MaxBytes } file)
            {
                return PersonEndpoints.Answer(PeopleResult.Fields(new Dictionary<string, string[]> { ["file"] = ["errors.import.unsupported_file"] }));
            }

            using var content = new MemoryStream();
            await file.CopyToAsync(content, ct).ConfigureAwait(false);
            string? Of(string name) => form.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v.ToString()) ? v.ToString() : null;
            var columns = Of("dateColumn") is null && Of("amountColumn") is null ? null : new CardFileColumns(Of("dateColumn"), Of("amountColumn"), Of("currencyColumn"), Of("merchantColumn"), Of("referenceColumn"), Of("employeeNoColumn"));
            return PersonEndpoints.Answer(await s.ReadFileAsync(new CardFileRequest(content.ToArray(), file.FileName, columns, Of("dateFormat")), ct).ConfigureAwait(false));
        }).DisableAntiforgery(), "create", Cards, CardStatementPermissions.Manage);
        Tag(app.MapGet("/api/hrm/card-statements/{id:guid}/lines", async (Guid id, string? status, ICardStatementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.LinesAsync(id, status, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Cards, "hrm.card_statements.read");
        Tag(app.MapPost("/api/hrm/card-statements/{id:guid}/rematch", async (Guid id, ICardStatementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RematchAsync(id, ct).ConfigureAwait(false))), "record_action", Cards, CardStatementPermissions.Manage);
        Tag(app.MapGet("/api/hrm/card-statement-lines/{id:guid}/candidates", async (Guid id, ICardStatementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CandidatesAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", CardLines, CardStatementPermissions.Manage);
        Tag(app.MapPost("/api/hrm/card-statement-lines/{id:guid}/match", async (Guid id, CardMatchBody body, ICardStatementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MatchAsync(id, body, ct).ConfigureAwait(false))), "record_action", CardLines, CardStatementPermissions.Manage);
        Tag(app.MapPost("/api/hrm/card-statement-lines/{id:guid}/unmatch", async (Guid id, ICardStatementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UnmatchAsync(id, ct).ConfigureAwait(false))), "record_action", CardLines, CardStatementPermissions.Manage);
        Tag(app.MapPost("/api/hrm/card-statement-lines/{id:guid}/ignore", async (Guid id, CardMatchBody body, ICardStatementService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.IgnoreAsync(id, body, ct).ConfigureAwait(false))), "record_action", CardLines, CardStatementPermissions.Manage);

        // S1.75d (FR-HRM-EXP-04): travel requests, their advance and settlement.
        Tag(app.MapPost("/api/hrm/travel-requests", async (TravelRequestInput body, ITravelRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateAsync(body, ct).ConfigureAwait(false))), "create", Trips, TravelPermissions.Create);
        Tag(app.MapPut("/api/hrm/travel-requests/{id:guid}/draft", async (Guid id, TravelRequestInput body, ITravelRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateAsync(id, body, ct).ConfigureAwait(false))), "record_action", Trips, TravelPermissions.Create);
        Tag(app.MapPost("/api/hrm/travel-requests/{id:guid}/submit", async (Guid id, ITravelRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.SubmitAsync(id, ct).ConfigureAwait(false))), "record_action", Trips, TravelPermissions.Create);
        Tag(app.MapPost("/api/hrm/travel-requests/{id:guid}/cancel", async (Guid id, ITravelRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CancelAsync(id, ct).ConfigureAwait(false))), "record_action", Trips, TravelPermissions.Create);
        Tag(app.MapGet("/api/hrm/travel-requests/{id:guid}/details", async (Guid id, ITravelRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.GetAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Trips, TravelPermissions.Read);
        Tag(app.MapPost("/api/hrm/travel-requests/{id:guid}/advance-decision", async (Guid id, TravelAdvanceDecision body, ITravelRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DecideAdvanceAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Trips, TravelPermissions.Decide);
        Tag(app.MapPost("/api/hrm/travel-requests/{id:guid}/advance-entries", async (Guid id, TravelAdvanceInput body, ITravelRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RecordAsync(id, body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Trips, TravelPermissions.Settle);
        // Part G29 (R-3936): what is left of the advance is given up, with a reason and a second person.
        Tag(app.MapPost("/api/hrm/travel-requests/{id:guid}/advance-write-off", async (Guid id, TravelWriteOffInput body, ITravelAdvanceWriteOffs s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.AskAsync(id, body, ct).ConfigureAwait(false))), "record_action", Trips, TravelPermissions.Settle);
        Tag(app.MapPost("/api/hrm/travel-requests/{id:guid}/close", async (Guid id, ITravelRequestService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CloseAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.PayslipView), "record_action", Trips, TravelPermissions.Settle);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(Claims).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Payroll);
}

/// <summary>The row version a submit or cancel was made against (optional: without it the latest is used).</summary>
public sealed record ExpenseRowVersion(long? RowVersion);
