using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Secrets;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Erp.Host.Worker;

/// <summary>
/// The scheduler loop of the worker host (slice S1.11 Build item 2, ruling Q5): one <see cref="JobWorker"/> pass every
/// <c>Jobs:PollMilliseconds</c>. On stop the runs in progress are left to their leases and continue on another worker.
/// </summary>
public sealed partial class JobWorkerService(JobWorker worker, WorkerHost.LoopOptions options, TimeProvider time, ILogger<JobWorkerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Started(logger, worker.Options.WorkerId, worker.Options.Slots, worker.Options.PerTenantSlots);
        using var timer = new PeriodicTimer(options.JobPoll, time);
        try
        {
            do
            {
                try
                {
                    var outcome = await worker.PollOnceAsync((IReadOnlyCollection<string>?)null, stoppingToken).ConfigureAwait(false);
                    foreach (var error in outcome.Errors)
                    {
                        PassFailed(logger, error);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LoopFailed(logger, ex);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        finally
        {
            await worker.KillAsync().ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job worker {WorkerId} started ({Slots} slots, {PerTenant} per customer)")]
    private static partial void Started(ILogger logger, string workerId, int slots, int perTenant);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job scheduler: {Error}")]
    private static partial void PassFailed(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job scheduler pass failed")]
    private static partial void LoopFailed(ILogger logger, Exception ex);
}

/// <summary>The event dispatcher loop of the worker host (slice S1.11 Build item 4, ruling Q7), every <c>Events:PollMilliseconds</c>.</summary>
public sealed class EventDispatcherService(EventDispatcher dispatcher, WorkerHost.LoopOptions options, TimeProvider time, ILogger<EventDispatcherService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.EventPoll, time);
        do
        {
            try
            {
                foreach (var outcome in await dispatcher.DispatchOnceAsync(null, stoppingToken).ConfigureAwait(false))
                {
                    if (outcome.Error is not null)
                    {
                        Failed(logger, outcome.Code, outcome.Error);
                    }
                    else if (outcome.Failed > 0)
                    {
                        Retrying(logger, outcome.Code, outcome.Failed);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LoopFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private static readonly Action<ILogger, string, string, Exception?> FailedMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string, string>(LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(1434043348, nameof(Failed)), "Event dispatch of {Code} failed: {Error}");

    private static void Failed(ILogger logger, string code, string error) => FailedMessage(logger, code, error, null);

    private static readonly Action<ILogger, string, int, Exception?> RetryingMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string, int>(LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(162811527, nameof(Retrying)), "Event dispatch of {Code}: {Count} event(s) will be retried");

    private static void Retrying(ILogger logger, string code, int count) => RetryingMessage(logger, code, count, null);

    private static readonly Action<ILogger, Exception?> LoopFailedMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define(LogLevel.Error, new Microsoft.Extensions.Logging.EventId(2129211910, nameof(LoopFailed)), "Event dispatch pass failed");

    private static void LoopFailed(ILogger logger, Exception ex) => LoopFailedMessage(logger, ex);
}

/// <summary>
/// Review R-578 L2: at start, checks what the worker's control-plane login may do and warns in the log when it is broader than the
/// role <c>cp_worker</c> (superuser, role creation or owner of the control plane), as after an upgrade that has not moved
/// <c>worker.env</c> yet (R-593). It never stops the worker (ruling Q3 of slice R-578): the operator moves the login as
/// docs/runbooks/tenant-operations.md says.
/// </summary>
public sealed class ControlPlaneLoginCheckService(ControlPlaneOptions options, ISecretStore secrets, ILogger<ControlPlaneLoginCheckService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var verdict = await ControlPlaneLoginCheck.InspectAsync(options, cancellationToken).ConfigureAwait(false);
            if (verdict.TooBroad)
            {
                TooBroad(logger, verdict.Login, verdict.Superuser, verdict.CreateRole, verdict.OwnsSchema);
            }
            else
            {
                Narrow(logger, verdict.Login);
            }

            // X2 (R-3340): after an upgrade in a fleet run the hosts' store is cleared by an operator command.
            if (secrets is HostSecretStore hosts && await hosts.HoldsAdministratorAsync(await ControlPlaneLoginCheck.AdministratorReferencesAsync(options, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false))
            {
                StoreMessage(logger, null);
            }
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
        {
            CheckFailed(logger, ex);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static readonly Action<ILogger, string, bool, bool, bool, Exception?> TooBroadMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string, bool, bool, bool>(LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(820048689, nameof(TooBroad)), "The worker's control-plane login {Login} is broader than the role cp_worker (superuser {Superuser}, may create roles {CreateRole}, owns the control plane {OwnsSchema}). Give the worker its own login in role cp_worker: docs/runbooks/tenant-operations.md (R-578, R-593)");

    private static void TooBroad(ILogger logger, string login, bool superuser, bool createRole, bool ownsSchema) => TooBroadMessage(logger, login, superuser, createRole, ownsSchema, null);

    private static readonly Action<ILogger, string, Exception?> NarrowMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string>(LogLevel.Information, new Microsoft.Extensions.Logging.EventId(1492845850, nameof(Narrow)), "The worker's control-plane login {Login} is narrow (no superuser, no role creation, not the owner of the control plane)");

    private static void Narrow(ILogger logger, string login) => NarrowMessage(logger, login, null);

    private static readonly Action<ILogger, Exception?> StoreMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define(LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(1377204518, nameof(StoreMessage)), "The hosts' secret store is not arranged for this release yet: run the operator command `cluster credentials` (docs/runbooks/release-and-install.md, Upgrades)");

    private static readonly Action<ILogger, Exception?> CheckFailedMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define(LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(1104412306, nameof(CheckFailed)), "The check of the worker's control-plane login could not run");

    private static void CheckFailed(ILogger logger, Exception ex) => CheckFailedMessage(logger, ex);
}
