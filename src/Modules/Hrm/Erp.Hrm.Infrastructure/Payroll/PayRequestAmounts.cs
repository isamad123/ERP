using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>
/// Who reads the amounts of an approval request besides the person who decides it (S1.93, R-2841; GHR-06): the rule of the record's own page, for the very record. A new document type with an amount of pay
/// (class <c>salary</c> in <c>workflow.json</c>) adds its line here (test <c>WorkflowAmountTests</c>).
/// </summary>
internal static class PayRequestAmounts
{
    public static IServiceCollection AddPayRequestAmounts(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowAmountAccess, LoanApplicationAmounts>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowAmountAccess, PayRunAmounts>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowAmountAccess, WriteOffAmounts>());
        // Values without a class of the product's own, which a customer may make pay (R-3252).
        services.AddScoped<IWorkflowAmountAccess>(sp => ActivatorUtilities.CreateInstance<Leave.LeaveDaysAmounts>(sp, Leave.LeaveWorkflowValues.RequestType));
        services.AddScoped<IWorkflowAmountAccess>(sp => ActivatorUtilities.CreateInstance<Leave.LeaveDaysAmounts>(sp, Leave.LeaveWorkflowValues.CancellationType));
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowAmountAccess, RequisitionAmounts>());
        return services;
    }
}

internal sealed class LoanApplicationAmounts(HrmDbContext db, IFieldAccess fields) : IWorkflowAmountAccess
{
    public string DocumentType => LoanEvents.ApplicationDocumentType;

    public async Task<bool> MayReadAsync(Guid documentId, CancellationToken cancellationToken) =>
        await db.Set<Loan>().AsNoTracking().FirstOrDefaultAsync(l => l.Id == documentId, cancellationToken).ConfigureAwait(false) is { } loan
        && (await fields.LevelAsync(LoanAccess.Fields, LoanAccess.Scope, loan, "principal", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false)).Shows();
}

internal sealed class RequisitionAmounts(HrmDbContext db, IFieldAccess fields) : IWorkflowAmountAccess
{
    public string DocumentType => "hrm.requisition";

    public async Task<bool> MayReadAsync(Guid documentId, CancellationToken cancellationToken) =>
        await db.Set<Requisition>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == documentId, cancellationToken).ConfigureAwait(false) is { } request
        && (await fields.LevelAsync(RequisitionAccess.Fields, RequisitionAccess.Scope, request, "headcount", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false)).Shows();
}

internal sealed class PayRunAmounts(HrmDbContext db, IFieldAccess fields) : IWorkflowAmountAccess
{
    public string DocumentType => PayRunEvents.ApprovalDocumentType;

    public async Task<bool> MayReadAsync(Guid documentId, CancellationToken cancellationToken) =>
        await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == documentId, cancellationToken).ConfigureAwait(false) is { } run
        && await TotalsAsync(fields, db, run, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Whether the signed-in person may read the totals of this run, as its page shows them. The totals carry no class (CR-018 ruling B), so a run outside the reader's scope is asked as covered or not.
    /// </summary>
    public static async Task<bool> TotalsAsync(IFieldAccess fields, HrmDbContext db, PayRun run, CancellationToken ct)
    {
        var plan = await fields.PlanAsync(PayRunAccess.Fields, PayRunAccess.Scope, "read", new DbContextScopeSource(db), ct).ConfigureAwait(false);
        return plan.OfCovered(run).Shows("total_net");
    }

    /// <summary>The document of a review without its amounts, for whoever may not read the totals of the run; what was reviewed, by whom and its hash stay.</summary>
    public static JsonNode? WithoutAmounts(JsonNode? document)
    {
        if (document?.DeepClone() is not JsonObject bare)
        {
            return null;
        }

        bare.Remove("totals");
        bare.Remove("alreadyPaid");
        if (bare["comparison"] is JsonObject comparison)
        {
            comparison.Remove("totalNet");
            comparison.Remove("alreadyPaid");
        }

        return bare;
    }

    /// <summary>The stages of a run, for its page: the entry of a review repeats the document.</summary>
    public static JsonElement Stages(PayRun run, bool amounts)
    {
        ArgumentNullException.ThrowIfNull(run);
        var entries = Engine.PayCalculator.Entries(run.StageLog);
        if (!amounts)
        {
            foreach (var entry in entries.Where(e => e["document"] is not null))
            {
                entry["document"] = WithoutAmounts(entry["document"]);
            }
        }

        return JsonSerializer.SerializeToElement(entries);
    }
}

internal sealed class WriteOffAmounts(HrmDbContext db, IFieldAccess fields) : IWorkflowAmountAccess
{
    public string DocumentType => SettlementEvents.WriteOffDocumentType;

    public async Task<bool> MayReadAsync(Guid documentId, CancellationToken cancellationToken) =>
        await (from i in db.Set<FinalSettlementItem>().AsNoTracking()
               join s in db.Set<FinalSettlement>().AsNoTracking() on i.SettlementId equals s.Id
               where i.Id == documentId
               select s).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) is { } settlement
        && (await fields.LevelAsync(FinalSettlementAccess.Fields, FinalSettlementAccess.Scope, settlement, "net_amount", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false)).Shows();
}
