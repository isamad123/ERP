using System.Text.Json;
using Erp.Kernel.Application.Workflow;
using Erp.Kernel.Contracts.Workflow;
using Erp.Kernel.Infrastructure.Identity;

namespace Erp.Kernel.Infrastructure.Workflow;

public sealed partial class WorkflowEngine
{
    /// <summary>
    /// The simulator (FR-KRN-WFL-12, R-1700): each step is judged by <see cref="PlanStepAsync"/>, the method the engine itself routes with, so the answer
    /// cannot differ from what a real request would do. The transaction is never committed and nothing is written. It names approvers and managers, so it
    /// asks for the right to change routes for all companies (a route applies to every company, CR-059).
    /// </summary>
    public async Task<SimulationResult> SimulateAsync(Guid versionId, SimulationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var work = new WorkflowWork(c, tx, clock.UtcNow, actor.UserId);
        if ((await WorkflowCoverage.ForAsync(work, actor.UserId, WorkflowPermissions.RoutesUpdate, cancellationToken).ConfigureAwait(false)) is not { AllCompanies: true })
        {
            throw new WorkflowException(WorkflowAdministrationService.AllCompaniesRequired);
        }

        string? json = null;
        string? documentType = null;
        await using (var command = work.Command("""
            select v.definition::text, d.document_type from wf.workflow_versions v
            join wf.workflow_definitions d on d.id = v.definition_id where v.id = $1
            """, versionId))
        await using (var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                (json, documentType) = (r.GetString(0), r.GetString(1));
            }
        }

        if (documentType is null || catalog.Find(documentType) is not { } type || !await LicensedAsync(type, cancellationToken).ConfigureAwait(false))
        {
            throw new KeyNotFoundException(WorkflowAdministrationService.VersionNotFound);
        }

        if (!await work.ScalarAsync<bool>("select exists (select 1 from org.companies where id = $1 and not is_deleted)", cancellationToken, request.CompanyId).ConfigureAwait(false))
        {
            throw new WorkflowException("errors.workflow.company_unknown");
        }

        var requester = request.RequesterUserId ?? actor.UserId;
        var fields = catalog.Fields(type.Code);
        var subjects = new HashSet<Guid>(request.SubjectUserIds ?? []);
        var values = PrepareValues(type, fields, request.Values ?? new Dictionary<string, JsonElement>(), request.CompanyId, subjects, fixedSubjects: false);
        var route = ParseRoute(json!, fields, type);
        var instance = new InstanceRow(Guid.Empty, request.CompanyId, versionId, type.Code, Guid.Empty, requester, InOrder(request.SubjectUserIds, subjects), work.Now, null, Context(values), "running", 1)
        {
            SamePeople = await AccountsAsync(work, null, null, [requester, .. subjects], cancellationToken).ConfigureAwait(false),
        };
        var sample = new Request(instance, type, route, fields, values);

        var steps = new List<SimulatedStep>(route.Steps.Count);
        for (var i = 0; i < route.Steps.Count; i++)
        {
            var step = route.Steps[i];
            var plan = await PlanStepAsync(work, sample, i, cancellationToken).ConfigureAwait(false);
            var role = plan.RoleId is { } id ? await work.ScalarAsync<string>("select code from iam.roles where id = $1", cancellationToken, id).ConfigureAwait(false) : null;
            var people = new List<SimulatedPerson>();
            if (plan.People.Count > 0)
            {
                await using var names = work.Command("select id, display_name from iam.users where id = any($1) order by display_name, id", (object)plan.People.ToArray());
                await using var r = await names.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    people.Add(new SimulatedPerson(r.GetGuid(0), r.GetString(1)));
                }
            }

            var outcome = plan.Skip is not null ? "skipped" : plan.Cannot is not null ? "cannot_assign" : "assigned";
            steps.Add(new SimulatedStep(step.Key, step.Name, outcome, plan.Skip ?? plan.Cannot, outcome == "assigned" ? plan.Via : null, role, step.TimeLimitWorkingDays, people, step.Mode, step.Quorum));
        }

        return new SimulationResult(steps.Exists(s => s.Outcome == "assigned") && !steps.Exists(s => s.Outcome == "cannot_assign"), steps);
    }
}
