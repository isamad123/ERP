using System.Text.Json;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Contracts.SelfService;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Kernel.Contracts.Documents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.SelfService.Workspaces;

// The sources of the HR and payroll workspaces (slice S1.26b, FR-HRM-SSP-03). Each asks its own permission and data scope, never reads a salary amount and reports a total next to the items it returns.
// Every item has an owner (the role or person who has to act), a due date where there is one, a link and a quick action the screen knows (start, open).

internal static class WorkspaceLimits
{
    public const int PerSource = 100;
    public const int ContractHorizonDays = 60;
    public const int ProbationHorizonDays = 14;
    public const int DocumentHorizonDays = 30;
    public const int CutOffHorizonDays = 7;
}

internal static class WorkspaceEmpty
{
    public static WorkspaceSourceResult For(string code) => new(code, 0, []);
}

/// <summary>Open service requests of HR's queue (not letters).</summary>
internal sealed class ServiceRequestSource(WorkspaceReader r) : IWorkspaceSource
{
    public string Code => "service_requests";

    public string Workspace => TeamNames.WorkspaceHr;

    public async Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken ct)
    {
        if (!await r.HasAsync(SelfServicePermissions.ServiceHandle, ct).ConfigureAwait(false))
        {
            return WorkspaceEmpty.For(Code);
        }

        var rows = await (await r.InScopeAsync(ServiceRequestAccess.Scope, SelfServicePermissions.ServiceHandle, ct).ConfigureAwait(false))
            .Where(s => s.Status == "submitted" || s.Status == "in_progress").OrderBy(s => s.CreatedAt).Take(200).ToListAsync(ct).ConfigureAwait(false);
        rows = rows.Where(s => !(s.Details.RootElement.TryGetProperty("letterId", out var l) && l.ValueKind == JsonValueKind.String)).ToList();
        var who = await r.WhoAsync(rows.Select(x => x.EmploymentId).ToList(), ct).ConfigureAwait(false);
        var local = await r.LocalDateAsync(rows.Select(x => x.CompanyId), ct).ConfigureAwait(false);
        var age = await r.AgeInDaysAsync(rows.Select(x => x.CompanyId), ct).ConfigureAwait(false);
        var items = rows.Take(query.Take).Select(s => new WorkspaceItem(Code, s.Kind, s.Id.ToString(), who.GetValueOrDefault(s.EmploymentId)?.EmployeeNo, who.GetValueOrDefault(s.EmploymentId)?.Name,
            "role:hr", null, null, s.Status, "/me/requests", s.Status == "submitted" ? "start" : "open", local(s.CompanyId, s.CreatedAt), null, age(s.CompanyId, local(s.CompanyId, s.CreatedAt)))).ToList();
        return new WorkspaceSourceResult(Code, rows.Count, items);
    }
}

/// <summary>
/// Change requests of employees that wait for a decision (the decision itself is the approvals inbox). The verification state is shown for the kinds that carry proof
/// (<see cref="ChangeProof.Kinds"/>): <c>proof_attached</c> when the request has a file, <c>proof_missing</c> when it has none (slice S1.69b, WSP-17; a recommendation, R-900).
/// </summary>
internal sealed class ChangeRequestSource(WorkspaceReader r, IServiceProvider services) : IWorkspaceSource
{
    public string Code => "change_requests";

    public string Workspace => TeamNames.WorkspaceHr;

    public async Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken ct)
    {
        if (!await r.HasAsync("hrm.change_requests.read", ct).ConfigureAwait(false))
        {
            return WorkspaceEmpty.For(Code);
        }

        var q = (await r.InScopeAsync(ChangeRequestAccess.Scope, ct).ConfigureAwait(false)).Where(c => c.Status == "submitted");
        var total = await q.CountAsync(ct).ConfigureAwait(false);
        var rows = await q.OrderBy(c => c.CreatedAt).Take(query.Take).ToListAsync(ct).ConfigureAwait(false);
        var who = await r.WhoAsync(rows.Select(x => x.EmploymentId).ToList(), ct).ConfigureAwait(false);
        var local = await r.LocalDateAsync(rows.Select(x => x.CompanyId), ct).ConfigureAwait(false);
        var age = await r.AgeInDaysAsync(rows.Select(x => x.CompanyId), ct).ConfigureAwait(false);
        // G14: a waiting request names its files only at the decision, so the queue counts what is on it now.
        var files = services.GetService<IRecordFiles>();
        var attached = new Dictionary<Guid, int>();
        foreach (var c in rows.Where(c => ChangeProof.Kinds.Contains(c.EntityType, StringComparer.Ordinal)))
        {
            attached[c.Id] = files is null ? c.FileIds.Length : (await files.CurrentAsync(SelfServiceNames.ChangeFiles, c.Id, null, ct).ConfigureAwait(false)).Count;
        }

        return new WorkspaceSourceResult(Code, total, rows.Select(c => new WorkspaceItem(Code, c.EntityType, c.Id.ToString(), who.GetValueOrDefault(c.EmploymentId)?.EmployeeNo, who.GetValueOrDefault(c.EmploymentId)?.Name,
            "role:approver", null, null, c.Status, "/approvals", "open", local(c.CompanyId, c.CreatedAt), ChangeProof.StateOf(c.EntityType, attached.GetValueOrDefault(c.Id)), age(c.CompanyId, local(c.CompanyId, c.CreatedAt)))).ToList());
    }
}

/// <summary>Which change kinds carry proof and the state a workspace shows for them (slice S1.69b).</summary>
internal static class ChangeProof
{
    public static readonly string[] Kinds = ["address", "dependent", "marital_status"];

    public static string StateOf(string kind, int files) => !Kinds.Contains(kind, StringComparer.Ordinal) ? "not_required" : files > 0 ? "proof_attached" : "proof_missing";
}

/// <summary>Leave requests that wait for a decision in the caller's scope, by the day the leave starts (slice S1.69b, WSP-16). The decision itself is the approvals inbox.</summary>
internal sealed class LeaveRequestSource(WorkspaceReader r) : IWorkspaceSource
{
    public string Code => "leave_requests";

    public string Workspace => TeamNames.WorkspaceHr;

    public async Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken ct)
    {
        if (!await r.HasAsync("hrm.leave_requests.read", ct).ConfigureAwait(false))
        {
            return WorkspaceEmpty.For(Code);
        }

        var q = (await r.InScopeAsync(LeaveRequestAccess.Scope, ct).ConfigureAwait(false)).Where(l => l.Status == "submitted" || l.Status == "cancel_requested");
        var total = await q.CountAsync(ct).ConfigureAwait(false);
        var rows = await q.OrderBy(l => l.StartDate).ThenBy(l => l.Id).Take(query.Take).ToListAsync(ct).ConfigureAwait(false);
        var who = await r.WhoAsync(rows.Select(x => x.EmploymentId).ToList(), ct).ConfigureAwait(false);
        var local = await r.LocalDateAsync(rows.Select(x => x.CompanyId), ct).ConfigureAwait(false);
        var age = await r.AgeInDaysAsync(rows.Select(x => x.CompanyId), ct).ConfigureAwait(false);
        return new WorkspaceSourceResult(Code, total, rows.Select(l => new WorkspaceItem(Code, l.Status == "cancel_requested" ? "leave_cancellation" : "leave", l.Id.ToString(), who.GetValueOrDefault(l.EmploymentId)?.EmployeeNo,
            who.GetValueOrDefault(l.EmploymentId)?.Name, "role:approver", null, l.StartDate, l.Status, "/approvals", "open", local(l.CompanyId, l.CreatedAt), null, age(l.CompanyId, local(l.CompanyId, l.CreatedAt)))).ToList());
    }
}

/// <summary>Attendance exceptions nobody has dealt with yet, oldest first (slice S1.69b, WSP-15). Only the kind and the date are read.</summary>
internal sealed class AttendanceExceptionSource(WorkspaceReader r) : IWorkspaceSource
{
    public string Code => "attendance_exceptions";

    public string Workspace => TeamNames.WorkspaceHr;

    public async Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken ct)
    {
        if (!await r.HasAsync("hrm.attendance_exceptions.read", ct).ConfigureAwait(false))
        {
            return WorkspaceEmpty.For(Code);
        }

        var q = (await r.InScopeAsync(AttendanceExceptionAccess.Scope, ct).ConfigureAwait(false)).Where(e => e.Status == "open");
        var total = await q.CountAsync(ct).ConfigureAwait(false);
        var rows = await q.OrderBy(e => e.WorkDate).ThenBy(e => e.Id).Take(query.Take).ToListAsync(ct).ConfigureAwait(false);
        var who = await r.WhoAsync(rows.Select(x => x.EmploymentId).ToList(), ct).ConfigureAwait(false);
        var age = await r.AgeInDaysAsync(rows.Select(x => x.CompanyId), ct).ConfigureAwait(false);
        return new WorkspaceSourceResult(Code, total, rows.Select(e => new WorkspaceItem(Code, e.Kind, e.Id.ToString(), who.GetValueOrDefault(e.EmploymentId)?.EmployeeNo,
            who.GetValueOrDefault(e.EmploymentId)?.Name, "role:hr", null, e.WorkDate, e.Status, "/time/exceptions", "open", e.WorkDate, null, age(e.CompanyId, e.WorkDate))).ToList());
    }
}

/// <summary>
/// The location notice of a company that no longer says what is done with positions (X1, R-3333; FR-HRM-PRV-06): one item per company until somebody publishes a new one, for whoever may.
/// </summary>
internal sealed class LocationNoticeSource(WorkspaceReader r, Attendance.Location.LocationNoticeAges ages, Kernel.Contracts.Org.IOrgStructure org) : IWorkspaceSource
{
    public string Code => "location_notice";

    public string Workspace => TeamNames.WorkspaceHr;

    public async Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken ct)
    {
        if (!await r.HasAsync(Contracts.Attendance.LocationPermissions.NoticesManage, ct).ConfigureAwait(false))
        {
            return WorkspaceEmpty.For(Code);
        }

        var companies = await r.CoveredAsync(await r.Db.Set<LocationNotice>().AsNoTracking().Where(n => n.Status == "published").Select(n => n.CompanyId).Distinct().OrderBy(c => c).ToListAsync(ct).ConfigureAwait(false),
            Contracts.Attendance.LocationPermissions.NoticesManage, ct).ConfigureAwait(false);
        var codes = (await org.FindAsync(Kernel.Contracts.Org.OrgRecordKind.Company, companies, ct).ConfigureAwait(false)).ToDictionary(c => c.Id, c => c.Code);
        var local = await r.LocalDateAsync(companies, ct).ConfigureAwait(false);
        var age = await r.AgeInDaysAsync(companies, ct).ConfigureAwait(false);
        var items = new List<WorkspaceItem>();
        foreach (var company in companies)
        {
            if (await ages.OfAsync(company, ct).ConfigureAwait(false) is { } old)
            {
                var since = local(company, old.Since);
                items.Add(new WorkspaceItem(Code, Code, company.ToString(), null, codes.GetValueOrDefault(company), "role:hr", null, null, "due", "/time/location-notices", "open", since, null, age(company, since)));
            }
        }

        return new WorkspaceSourceResult(Code, items.Count, items.Take(query.Take).ToList());
    }
}

/// <summary>Papers that expire soon and requested papers past their due date; an entry the caller may not see by the type's field class is left out (the same rule as the vault).</summary>
internal sealed class DocumentSource(WorkspaceReader r, VaultAccess access) : IWorkspaceSource
{
    public string Code => "documents";

    public string Workspace => TeamNames.WorkspaceHr;

    public async Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken ct)
    {
        if (!await r.HasAsync("hrm.employee_documents.read", ct).ConfigureAwait(false))
        {
            return WorkspaceEmpty.For(Code);
        }

        var outer = r.OuterDate(WorkspaceLimits.DocumentHorizonDays);
        var rows = await (await r.InScopeAsync(EmployeeDocumentAccess.Scope, ct).ConfigureAwait(false))
            .Where(d => (d.Status == "verified" || d.Status == "submitted") && d.ExpiryDate != null && d.ExpiryDate <= outer
                || d.Status == "requested" && d.RequestedDueDate != null && d.RequestedDueDate <= outer)
            .OrderBy(d => d.ExpiryDate ?? d.RequestedDueDate).Take(300).ToListAsync(ct).ConfigureAwait(false);
        var types = await access.TypesAsync(ct).ConfigureAwait(false);
        var visible = await access.VisibleAsync(rows, types, ct).ConfigureAwait(false);
        var due = new List<(EmployeeDocument Row, DateOnly Date, DateOnly Today)>();
        foreach (var d in visible)
        {
            var today = await r.TodayAsync(d.CompanyId, ct).ConfigureAwait(false);
            var date = d.Status == "requested" ? d.RequestedDueDate!.Value : d.ExpiryDate!.Value;
            if (d.Status == "requested" ? date < today : date <= today.AddDays(WorkspaceLimits.DocumentHorizonDays))
            {
                due.Add((d, date, today));
            }
        }

        var who = await r.WhoAsync(due.Select(x => x.Row.EmploymentId).ToList(), ct).ConfigureAwait(false);
        return new WorkspaceSourceResult(Code, due.Count, due.OrderBy(x => x.Date).Take(query.Take).Select(x => new WorkspaceItem(Code, x.Row.Status == "requested" ? "requested_overdue" : "expiring",
            x.Row.Id.ToString(), who.GetValueOrDefault(x.Row.EmploymentId)?.EmployeeNo, who.GetValueOrDefault(x.Row.EmploymentId)?.Name, "role:hr", null, x.Date, x.Row.Status, "/people/documents", "open")).ToList());
    }
}

/// <summary>Fixed-term contracts that end soon.</summary>
internal sealed class ContractEndSource(WorkspaceReader r) : IWorkspaceSource
{
    private static readonly string[] Current = ["active", "on_notice"];

    public string Code => "contract_ends";

    public string Workspace => TeamNames.WorkspaceHr;

    public async Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken ct)
    {
        if (!await r.HasAsync("hrm.employments.read", ct).ConfigureAwait(false))
        {
            return WorkspaceEmpty.For(Code);
        }

        var outer = r.OuterDate(WorkspaceLimits.ContractHorizonDays);
        var rows = await (await r.InScopeAsync(EmploymentAccess.Scope, ct).ConfigureAwait(false))
            .Where(e => Current.Contains(e.Status) && e.ExpectedEndDate != null && e.ExpectedEndDate <= outer).OrderBy(e => e.ExpectedEndDate).Take(300).ToListAsync(ct).ConfigureAwait(false);
        var keep = new List<Employment>();
        foreach (var e in rows)
        {
            var today = await r.TodayAsync(e.CompanyId, ct).ConfigureAwait(false);
            if (e.ExpectedEndDate!.Value >= today && e.ExpectedEndDate.Value <= today.AddDays(WorkspaceLimits.ContractHorizonDays))
            {
                keep.Add(e);
            }
        }

        var who = await r.WhoAsync(keep.Select(x => x.Id).ToList(), ct).ConfigureAwait(false);
        return new WorkspaceSourceResult(Code, keep.Count, keep.Take(query.Take).Select(e => new WorkspaceItem(Code, "contract_end", e.Id.ToString(), e.EmployeeNo, who.GetValueOrDefault(e.Id)?.Name,
            "role:hr", null, e.ExpectedEndDate, e.Status, $"/people/employees/{e.Id}", "open")).ToList());
    }
}

/// <summary>Probations that end soon and have no decision yet.</summary>
internal sealed class ProbationSource(WorkspaceReader r) : IWorkspaceSource
{
    public string Code => "probation_ends";

    public string Workspace => TeamNames.WorkspaceHr;

    public async Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken ct)
    {
        if (!await r.HasAsync("hrm.probation_records.read", ct).ConfigureAwait(false))
        {
            return WorkspaceEmpty.For(Code);
        }

        var outer = r.OuterDate(WorkspaceLimits.ProbationHorizonDays);
        var rows = await (await r.InScopeAsync(ProbationRecordAccess.Scope, ct).ConfigureAwait(false))
            .Where(p => (p.Status == "in_progress" || p.Status == "extended") && (p.ExtendedTo ?? p.EndDate) <= outer).OrderBy(p => p.ExtendedTo ?? p.EndDate).Take(300).ToListAsync(ct).ConfigureAwait(false);
        var keep = new List<(ProbationRecord Row, DateOnly End)>();
        foreach (var p in rows)
        {
            var today = await r.TodayAsync(p.CompanyId, ct).ConfigureAwait(false);
            var end = p.ExtendedTo ?? p.EndDate;
            if (end <= today.AddDays(WorkspaceLimits.ProbationHorizonDays))
            {
                keep.Add((p, end));
            }
        }

        var who = await r.WhoAsync(keep.Select(x => x.Row.EmploymentId).ToList(), ct).ConfigureAwait(false);
        return new WorkspaceSourceResult(Code, keep.Count, keep.Take(query.Take).Select(x => new WorkspaceItem(Code, "probation_end", x.Row.Id.ToString(), who.GetValueOrDefault(x.Row.EmploymentId)?.EmployeeNo,
            who.GetValueOrDefault(x.Row.EmploymentId)?.Name, "role:hr", null, x.End, x.Row.Status, "/people/probations", "open")).ToList());
    }
}

/// <summary>Pay periods that are open with a cut-off date near or past: the readiness list of the period is the quick action (S1.34).</summary>
internal sealed class PayPeriodSource(WorkspaceReader r) : IWorkspaceSource
{
    public string Code => "pay_periods";

    public string Workspace => TeamNames.WorkspacePayroll;

    public async Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken ct)
    {
        if (!await r.HasAsync("hrm.pay_periods.read", ct).ConfigureAwait(false))
        {
            return WorkspaceEmpty.For(Code);
        }

        var outer = r.OuterDate(WorkspaceLimits.CutOffHorizonDays);
        var rows = await (await r.InScopeAsync(PayPeriodAccess.Scope, ct).ConfigureAwait(false))
            .Where(p => p.Status == "open" && p.CutOffDate <= outer).OrderBy(p => p.CutOffDate).Take(200).ToListAsync(ct).ConfigureAwait(false);
        var keep = new List<PayPeriod>();
        foreach (var p in rows)
        {
            var today = await r.TodayAsync(p.CompanyId, ct).ConfigureAwait(false);
            if (p.CutOffDate <= today.AddDays(WorkspaceLimits.CutOffHorizonDays))
            {
                keep.Add(p);
            }
        }

        return new WorkspaceSourceResult(Code, keep.Count, keep.Take(query.Take).Select(p => new WorkspaceItem(Code, "cut_off", p.Id.ToString(), null, $"{p.TaxYear}/{p.PeriodNo}",
            "role:payroll", null, p.CutOffDate, p.Status, "/payroll/calendar", "readiness")).ToList());
    }
}

/// <summary>Pay runs that are not finished. Only the run number and stage are read, never a total (the salary field class stays closed here).</summary>
internal sealed class PayRunSource(WorkspaceReader r) : IWorkspaceSource
{
    public string Code => "pay_runs";

    public string Workspace => TeamNames.WorkspacePayroll;

    public async Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken ct)
    {
        if (!await r.HasAsync("hrm.pay_runs.read", ct).ConfigureAwait(false))
        {
            return WorkspaceEmpty.For(Code);
        }

        var q = (await r.InScopeAsync(PayRunAccess.Scope, ct).ConfigureAwait(false)).Where(p => p.Status != "closed" && p.Status != "cancelled");
        var total = await q.CountAsync(ct).ConfigureAwait(false);
        var rows = await q.OrderBy(p => p.CreatedAt).Take(query.Take)
            .Join(r.Db.Set<PayPeriod>().AsNoTracking(), p => p.PayPeriodId, pp => pp.Id, (p, pp) => new { p.Id, p.RunNo, p.Status, pp.PaymentDate }).ToListAsync(ct).ConfigureAwait(false);
        return new WorkspaceSourceResult(Code, total, rows.Select(p => new WorkspaceItem(Code, "pay_run", p.Id.ToString(), null, p.RunNo, "role:payroll", null, p.PaymentDate, p.Status, $"/payroll/runs/{p.Id}", "open")).ToList());
    }
}

/// <summary>Payment lines the bank returned as failed and nobody has paid again.</summary>
internal sealed class FailedPaymentSource(WorkspaceReader r) : IWorkspaceSource
{
    public string Code => "failed_payments";

    public string Workspace => TeamNames.WorkspacePayroll;

    public async Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken ct)
    {
        if (!await r.HasAsync("hrm.payment_lines.read", ct).ConfigureAwait(false))
        {
            return WorkspaceEmpty.For(Code);
        }

        var q = Payroll.Payments.PaymentsOwed.Waiting(r.Db, await r.InScopeAsync(PaymentLineAccess.Scope, ct).ConfigureAwait(false)); // the same lines as the list it opens (G23)
        var total = await q.CountAsync(ct).ConfigureAwait(false);
        var rows = await q.OrderBy(l => l.StatusAt).Take(query.Take).Select(l => new { l.Id, l.BatchId, l.StatusAt }).ToListAsync(ct).ConfigureAwait(false);
        return new WorkspaceSourceResult(Code, total, rows.Select(l => new WorkspaceItem(Code, "failed_payment", l.Id.ToString(), null, null, "role:payroll", null, null, "failed", "/payroll/payments/failed", "open")).ToList());
    }
}

/// <summary>Compliance tasks that are due or overdue (S1.46a).</summary>
internal sealed class ComplianceSource(WorkspaceReader r) : IWorkspaceSource
{
    public string Code => "compliance";

    public string Workspace => TeamNames.WorkspacePayroll;

    public async Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken ct)
    {
        if (!await r.HasAsync("hrm.compliance_tasks.read", ct).ConfigureAwait(false))
        {
            return WorkspaceEmpty.For(Code);
        }

        var q = (await r.InScopeAsync(ComplianceTaskAccess.Scope, ct).ConfigureAwait(false)).Where(t => t.Status == ComplianceStatuses.Due || t.Status == ComplianceStatuses.Overdue);
        var total = await q.CountAsync(ct).ConfigureAwait(false);
        var rows = await q.OrderBy(t => t.DueDate).Take(query.Take).ToListAsync(ct).ConfigureAwait(false);
        return new WorkspaceSourceResult(Code, total, rows.Select(t => new WorkspaceItem(Code, t.Status, t.Id.ToString(), null, t.PeriodLabel,
            t.OwnerUserId is null ? "role:payroll" : "user", t.OwnerUserId, t.DueDate, t.Status, "/payroll/compliance", "open")).ToList());
    }
}

/// <summary>Required training that is overdue (S1.50b, FR-HRM-LND-04): HR follows these up. Only status, person and due date are read.</summary>
internal sealed class TrainingSource(WorkspaceReader r) : IWorkspaceSource
{
    public string Code => "training";

    public string Workspace => TeamNames.WorkspaceHr;

    public async Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken ct)
    {
        if (!await r.HasAsync("hrm.training_requirements.read", ct).ConfigureAwait(false))
        {
            return WorkspaceEmpty.For(Code);
        }

        var q = (await r.InScopeAsync(TrainingRequirementAccess.Scope, ct).ConfigureAwait(false)).Where(t => t.Status == "overdue");
        var total = await q.CountAsync(ct).ConfigureAwait(false);
        var rows = await q.OrderBy(t => t.DueDate).ThenBy(t => t.Id).Take(query.Take).ToListAsync(ct).ConfigureAwait(false);
        var who = await r.WhoAsync(rows.Select(t => t.EmploymentId).ToList(), ct).ConfigureAwait(false);
        return new WorkspaceSourceResult(Code, total, rows.Select(t => new WorkspaceItem(Code, "overdue", t.Id.ToString(), who.GetValueOrDefault(t.EmploymentId)?.EmployeeNo,
            who.GetValueOrDefault(t.EmploymentId)?.Name, "role:hr", null, t.DueDate, t.Status, "/learning/compliance", "open")).ToList());
    }
}

/// <summary>
/// Helpdesk tickets waiting for HR, by deadline (slice S1.72c instalment 2, FR-HRM-WSP-17): a manager sees every open ticket of the companies they manage, an agent those of the queues they work.
/// Only the number, the kind of request and the dates are read, never the subject or a message (R-1453).
/// </summary>
internal sealed class HelpdeskSource(WorkspaceReader r) : IWorkspaceSource
{
    public string Code => "helpdesk";

    public string Workspace => TeamNames.WorkspaceHr;

    public async Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken ct)
    {
        // Company by company, as the helpdesk itself (R-2602, R-2670).
        var open = r.Db.Set<HelpdeskTicket>().AsNoTracking().Where(t => t.Status == "open");
        var companies = await open.Select(t => t.CompanyId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var managed = await r.CoveredAsync(companies, Erp.Hrm.Contracts.Relations.HelpdeskPermissions.Manage, ct).ConfigureAwait(false);
        var worked = await r.CoveredAsync(companies, Erp.Hrm.Contracts.Relations.HelpdeskPermissions.Agent, ct).ConfigureAwait(false);
        if (managed.Count == 0 && worked.Count == 0)
        {
            return WorkspaceEmpty.For(Code);
        }

        var user = r.Actor.UserId;
        var q = open.Where(t => managed.Contains(t.CompanyId)
            || (worked.Contains(t.CompanyId) && r.Db.Set<HelpdeskQueueMember>().Any(m => m.QueueId == t.QueueId && m.UserId == user && m.RemovedAt == null)));
        var total = await q.CountAsync(ct).ConfigureAwait(false);
        var rows = await q.OrderBy(t => t.ResolutionDueAt).ThenBy(t => t.Id).Take(query.Take).ToListAsync(ct).ConfigureAwait(false);
        var who = await r.WhoAsync(rows.Select(x => x.RequesterEmploymentId).ToList(), ct).ConfigureAwait(false);
        var local = await r.LocalDateAsync(rows.Select(x => x.CompanyId), ct).ConfigureAwait(false);
        var age = await r.AgeInDaysAsync(rows.Select(x => x.CompanyId), ct).ConfigureAwait(false);
        return new WorkspaceSourceResult(Code, total, rows.Select(t =>
        {
            var since = local(t.CompanyId, t.CreatedAt);
            return new WorkspaceItem(Code, t.Priority, t.Id.ToString(), who.GetValueOrDefault(t.RequesterEmploymentId)?.EmployeeNo, t.TicketNo, t.AssigneeUserId is null ? "role:hr" : "user", t.AssigneeUserId,
                local(t.CompanyId, t.ResolutionDueAt), t.Status, "/helpdesk/" + t.Id.ToString("D"), "open", since, t.BreachResponseAt is not null || t.BreachResolutionAt is not null ? "sla_missed" : "within_service_level", age(t.CompanyId, since));
        }).ToList());
    }
}
