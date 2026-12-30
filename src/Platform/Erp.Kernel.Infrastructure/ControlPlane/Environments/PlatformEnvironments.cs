using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.Kernel.Infrastructure.ControlPlane.Environments;

/// <summary>
/// The console side of UAT and sandbox copies (slice S1.63b, Build item 6): list, make (in this host's background with its progress, like provisioning), the
/// masking report, retire. Refusals and every start are in the platform audit; the service's own steps are too.
/// </summary>
public sealed class PlatformEnvironments(EnvironmentService service, ControlPlaneOptions readOptions, IClock clock, PlatformOperationRegistry registry, CancellationToken stopping) : IPlatformEnvironments
{
    private const string Kind = "environment";

    public async Task<IReadOnlyList<PlatformEnvironmentRow>> ListAsync(PlatformCaller caller, string? customerCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return [.. (await service.ListAsync(customerCode, cancellationToken).ConfigureAwait(false)).Select(r => new PlatformEnvironmentRow(
            r.Code, r.CustomerCode, r.EnvType, r.Status, r.DatabaseName, r.Hosts, r.SourceTakenAt, r.MaskedAt, r.ProfileVersions, r.ExpiresAt, r.AllowlistCount, r.CreatedAt))];
    }

    public async Task<PlatformOperationResult> StartCreateAsync(PlatformCaller caller, string customerCode, PlatformEnvironmentBody body, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(request);
        var code = customerCode.Trim().ToLowerInvariant();
        var kind = body.Kind?.Trim().ToLowerInvariant() ?? string.Empty;
        var actor = new PlatformActor(caller.UserId, caller.Email, caller.Role);
        var key = EnvironmentCodes.Of(code, kind);
        if (!registry.TryStart(Kind, key, EnvironmentService.Steps, clock.UtcNow, out var run))
        {
            return new PlatformOperationResult(true, State: run.State());
        }

        var environmentRequest = new EnvironmentRequest(code, kind, body.Hosts ?? [], body.AdminEmail ?? string.Empty, body.Allowlist ?? [], body.SandboxDays);
        await using (var c = await PlatformDb.OpenAsync(readOptions, cancellationToken).ConfigureAwait(false))
        {
            await PlatformAudit.WriteAsync(c, null, clock, caller.UserId, "platform.environment.start", null, new { code, environment = kind }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await service.CreateAsync(actor, environmentRequest, new RunProgress(run), stopping).ConfigureAwait(false);
                run.Succeed(clock.UtcNow);
            }
            catch (EnvironmentException ex)
            {
                run.Fail(clock.UtcNow, ex.Code);
            }
            catch (Masking.MaskingRefusedException ex)
            {
                // G31 (A38): which tables and columns stopped the copy; never the word that was found.
                run.Fail(clock.UtcNow, ex.Found ? "errors.platform.environment.masking_found" : "errors.platform.environment.masking_refused", [.. ex.Places.Take(50)]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The platform audit has the step and the kind of failure; the console shows a key, never the database's words.
                run.Fail(clock.UtcNow, "errors.platform.environment.failed");
            }
            catch (OperationCanceledException)
            {
                run.Fail(clock.UtcNow, "errors.platform.environment.cancelled");
            }
        }, CancellationToken.None);
        return new PlatformOperationResult(true, State: run.State());
    }

    public Task<PlatformOperationState?> ProgressAsync(PlatformCaller caller, string customerCode, string kind, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return Task.FromResult(registry.Find(Kind, EnvironmentCodes.Of(customerCode.Trim().ToLowerInvariant(), kind.Trim().ToLowerInvariant()))?.State());
    }

    public async Task<JsonElement?> ReportAsync(PlatformCaller caller, string runtimeCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var (customer, env) = EnvironmentCodes.Split(runtimeCode.Trim().ToLowerInvariant());
        if (env is null)
        {
            return null;
        }

        await using var c = await PlatformDb.OpenAsync(readOptions, cancellationToken).ConfigureAwait(false);
        var json = await PlatformDb.ScalarAsync<string>(c, null, """
            select d.masking_report::text from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id
            where t.code = $1 and d.env_type = $2 and d.masking_report is not null order by d.created_at desc limit 1
            """, cancellationToken, customer, env).ConfigureAwait(false);
        return json is null ? null : JsonDocument.Parse(json).RootElement.Clone();
    }

    public async Task<PlatformOperationResult> RetireAsync(PlatformCaller caller, string runtimeCode, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
        {
            return PlatformOperationResult.Refused(PlatformErrors.ReasonRequired);
        }

        try
        {
            await service.RetireAsync(new PlatformActor(caller.UserId, caller.Email, caller.Role), runtimeCode, reason, cancellationToken).ConfigureAwait(false);
            return new PlatformOperationResult(true);
        }
        catch (EnvironmentException ex) when (ex.Code == EnvironmentErrors.Unknown)
        {
            return PlatformOperationResult.Missing;
        }
        catch (EnvironmentException ex) when (ex.Code == EnvironmentErrors.Busy)
        {
            return PlatformOperationResult.Refused(ex.Code);
        }
    }

    private sealed class RunProgress(PlatformOperationRegistry.Run run) : IProvisioningProgress
    {
        public ValueTask StepCompletedAsync(string stepName, CancellationToken cancellationToken)
        {
            run.StepDone(stepName);
            return ValueTask.CompletedTask;
        }
    }
}
