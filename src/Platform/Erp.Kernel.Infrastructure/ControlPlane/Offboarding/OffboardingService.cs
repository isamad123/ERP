using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Environments;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Itg.FileExchange;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Offboarding;

/// <summary>For the tests: called before every step of a deletion with its name (a host that stops in the middle, a database that comes back). Production registers none.</summary>
public sealed record DeletionStepHook(Func<string, CancellationToken, Task> Before);

/// <summary>
/// What the leaving of a customer needs of this host. <paramref name="Api"/> is the console's sign-in login (requests), <paramref name="Customers"/> the login that may change customers;
/// <paramref name="LegalKeepDays"/> the host setting <c>Platform:Offboarding:LegalKeepDays</c>, without a default: while it is not set, nothing can be deleted (R-3373).
/// </summary>
public sealed record OffboardingOptions(ControlPlaneOptions Api, ControlPlaneOptions Customers, ISecretStore Secrets, IClock Clock, Func<IFileStore> Files, string? BackupFolder, byte[]? BackupKey, FileExchangeOptions Exchange,
    int? LegalKeepDays)
{
    public DeletionStepHook? Hook { get; init; }

    public bool OnPremises => Customers.DeploymentMode == DeploymentModes.OnPrem;
}

/// <summary>
/// A customer who leaves (slice G19, R-3372 to R-3379; FR-ADM-PLT-11, FR-KRN-TEN-10). Closing and deletion are held requests of two people; the conditions of a deletion (<see cref="OffboardingRules"/>) are read and
/// judged when it is asked for, when it is approved and when it is started, the last time under the locks a legal hold, a resume and a statement of the copy take too. The approval alone deletes nothing. The deletion
/// runs in this host's background, step by step (<see cref="TenantDestroyer"/>); its row says how far it got, and starting it again goes on from there.
/// </summary>
/// <remarks>The file store and the service of the test copies are asked for only when a deletion starts: a host without a file store still answers every request.</remarks>
public sealed class OffboardingService(OffboardingOptions o, Func<EnvironmentService> copies, IPlatformMailer mailer, PlatformOperationRegistry registry, Action<string> forget, CancellationToken stopping) : IPlatformOffboarding
{
    private const string Kind = "deletion";

    private bool Configured => o.BackupFolder is { Length: > 0 } && o.BackupKey is not null;

    // ------------------------------------------------------------------ reads

    public async Task<PlatformOffboardingView?> GetAsync(PlatformCaller caller, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(o.Api, cancellationToken).ConfigureAwait(false);
        return await OffboardingStore.FindAsync(c, null, code, cancellationToken).ConfigureAwait(false) is { } customer ? await ViewAsync(c, customer, cancellationToken).ConfigureAwait(false) : null;
    }

    private async Task<PlatformOffboardingView> ViewAsync(NpgsqlConnection c, LeavingCustomer t, CancellationToken ct)
    {
        var closing = t.Closing;
        var live = closing is { Status: OffboardingStatuses.Closed or OffboardingStatuses.Deleting };
        var progress = DeletionProgress.Parse(closing?.Progress);
        return new PlatformOffboardingView(t.Code, t.Name, t.Status, t.LegalHold, OffboardingRules.FloorDays, o.LegalKeepDays,
            live && closing!.Repeats is null ? OffboardingRules.FirstDay(closing.ClosedAt, o.LegalKeepDays, closing.AgreedUntil) : null, t.HeldSinceClosing, t.CountedAt, Unmet(t),
            await OffboardingStore.OpenRequestAsync(c, null, t.Id, [PlatformRequestKinds.TenantClose, PlatformRequestKinds.TenantDelete, PlatformRequestKinds.TenantResume], o.Clock.UtcNow, ct).ConfigureAwait(false),
            registry.Find(Kind, t.Code)?.State().Status == "running", OffboardingSteps.All,
            closing is null ? null : new PlatformClosing(closing.Id, closing.Status, closing.ClosedAt, closing.Reason, closing.ContactName, closing.ContactEmail, closing.AgreedUntil, closing.NoticeSentAt,
                closing.CopyState is null ? null : new PlatformCopyStatement(closing.CopyState, closing.CopyVia!, closing.CopyBy!, closing.CopyStatement, closing.CopyAt!.Value, closing.CopyManifest),
                closing.OutsideUntil, closing.OutsideNote, closing.OutsideConfirmedAt, closing.OutsideConfirmedBy, closing.StartedAt, closing.StartedBy, progress.Steps, progress.Found, closing.ErrorCode, progress.Places,
                closing.DeletedAt, closing.CancelledAt, closing.CertificateNo, closing.Repeats));
    }

    private IReadOnlyList<string> Unmet(LeavingCustomer t) => OffboardingRules.Unmet(t.Facts(o.OnPremises, o.LegalKeepDays), o.Clock.UtcNow) is var unmet && Configured ? unmet : [.. unmet, OffboardingErrors.NotConfigured];

    public async Task<PlatformCertificate?> CertificateAsync(PlatformCaller caller, string code, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(o.Api, cancellationToken).ConfigureAwait(false);
        if (await OffboardingStore.FindAsync(c, null, code, cancellationToken).ConfigureAwait(false) is not { Closing: { Certificate: { } text, CertificateNo: { } number, Signature: { } signature, KeyId: { } keyId } } customer)
        {
            return null;
        }

        await AuditAsync(c, null, caller.UserId, "platform.offboarding.certificate", customer.Id, new { code = customer.Code, number }, PlatformAudit.Success, request, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(text);
        return new PlatformCertificate(number, document.RootElement.Clone(), signature, keyId, DeletionCertificate.PublicKey(await DeletionCertificate.KeyAsync(o.Secrets, o.Clock.UtcNow, cancellationToken).ConfigureAwait(false)),
            DeletionCertificate.SignedText((JsonObject)JsonNode.Parse(text)!), DeletionCertificate.Algorithm);
    }

    // ------------------------------------------------------------------ closing

    public async Task<PlatformOffboardingResult> AskCloseAsync(PlatformCaller caller, string code, PlatformCloseBody body, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(body);
        var certificate = string.IsNullOrWhiteSpace(body.EarlierCertificate) ? null : await DeletionCertificate.ReadAsync(o.Secrets, body.EarlierCertificate, cancellationToken).ConfigureAwait(false);
        return await AskAsync(caller, code, PlatformRequestKinds.TenantClose, body.Reason, request, t =>
        {
            var today = DateOnly.FromDateTime(o.Clock.UtcNow.UtcDateTime);
            var error = o.OnPremises ? OffboardingErrors.AtTheCustomers
                : t.DatabaseId is null ? OffboardingErrors.NoDatabase
                : t.Status is not ("active" or "suspended") ? PlatformErrors.TenantState
                : body.ContactName is not { } name || name.Trim().Length is 0 or > 200 || !PlatformEmails.IsValid(body.ContactEmail?.Trim().ToLowerInvariant()) ? OffboardingErrors.Contact
                : body.AgreedUntil is { } day && (day < today || day > today.AddYears(10)) ? OffboardingErrors.AgreedDay
                : !string.IsNullOrWhiteSpace(body.EarlierCertificate) && !Belongs(certificate, t) ? OffboardingErrors.CertificateInvalid
                : null;
            return (error is null ? [] : [error], new
            {
                tenant = t.Code, contact_name = body.ContactName?.Trim(), contact_email = body.ContactEmail?.Trim().ToLowerInvariant(), agreed_until = body.AgreedUntil?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                repeats = (string?)certificate?["number"],
            });
        }, cancellationToken).ConfigureAwait(false);
    }

    private static bool Belongs(JsonObject? certificate, LeavingCustomer t) =>
        certificate?["customer"] is JsonObject c && (string?)c["code"] == t.Code && Guid.TryParse((string?)c["id"], out var id) && id == t.Id && certificate["number"] is not null;

    /// <summary>The approved closing: the customer is locked and the waiting time begins. The contact is told by e-mail; without a relay the console says that they were not.</summary>
    internal async Task<(string? Error, object Result)> ApplyCloseAsync(PlatformActor approver, PlatformRequestRow row, CancellationToken ct)
    {
        var p = row.Payload;
        string? Text(string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var id = Guid.CreateVersion7(o.Clock.UtcNow);
        var now = o.Clock.UtcNow;
        LeavingCustomer customer;
        await using (var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false))
        await using (var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            if (await OffboardingStore.FindAsync(c, tx, row.TenantCode, ct).ConfigureAwait(false) is not { } found)
            {
                return (PlatformErrors.TenantUnknown, new { });
            }

            var changed = await PlatformDb.ExecuteAsync(c, tx, """
                update cp.tenants set status = 'offboarding', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and status in ('active', 'suspended')
                """, ct, found.Id, now, approver.Id).ConfigureAwait(false);
            if (changed != 1 || o.OnPremises || found.DatabaseId is null)
            {
                return (PlatformErrors.TenantState, new { });
            }

            await PlatformDb.ExecuteAsync(c, tx, """
                insert into cp.tenant_offboardings (id, tenant_id, close_request_id, status, closed_at, reason, contact_name, contact_email, agreed_until, repeats_certificate_no, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, 'closed', $4, $5, $6, $7, $8, $9, $4, $10, $4, $10)
                """, ct, id, found.Id, row.Id, now, row.Reason, Text("contact_name"), Text("contact_email"), Text("agreed_until") is { } day ? DateOnly.ParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null,
                Text("repeats"), approver.Id).ConfigureAwait(false);
            await PlatformAudit.WriteAsync(c, tx, o.Clock, approver, "tenant.close", found.Id, new { code = found.Code, reason = row.Reason, request = row.Id, asked_by = row.RequestedByEmail, legal_hold = found.LegalHold }, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            customer = found;
        }

        forget(customer.Code);
        var sent = Text("repeats") is null && await mailer.SendClosingNoticeAsync(Text("contact_email")!, Text("contact_name")!, customer.Name, OffboardingRules.FirstDay(now, o.LegalKeepDays ?? OffboardingRules.FloorDays,
            Text("agreed_until") is { } agreed ? DateOnly.ParseExact(agreed, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null)!.Value, ct).ConfigureAwait(false);
        if (sent)
        {
            await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
            await PlatformDb.ExecuteAsync(c, null, "update cp.tenant_offboardings set notice_sent_at = $2 where id = $1", ct, id, o.Clock.UtcNow).ConfigureAwait(false);
        }

        return (null, new { tenant = customer.Code, notice_sent = sent });
    }

    /// <summary>The customer stays (an approved resume of a closed customer): everything is as before the closing, and a waiting deletion ends. Never once the deletion began.</summary>
    internal async Task<string?> CancelAsync(PlatformActor approver, PlatformRequestRow row, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        var found = await OffboardingStore.FindAsync(c, tx, row.TenantCode, ct).ConfigureAwait(false);
        if (found is null)
        {
            return PlatformErrors.TenantUnknown;
        }

        await OffboardingStore.LockAsync(c, tx, found.Id, ct).ConfigureAwait(false);
        var now = o.Clock.UtcNow;
        if (await PlatformDb.ExecuteAsync(c, tx, """
                update cp.tenant_offboardings set status = 'cancelled', cancelled_at = $2, updated_at = $2, updated_by = $3, row_version = row_version + 1 where tenant_id = $1 and status = 'closed'
                """, ct, found.Id, now, approver.Id).ConfigureAwait(false) != 1)
        {
            return OffboardingErrors.Begun;
        }

        await PlatformDb.ExecuteAsync(c, tx, "update cp.tenants set status = 'active', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and status = 'offboarding'", ct, found.Id, now, approver.Id).ConfigureAwait(false);
        await OffboardingStore.VoidDeletionApartAsync(o.Api, found.Id, "resumed", approver.Id, now, ct).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(c, tx, o.Clock, approver, "tenant.close_cancelled", found.Id, new { code = found.Code, reason = row.Reason, request = row.Id, asked_by = row.RequestedByEmail }, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        forget(found.Code);
        return null;
    }

    public async Task<PlatformOffboardingResult> RecordCopyAsync(PlatformCaller caller, string code, PlatformCopyBody body, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(body);
        var words = body.Statement?.Trim();
        await using var c = await PlatformDb.OpenAsync(o.Customers, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await OffboardingStore.FindAsync(c, tx, code, cancellationToken).ConfigureAwait(false) is not { } t)
        {
            return PlatformOffboardingResult.Missing;
        }

        // The vendor's record needs words: who at the customer said it, when and how. The person who approves the deletion reads them.
        string? error = body.State is not (CopyStatements.Received or CopyStatements.Declined) || words is not { Length: >= 20 and <= 1000 } ? OffboardingErrors.StatementInvalid : null;
        if (error is null)
        {
            await OffboardingStore.LockAsync(c, tx, t.Id, cancellationToken).ConfigureAwait(false);
            var now = o.Clock.UtcNow;
            var by = await PlatformDb.ScalarAsync<string>(c, tx, "select display_name from cp.platform_users where id = $1", cancellationToken, caller.UserId).ConfigureAwait(false) ?? caller.Email;
            if (await PlatformDb.ExecuteAsync(c, tx, """
                    update cp.tenant_offboardings set copy_state = $2, copy_stated_via = 'vendor', copy_stated_by = $3, copy_statement = $4, copy_stated_at = $5, copy_export_id = null, copy_manifest_sha256 = null,
                        updated_at = $5, updated_by = $6, row_version = row_version + 1
                    where tenant_id = $1 and status = 'closed'
                    """, cancellationToken, t.Id, body.State, by, words, now, caller.UserId).ConfigureAwait(false) != 1)
            {
                error = t.Closing?.Status is OffboardingStatuses.Deleting or OffboardingStatuses.Deleted ? OffboardingErrors.Begun : OffboardingErrors.NotClosed;
            }
            else
            {
                await OffboardingStore.VoidDeletionApartAsync(o.Api, t.Id, "copy_statement", caller.UserId, now, cancellationToken).ConfigureAwait(false);
                await AuditAsync(c, tx, caller.UserId, "platform.offboarding.copy", t.Id, new { code = t.Code, state = body.State, statement = words }, PlatformAudit.Success, request, cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return await DoneAsync(caller, t.Code, cancellationToken).ConfigureAwait(false);
            }
        }

        await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
        await AuditAsync(c, null, caller.UserId, "platform.offboarding.copy", t.Id, new { code = t.Code, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
        return PlatformOffboardingResult.Refused(error);
    }

    // ------------------------------------------------------------------ deletion: asked, approved, started

    public Task<PlatformOffboardingResult> AskDeleteAsync(PlatformCaller caller, string code, PlatformDeleteBody body, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(body);
        return AskAsync(caller, code, PlatformRequestKinds.TenantDelete, body.Reason, request, t =>
        {
            var errors = new List<string>(Unmet(t));
            var repeats = t.Closing?.Repeats is not null;
            if (errors.Count == 0)
            {
                if (!repeats && (!body.HoldsSettled || body.FilesHeld != t.HeldSinceClosing))
                {
                    errors.Add(OffboardingErrors.HoldsNotSettled); // the asker saw another number than there is, or did not settle it
                }

                var today = DateOnly.FromDateTime(o.Clock.UtcNow.UtcDateTime);
                if (body.OutsideCopiesNote?.Trim() is not { Length: >= 5 and <= 500 } || body.NoOutsideCopies == body.OutsideCopiesUntil.HasValue || body.OutsideCopiesUntil < today || body.OutsideCopiesUntil > today.AddYears(20))
                {
                    errors.Add(OffboardingErrors.OutsideCopies);
                }
            }

            return (errors, new
            {
                tenant = t.Code, files_held = t.HeldSinceClosing ?? 0, holds_settled = body.HoldsSettled || repeats, outside_until = body.OutsideCopiesUntil?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                outside_note = body.OutsideCopiesNote?.Trim(), copy_state = t.Closing?.CopyState, copy_via = t.Closing?.CopyVia, copy_by = t.Closing?.CopyBy, copy_statement = t.Closing?.CopyStatement, copy_at = t.Closing?.CopyAt,
                closed_at = t.Closing?.ClosedAt, legal_keep_days = o.LegalKeepDays, repeats = t.Closing?.Repeats,
            });
        }, cancellationToken);
    }

    /// <summary>Asked before a deletion is approved: every condition once more, and that nothing changed since it was asked for.</summary>
    internal async Task<string?> CheckApprovalAsync(PlatformRequestRow row, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Api, ct).ConfigureAwait(false);
        return await OffboardingStore.FindAsync(c, null, row.TenantCode, ct).ConfigureAwait(false) is { } t ? Unmet(t) is [var first, ..] ? first : Changed(row, t) : PlatformErrors.TenantUnknown;
    }

    /// <summary>What the request was asked and approved on is still so: the same closing, the same statement about the copy, and no more files on hold.</summary>
    private static string? Changed(PlatformRequestRow row, LeavingCustomer t)
    {
        DateTimeOffset? At(string name) => row.Payload.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetDateTimeOffset() : null;
        return At("closed_at") != t.Closing?.ClosedAt || At("copy_at") != t.Closing?.CopyAt ? OffboardingErrors.StatementChanged
            : t.Closing?.Repeats is null && t.HeldSinceClosing > Held(row) ? OffboardingErrors.MoreHolds : null;
    }

    private static int Held(PlatformRequestRow row) => row.Payload.TryGetProperty("files_held", out var v) && v.TryGetInt32(out var n) ? n : 0;

    public async Task<PlatformOffboardingResult> StartDeletionAsync(PlatformCaller caller, string code, PlatformStartDeletionBody body, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(body);
        await using var c = await PlatformDb.OpenAsync(o.Api, cancellationToken).ConfigureAwait(false);
        if (await OffboardingStore.FindAsync(c, null, code, cancellationToken).ConfigureAwait(false) is not { } t)
        {
            return PlatformOffboardingResult.Missing;
        }

        var goesOn = t.Closing?.Status == OffboardingStatuses.Deleting;
        var approved = await OffboardingStore.OpenRequestAsync(c, null, t.Id, [PlatformRequestKinds.TenantDelete], o.Clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var error = !string.Equals(body.Code?.Trim(), t.Code, StringComparison.Ordinal) ? OffboardingErrors.TypeTheCode
            : !Configured ? OffboardingErrors.NotConfigured
            : goesOn ? t.LegalHold ? OffboardingErrors.LegalHold : null
            : Unmet(t) is [var first, ..] ? first
            : approved is not { Status: PlatformRequestStatuses.Approved } ? OffboardingErrors.NoApproval
            : Changed(approved, t);
        if (error is not null)
        {
            await AuditAsync(c, null, caller.UserId, "platform.offboarding.start", t.Id, new { code = t.Code, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return PlatformOffboardingResult.Refused(error);
        }

        IFileStore store;
        EnvironmentService environments;
        try
        {
            (store, environments) = (o.Files(), copies()); // of this request: the background work has no services of its own
        }
        catch (InvalidOperationException)
        {
            return PlatformOffboardingResult.Refused(OffboardingErrors.NotConfigured);
        }

        // One process at a time: a second host would destroy what the first one is looking at. The claim is a session lock, so a host that stops lets go of it.
        var claim = await OffboardingClaim.TryAsync(o.Customers, t.Code, cancellationToken).ConfigureAwait(false);
        if (claim is null || !registry.TryStart(Kind, t.Code, OffboardingSteps.All, o.Clock.UtcNow, out var run))
        {
            if (claim is not null)
            {
                await claim.DisposeAsync().ConfigureAwait(false);
            }

            return PlatformOffboardingResult.Refused(OffboardingErrors.Busy);
        }

        await AuditAsync(c, null, caller.UserId, "platform.offboarding.start", t.Id, new { code = t.Code, goes_on = goesOn, request = approved?.Id }, PlatformAudit.Success, request, cancellationToken).ConfigureAwait(false);
        var actor = new PlatformActor(caller.UserId, caller.Email, caller.Role);
        _ = Task.Run(() => RunAsync(actor, t.Code, claim, run, store, environments), CancellationToken.None);
        return await DoneAsync(caller, t.Code, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunAsync(PlatformActor actor, string code, OffboardingClaim claim, PlatformOperationRegistry.Run run, IFileStore store, EnvironmentService environments)
    {
        await using (claim.ConfigureAwait(false))
        {
            var (stop, places) = (string.Empty, (IReadOnlyList<string>)[]);
            try
            {
                await DeleteAsync(actor, code, claim, run, store, environments, stopping).ConfigureAwait(false);
                run.Succeed(o.Clock.UtcNow);
                return;
            }
            catch (DeletionStoppedException e)
            {
                (stop, places) = (e.Code, e.Places);
            }
            catch (OperationCanceledException)
            {
                stop = OffboardingStops.Interrupted;
            }
            catch (EnvironmentException)
            {
                (stop, places) = (OffboardingStops.Failed, ["environment"]);
            }
            catch (Exception e)
            {
                (stop, places) = (OffboardingStops.Failed, [Migration.MigrationFailure.Describe(e).Item1]); // the kind of error only: its words may name a value
            }

            try
            {
                await StopAsync(actor, code, stop, places).ConfigureAwait(false);
            }
            finally
            {
                run.Fail(o.Clock.UtcNow, stop, places);
            }
        }
    }

    /// <summary>The deletion itself. Every step finds out what is there, so the same call begins it and goes on with it.</summary>
    private async Task DeleteAsync(PlatformActor actor, string code, OffboardingClaim claim, PlatformOperationRegistry.Run run, IFileStore store, EnvironmentService environments, CancellationToken ct)
    {
        LeavingCustomer t;
        await using (var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false))
        {
            t = await OffboardingStore.FindAsync(c, null, code, ct).ConfigureAwait(false) ?? throw new DeletionStoppedException(OffboardingStops.ConditionsChanged);
        }

        var destroyer = new TenantDestroyer(o.Customers, o.Secrets, o.Clock, store, environments, o.BackupFolder!, o.BackupKey!, o.Exchange, t.Code);
        await StepHookAsync(OffboardingSteps.Look, ct).ConfigureAwait(false);
        var remains = await destroyer.LookAsync(t.Id, ct).ConfigureAwait(false);
        if (t.Closing?.Status == OffboardingStatuses.Closed)
        {
            var held = t.Closing.Repeats is null ? await destroyer.HeldAsync(t.Id, ct).ConfigureAwait(false) : 0;
            await BeginAsync(actor, t, remains, held, ct).ConfigureAwait(false);
        }
        else if (t.Closing?.Status != OffboardingStatuses.Deleting)
        {
            throw new DeletionStoppedException(OffboardingStops.ConditionsChanged);
        }

        run.StepDone(OffboardingSteps.Look);
        forget(t.Code);
        foreach (var step in OffboardingSteps.All.Skip(1).SkipLast(1))
        {
            await claim.CheckAsync(ct).ConfigureAwait(false);
            var progress = await ProgressAsync(t.Id, ct).ConfigureAwait(false); // refuses while the customer is on legal hold
            if (!progress.Done(step))
            {
                await StepHookAsync(step, ct).ConfigureAwait(false);
                await destroyer.StepAsync(step, t.Id, actor, ct).ConfigureAwait(false);
                await SaveStepAsync(actor, t, progress with { Steps = [.. progress.Steps, new PlatformDeletionStep(step, o.Clock.UtcNow)] }, step, ct).ConfigureAwait(false);
            }

            run.StepDone(step);
        }

        await StepHookAsync(OffboardingSteps.Check, ct).ConfigureAwait(false);
        forget(t.Code);
        var left = (await destroyer.LookAsync(t.Id, ct).ConfigureAwait(false)).Counts.Where(k => k.Value > 0).Select(k => k.Key).ToList();
        if (left.Count > 0)
        {
            // Something came back while the steps ran (a backup or a job of another host): the steps are done again at the next start.
            await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
            await PlatformDb.ExecuteAsync(c, null, "update cp.tenant_offboardings set progress = $2 where tenant_id = $1 and status = 'deleting'", ct, t.Id,
                ((await ProgressAsync(t.Id, ct).ConfigureAwait(false)) with { Steps = [] }).ToJson()).ConfigureAwait(false);
            throw new DeletionStoppedException(OffboardingStops.LeftOver, [.. left]);
        }

        await FinishAsync(actor, t, remains.SkippedServers, ct).ConfigureAwait(false);
        run.StepDone(OffboardingSteps.Check);
    }

    private Task StepHookAsync(string step, CancellationToken ct) => o.Hook?.Before(step, ct) ?? Task.CompletedTask;

    /// <summary>The point of no return, under the locks: every condition is judged once more on what the rows say now; then the request is used up and the closing becomes a deletion.</summary>
    private async Task BeginAsync(PlatformActor actor, LeavingCustomer seen, Remains remains, int held, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        await OffboardingStore.LockAsync(c, tx, seen.Id, ct).ConfigureAwait(false);
        var t = (await OffboardingStore.FindAsync(c, tx, seen.Code, ct).ConfigureAwait(false))!;
        var now = o.Clock.UtcNow;
        PlatformRequestRow? request;
        await using (var requests = await PlatformDb.OpenAsync(o.Api, ct).ConfigureAwait(false))
        {
            request = await OffboardingStore.OpenRequestAsync(requests, null, t.Id, [PlatformRequestKinds.TenantDelete], now, ct).ConfigureAwait(false);
        }

        if (request is not { Status: PlatformRequestStatuses.Approved } || Unmet(t).Count > 0 || Changed(request, t) is not null)
        {
            throw new DeletionStoppedException(t.LegalHold ? OffboardingStops.LegalHold : OffboardingStops.ConditionsChanged);
        }

        if (held > Held(request))
        {
            throw new DeletionStoppedException(OffboardingStops.MoreHolds, held.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var p = request.Payload;
        var until = p.TryGetProperty("outside_until", out var u) && u.ValueKind == JsonValueKind.String ? DateOnly.ParseExact(u.GetString()!, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : (DateOnly?)null;
        await PlatformDb.ExecuteAsync(c, tx, """
            update cp.tenant_offboardings set status = 'deleting', delete_request_id = $2, legal_keep_days = $3, outside_copies_until = $4, outside_copies_note = $5, deletion_started_at = $6, deletion_started_by = $7,
                progress = $8, error_code = null, updated_at = $6, updated_by = $7, row_version = row_version + 1
            where tenant_id = $1 and status = 'closed'
            """, ct, t.Id, request.Id, o.LegalKeepDays, until, p.GetProperty("outside_note").GetString(), now, actor.Id, new DeletionProgress(remains.Counts, [], []).ToJson()).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(c, tx, o.Clock, actor, "tenant.delete_begin", t.Id, new { code = t.Code, request = request.Id, found = remains.Counts, files_held = held }, ct).ConfigureAwait(false);
        // Last before the commit, on the login that owns the requests: no deletion without an approval that is used up by it. If the commit fails after this, the deletion is asked for again.
        if (!await PlatformRequestStore.EndApprovedAsync(o.Api, request.Id, PlatformRequestStatuses.Applied, actor.Id, now, new { tenant = t.Code, found = remains.Counts }, ct).ConfigureAwait(false))
        {
            throw new DeletionStoppedException(OffboardingStops.ConditionsChanged);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>How far the deletion is; a legal hold set after it began stops it before the next step.</summary>
    private async Task<DeletionProgress> ProgressAsync(Guid tenantId, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        var (hold, progress) = (await PlatformDb.ReadAsync(c, null, "select t.legal_hold, f.progress::text from cp.tenants t join cp.tenant_offboardings f on f.tenant_id = t.id and f.status = 'deleting' where t.id = $1",
            r => (r.GetBoolean(0), r.IsDBNull(1) ? null : r.GetString(1)), ct, tenantId).ConfigureAwait(false)).Single();
        return hold ? throw new DeletionStoppedException(OffboardingStops.LegalHold) : DeletionProgress.Parse(progress) with { Places = [] };
    }

    private async Task SaveStepAsync(PlatformActor actor, LeavingCustomer t, DeletionProgress progress, string step, CancellationToken ct)
    {
        await using var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false);
        await PlatformDb.ExecuteAsync(c, null, "update cp.tenant_offboardings set progress = $2, error_code = null, updated_at = $3, updated_by = $4, row_version = row_version + 1 where tenant_id = $1 and status = 'deleting'", ct,
            t.Id, progress.ToJson(), o.Clock.UtcNow, actor.Id).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(c, null, o.Clock, actor, "tenant.delete_step." + step, t.Id, new { code = t.Code }, ct).ConfigureAwait(false);
    }

    private async Task StopAsync(PlatformActor actor, string code, string stop, IReadOnlyList<string> places)
    {
        await using var c = await PlatformDb.OpenAsync(o.Customers, CancellationToken.None).ConfigureAwait(false);
        if (await OffboardingStore.FindAsync(c, null, code, CancellationToken.None).ConfigureAwait(false) is not { Closing: { Status: OffboardingStatuses.Closed or OffboardingStatuses.Deleting } closing } t)
        {
            return;
        }

        await PlatformDb.ExecuteAsync(c, null, "update cp.tenant_offboardings set error_code = $2, progress = $3, updated_at = $4, updated_by = $5, row_version = row_version + 1 where id = $1 and status in ('closed', 'deleting')",
            CancellationToken.None, closing.Id, stop, (DeletionProgress.Parse(closing.Progress) with { Places = [.. places.Take(20)] }).ToJson(), o.Clock.UtcNow, actor.Id).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(c, null, o.Clock, actor.Id, "tenant.delete_stopped", t.Id, new { code, stop, places, begun = closing.Status == OffboardingStatuses.Deleting }, PlatformAudit.Failed, null, null, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task FinishAsync(PlatformActor actor, LeavingCustomer seen, IReadOnlyList<string> notSeen, CancellationToken ct)
    {
        var now = o.Clock.UtcNow;
        var key = await DeletionCertificate.KeyAsync(o.Secrets, now, ct).ConfigureAwait(false);
        JsonObject certificate;
        ClosingRow closing;
        await using (var c = await PlatformDb.OpenAsync(o.Customers, ct).ConfigureAwait(false))
        await using (var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            await OffboardingStore.LockAsync(c, tx, seen.Id, ct).ConfigureAwait(false);
            var t = (await OffboardingStore.FindAsync(c, tx, seen.Code, ct).ConfigureAwait(false))!;
            closing = t.Closing is { Status: OffboardingStatuses.Deleting } open ? open : throw new DeletionStoppedException(OffboardingStops.ConditionsChanged);
            await using var requests = await PlatformDb.OpenAsync(o.Api, ct).ConfigureAwait(false);
            async Task<(string Asked, string Decided)> PeopleAsync(Guid request) => (await PlatformDb.ReadAsync(requests, null, """
                select a.display_name, d.display_name from cp.platform_requests r join cp.platform_users a on a.id = r.requested_by join cp.platform_users d on d.id = r.decided_by where r.id = $1
                """, r => (r.GetString(0), r.GetString(1)), ct, request).ConfigureAwait(false)).Single();
            var closed = await PeopleAsync(closing.CloseRequestId).ConfigureAwait(false);
            var deleted = await PeopleAsync(closing.DeleteRequestId!.Value).ConfigureAwait(false);
            static string At(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
            static string? Day(DateOnly? day) => day?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var number = DeletionCertificate.Number(now, closing.Id);
            certificate = new JsonObject
            {
                ["format"] = DeletionCertificate.Format, ["number"] = number, ["issued_at"] = At(now),
                ["customer"] = new JsonObject { ["id"] = t.Id.ToString(), ["code"] = t.Code, ["name"] = t.Name, ["country"] = t.Country },
                ["closed"] = new JsonObject { ["at"] = At(closing.ClosedAt), ["asked_by"] = closed.Asked, ["approved_by"] = closed.Decided },
                ["copy"] = closing.CopyState is null ? null
                    : new JsonObject { ["state"] = closing.CopyState, ["via"] = closing.CopyVia, ["by"] = closing.CopyBy, ["at"] = At(closing.CopyAt!.Value), ["manifest_sha256"] = closing.CopyManifest },
                ["deleted"] = new JsonObject { ["asked_by"] = deleted.Asked, ["approved_by"] = deleted.Decided, ["started_by"] = closing.StartedBy, ["started_at"] = At(closing.StartedAt!.Value), ["finished_at"] = At(now), ["legal_keep_days"] = closing.KeepDays },
                ["destroyed"] = new JsonObject(DeletionProgress.Parse(closing.Progress).Found.Select(f => new KeyValuePair<string, JsonNode?>(f.Key, f.Value))),
                ["kept"] = new JsonArray([.. OffboardingKept.All.Select(k => (JsonNode)k)]),
                ["outside_copies"] = new JsonObject { ["until"] = Day(closing.OutsideUntil), ["note"] = closing.OutsideNote },
                ["servers_not_seen"] = new JsonArray([.. notSeen.Select(s => (JsonNode)s)]),
                ["repeats"] = closing.Repeats,
            };
            await PlatformDb.ExecuteAsync(c, tx, """
                update cp.tenant_offboardings set status = 'deleted', deleted_at = $2, error_code = null, certificate_no = $3, certificate = $4, certificate_signature = $5, certificate_key_id = $6, progress = $7,
                    updated_at = $2, updated_by = $8, row_version = row_version + 1
                where id = $1
                """, ct, closing.Id, now, number, new PlatformDb.Json(certificate.ToJsonString()), DeletionCertificate.Sign(key, certificate), key.KeyId,
                (DeletionProgress.Parse(closing.Progress) is var p ? p with { Steps = [.. p.Steps, new PlatformDeletionStep(OffboardingSteps.Check, now)], Places = [] } : DeletionProgress.None).ToJson(), actor.Id).ConfigureAwait(false);
            await PlatformDb.ExecuteAsync(c, tx, "update cp.tenants set status = 'deleted', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1", ct, t.Id, now, actor.Id).ConfigureAwait(false);
            await PlatformAudit.WriteAsync(c, tx, o.Clock, actor, "tenant.deleted", t.Id, new { code = t.Code, certificate = number }, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        forget(seen.Code);
        var file = CertificateFile(certificate, DeletionCertificate.Sign(key, certificate), key.KeyId, DeletionCertificate.PublicKey(key));
        await mailer.SendDeletionCertificateAsync(closing.ContactEmail, closing.ContactName, seen.Name, (string)certificate["number"]!, now, closing.OutsideUntil, file, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The file a person keeps: what was signed, the signature and the public key, readable by anybody.</summary>
    internal static string CertificateFile(JsonObject certificate, string signature, string keyId, string publicKey) =>
        new JsonObject { ["certificate"] = certificate.DeepClone(), ["signature"] = signature, ["key_id"] = keyId, ["public_key"] = publicKey, ["signed"] = DeletionCertificate.SignedText(certificate), ["algorithm"] = DeletionCertificate.Algorithm }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    public async Task<PlatformOffboardingResult> ConfirmOutsideAsync(PlatformCaller caller, string code, PlatformNoteBody body, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(body);
        await using var c = await PlatformDb.OpenAsync(o.Customers, cancellationToken).ConfigureAwait(false);
        if (await OffboardingStore.FindAsync(c, null, code, cancellationToken).ConfigureAwait(false) is not { } t)
        {
            return PlatformOffboardingResult.Missing;
        }

        var today = DateOnly.FromDateTime(o.Clock.UtcNow.UtcDateTime);
        var error = t.Closing is not { Status: OffboardingStatuses.Deleted, OutsideUntil: { } until } closing || until >= today || closing.OutsideConfirmedAt is not null ? OffboardingErrors.OutsideNotYet
            : body.Note?.Trim() is not { Length: >= 5 and <= 500 } ? PlatformErrors.ReasonRequired : null;
        if (error is null)
        {
            await PlatformDb.ExecuteAsync(c, null, """
                update cp.tenant_offboardings set outside_confirmed_at = $2, outside_confirmed_by = $3, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and outside_confirmed_at is null
                """, cancellationToken, t.Closing!.Id, o.Clock.UtcNow, caller.UserId).ConfigureAwait(false);
        }

        await AuditAsync(c, null, caller.UserId, "platform.offboarding.outside_confirmed", t.Id, new { code = t.Code, note = body.Note?.Trim(), error }, error is null ? PlatformAudit.Success : PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
        return error is null ? await DoneAsync(caller, t.Code, cancellationToken).ConfigureAwait(false) : PlatformOffboardingResult.Refused(error);
    }

    // ------------------------------------------------------------------ shared

    /// <summary>One request at a time about a customer's leaving; asked with the console's sign-in login under the same lock as suspend and resume.</summary>
    private async Task<PlatformOffboardingResult> AskAsync(PlatformCaller caller, string code, string kind, string? reason, PlatformRequestInfo request, Func<LeavingCustomer, (IReadOnlyList<string> Errors, object Payload)> judge, CancellationToken ct)
    {
        var action = "platform.request.ask." + kind;
        await using var c = await PlatformDb.OpenAsync(o.Api, ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await OffboardingStore.FindAsync(c, tx, code, ct).ConfigureAwait(false) is not { } first)
        {
            return PlatformOffboardingResult.Missing;
        }

        await PlatformRequestStore.LockCustomerAsync(c, tx, first.Id, ct).ConfigureAwait(false);
        var t = (await OffboardingStore.FindAsync(c, tx, code, ct).ConfigureAwait(false))!; // the state after the wait
        var now = o.Clock.UtcNow;
        var (errors, payload) = judge(t);
        if (errors.Count == 0 && (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 500))
        {
            errors = [PlatformErrors.ReasonRequired];
        }

        if (errors.Count == 0 && await OffboardingStore.OpenRequestAsync(c, tx, t.Id, [kind, PlatformRequestKinds.TenantResume, PlatformRequestKinds.TenantMove], now, ct).ConfigureAwait(false) is not null)
        {
            errors = [PlatformRequestErrors.AlreadyOpen];
        }

        if (errors.Count > 0)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            await AuditAsync(c, null, caller.UserId, action, t.Id, new { tenant = t.Code, errors }, PlatformAudit.Refused, request, ct).ConfigureAwait(false);
            return PlatformOffboardingResult.Refused(errors);
        }

        var id = await PlatformRequestStore.InsertAsync(c, tx, now, caller.UserId, kind, t.Id, null, reason!.Trim(), payload, ct).ConfigureAwait(false);
        await AuditAsync(c, tx, caller.UserId, action, t.Id, new { request = id, reason = reason.Trim() }, PlatformAudit.Success, request, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return await DoneAsync(caller, t.Code, ct).ConfigureAwait(false);
    }

    private async Task<PlatformOffboardingResult> DoneAsync(PlatformCaller caller, string code, CancellationToken ct) => new(true, [], await GetAsync(caller, code, ct).ConfigureAwait(false));

    private Task AuditAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid user, string action, Guid? tenantId, object details, string outcome, PlatformRequestInfo request, CancellationToken ct) =>
        PlatformAudit.WriteAsync(c, tx, o.Clock, user, action, tenantId, details, outcome, request.IpAddress, request.CorrelationId, ct);
}

/// <summary>Holds one customer's deletion for one process: a session advisory lock of the control plane on a connection of its own (as <see cref="Environments.EnvironmentClaim"/>).</summary>
internal sealed class OffboardingClaim : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;

    private OffboardingClaim(NpgsqlConnection connection) => _connection = connection;

    public static async Task<OffboardingClaim?> TryAsync(ControlPlaneOptions options, string code, CancellationToken ct)
    {
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(options.ConnectionString) { Pooling = false, KeepAlive = 30, ApplicationName = "erp-offboarding" }.ConnectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            if (await Sql.ScalarAsync<bool>(connection, null, "select pg_try_advisory_lock(hashtextextended('cp.offboarding:' || $1::text, 0))", ct, code).ConfigureAwait(false))
            {
                return new OffboardingClaim(connection);
            }
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        await connection.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>Fails when the claim's connection is gone: the lock went with it, and another process may be deleting.</summary>
    public Task CheckAsync(CancellationToken ct) => Sql.ExecuteAsync(_connection, null, "select 1", ct);

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}
