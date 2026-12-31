using System.Linq.Expressions;
using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Application.Workflow;
using Erp.Kernel.Domain.Generated.Ntf;
using Erp.Kernel.Domain.Generated.Wf;
using Erp.Kernel.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Query;

namespace Erp.Kernel.Infrastructure.Generated;

/// <summary>
/// Model conventions of the kernel context that the generated mapping does not express (hand-written part of the generated context). The engine's tables are read through this context by the generated lists,
/// records, histories and exports only: none of them holds a row of a confidential request, nor of a request about the reader that they are not told of (<see cref="ConfidentialRequests"/>). The engine itself reads with SQL and answers by its own rules.
/// </summary>
public sealed partial class KernelDbContext
{
    /// <summary>Who reads through this context; asked by the filter at every query. A context without the host's services (a tool, a test of the model) has no reader.</summary>
    internal Guid ReaderUserId =>
        (this.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetService(typeof(ICurrentActor)) as ICurrentActor)?.UserId ?? Guid.Empty;

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        configurationBuilder.Conventions.Add(_ => new ConfidentialRequestConvention(this));
    }
}

/// <summary>Puts the filter on each of the engine's tables: a request by its document type, a task and a line of the history by their request.</summary>
internal sealed class ConfidentialRequestConvention(KernelDbContext self) : IModelFinalizingConvention
{
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        var instances = Entity(modelBuilder, typeof(WorkflowInstance));
        var instance = Expression.Parameter(typeof(WorkflowInstance), "i");
        var type = Expression.Property(instance, nameof(WorkflowInstance.DocumentType));
        var reader = Expression.Property(Expression.Constant(self), nameof(KernelDbContext.ReaderUserId)); // EF reads it from the context of each query, as for a filter written with "this"
        var open = ConfidentialRequests.Types.Select(t => (Expression)Expression.NotEqual(type, Expression.Constant(t))).Aggregate(Expression.AndAlso);
        var told = Expression.OrElse(
            Expression.OrElse(
                ConfidentialRequests.UntoldTypes.Select(t => (Expression)Expression.NotEqual(type, Expression.Constant(t))).Aggregate(Expression.AndAlso),
                Expression.Equal(Expression.Property(instance, nameof(WorkflowInstance.RequesterUserId)), reader)),
            Expression.Not(Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [typeof(Guid)], Expression.Property(instance, nameof(WorkflowInstance.SubjectUserIds)), reader)));
        instances.SetQueryFilter(Expression.Lambda(Expression.AndAlso(open, told), instance));
        foreach (var table in new[] { typeof(WorkflowTask), typeof(WorkflowHistory) })
        {
            var row = Expression.Parameter(table, "e");
            var same = Expression.Lambda<Func<WorkflowInstance, bool>>(
                Expression.Equal(Expression.Property(instance, nameof(WorkflowInstance.Id)), Expression.Property(row, nameof(WorkflowTask.InstanceId))), instance);
            Entity(modelBuilder, table).SetQueryFilter(Expression.Lambda(
                Expression.Call(typeof(Queryable), nameof(Queryable.Any), [typeof(WorkflowInstance)], new EntityQueryRootExpression((IEntityType)instances), Expression.Quote(same)), row));
        }

        // The queue of messages holds the notices of such requests and of confidential matters (X2, R-3341): the message log answers them in its own words.
        Expression<Func<OutboundMessage, bool>> shown = m => !EF.Functions.JsonContains(m.Payload, ConfidentialMessages.Mark);
        Entity(modelBuilder, typeof(OutboundMessage)).SetQueryFilter(shown);
    }

    private static IConventionEntityType Entity(IConventionModelBuilder model, Type type) =>
        model.Metadata.FindEntityType(type) ?? throw new InvalidOperationException($"{type.Name} is not in the model.");
}
