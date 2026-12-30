using System.Net;
using System.Text.RegularExpressions;
using Erp.IntegrationTests.Infrastructure;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// S1.84c (R-2600, R-2601; FR-KRN-IAM-12) for the kernel's endpoints: before a probe sends the request that works for customer A, somebody sends it whose right for it covers other companies
/// (<see cref="ActsElsewhere"/>); it is refused or shows no record. HR's endpoints are asked by <see cref="HrmProbe"/>. A write of something that belongs to the whole customer is refused as well
/// (S1.94, CR-220, R-2860): map it with <c>ForAllCompanies</c>.
/// </summary>
internal static partial class RightsOfHolders
{
    /// <summary>Endpoints that serve everybody who holds the right, with the reason. Adding one is a security decision for the review; something of a company never belongs here.</summary>
    private static readonly Dictionary<string, string> ServesTheHolder = new(StringComparer.Ordinal)
    {
        ["POST /api/doc/print-agent/jobs/claim"] = Agent,
        ["POST /api/doc/print-agent/jobs/{id:guid}/result"] = Agent,
        ["GET /api/cfg/custom-field-entities"] = NoCompany,
        ["GET /api/cfg/custom-fields"] = NoCompany,
        ["GET /api/cfg/custom-fields/{id:guid}/uses"] = NoCompany,
        ["GET /api/cfg/custom-objects/"] = NoCompany,
        ["GET /api/cfg/custom-objects/{code}"] = NoCompany,
        ["GET /api/cfg/home-setup/"] = NoCompany,
        ["GET /api/cfg/label-overrides/"] = NoCompany,
        ["GET /api/cfg/licence"] = NoCompany,
        ["GET /api/cfg/licence/usage"] = NoCompany,
        ["GET /api/cfg/licence/version"] = NoCompany,
        ["GET /api/cfg/option-lists/"] = NoCompany,
        ["GET /api/cfg/option-lists/{id:guid}"] = NoCompany,
        ["GET /api/cfg/option-lists/{id:guid}/uses"] = NoCompany,
        ["GET /api/cfg/packs/"] = NoCompany,
        ["GET /api/cfg/packs/{packId}/impact"] = NoCompany,
        ["GET /api/cfg/packs/{packId}/items"] = NoCompany,
        ["GET /api/cfg/status-models/"] = NoCompany,
        ["GET /api/cfg/status-models/{code}"] = NoCompany,
        ["GET /api/cfg/texts/"] = NoCompany,
        ["GET /api/cfg/texts/counts"] = NoCompany,
        ["GET /api/cfg/texts/export"] = NoCompany,
        ["GET /api/doc/printers/"] = NoCompany,
        ["GET /api/doc/templates/entity-fields"] = NoCompany,
        ["GET /api/iam/api-clients/"] = NoCompany,
        ["GET /api/iam/api-clients/scope-options"] = NoCompany,
        ["GET /api/iam/api-clients/{id:guid}"] = NoCompany,
        ["GET /api/iam/api-clients/{id:guid}/usage"] = NoCompany,
        ["GET /api/iam/data-scope-preview"] = NoCompany,
        ["GET /api/iam/people-lookup"] = NoCompany,
        ["GET /api/iam/permission-catalog"] = NoCompany,
        ["GET /api/iam/reports/role-usage"] = NoCompany,
        ["GET /api/iam/roles/compare"] = NoCompany,
        ["GET /api/iam/roles/export"] = NoCompany,
        ["GET /api/iam/roles/{id:guid}/field-preview"] = NoCompany,
        ["GET /api/iam/roles/{id:guid}/summary"] = NoCompany,
        ["GET /api/iam/roles/{id:guid}/uses"] = NoCompany,
        ["GET /api/iam/sod/impact"] = NoCompany,
        ["GET /api/iam/sod/rules"] = NoCompany,
        ["GET /api/iam/sod/suggestions"] = NoCompany,
        ["GET /api/iam/support-grants"] = NoCompany,
        ["POST /api/iam/support-grants/{id:guid}/revoke"] = "ends the vendor's access: every holder of the right may do so at any time (S1.63b, S1.94)",
        ["GET /api/iam/user-groups/{id:guid}/detail"] = NoCompany,
        ["GET /api/iam/user-groups/{id:guid}/uses"] = NoCompany,
        ["GET /api/iam/user-overview"] = NoCompany,
        ["GET /api/iam/users/{id:guid}/access"] = NoCompany,
        ["POST /api/iam/users/{id:guid}/force-password-change"] = Account,
        ["POST /api/iam/users/{id:guid}/unlock"] = Account, // R-2984
        ["POST /api/iam/users/{id:guid}/revoke-sessions"] = Account,
        ["GET /api/iam/users/{id:guid}/sessions"] = Account,
        ["POST /api/iam/users/{id:guid}/sessions/{sessionId:guid}/revoke"] = Account,
        ["POST /api/iam/users/{id:guid}/trusted-devices/{deviceId:guid}/remove"] = Account,
        ["GET /api/itg/connector-catalogue/"] = NoCompany,
        ["GET /api/itg/connector-catalogue/{code}/events"] = NoCompany,
        ["GET /api/itg/imports/templates"] = NoCompany,
        ["GET /api/itg/imports/templates/{id:guid}/file"] = NoCompany,
        ["POST /api/itg/imports/templates/{id:guid}/test"] = ChangesNothing,
        ["GET /api/itg/imports/types"] = NoCompany,
        ["GET /api/itg/webhooks/"] = NoCompany,
        ["GET /api/itg/webhooks/deliveries/{deliveryId:guid}/attempts"] = NoCompany,
        ["GET /api/itg/webhooks/event-options"] = NoCompany,
        ["GET /api/itg/webhooks/{id:guid}/deliveries"] = NoCompany,
        ["GET /api/jobs/definitions"] = NoCompany,
        ["GET /api/jobs/health"] = NoCompany,
        ["GET /api/jobs/sync-health"] = NoCompany,
        ["GET /api/ntf/catalogue"] = NoCompany,
        ["GET /api/ntf/text-templates"] = NoCompany,
        ["POST /api/ntf/text-templates/preview"] = ChangesNothing,
        ["GET /api/ref/currencies"] = NoCompany,
        ["GET /api/ref/exchange-rate-gaps"] = NoCompany,
        ["GET /api/wf/definitions"] = NoCompany,
        ["GET /api/wf/definitions/{id:guid}"] = NoCompany,
        ["GET /api/wf/document-types"] = NoCompany,
        ["GET /api/wf/versions/{id:guid}/changes"] = NoCompany,
        ["POST /api/wf/versions/{id:guid}/check"] = ChangesNothing,
        ["POST /api/wf/versions/{id:guid}/simulate"] = ChangesNothing,
        ["GET /api/aud/my-sign-ins"] = Own,
        ["GET /api/cfg/me/settings/{key}"] = Own,
        ["PUT /api/cfg/me/settings/{key}"] = Own,
        ["POST /api/iam/delegations/"] = Own,
        ["POST /api/iam/delegations/{id:guid}/revoke"] = Own,
        ["GET /api/iam/me/delegations/"] = Own,
        ["POST /api/iam/me/delegations/"] = Own,
        ["POST /api/iam/me/delegations/{id:guid}/revoke"] = Own,
        ["GET /api/iam/me/devices"] = Own,
        ["POST /api/iam/me/devices/{id:guid}/revoke"] = Own,
        ["POST /api/iam/step-up"] = Own,
        ["GET /api/kernel/capabilities"] = Own,
        ["GET /api/ntf/centre/items"] = Own,
        ["POST /api/ntf/centre/items/read-all"] = Own,
        ["POST /api/ntf/centre/items/{id:guid}/read"] = Own,
        ["POST /api/ntf/centre/items/{id:guid}/unread"] = Own,
        ["GET /api/ntf/centre/preferences"] = Own,
        ["PUT /api/ntf/centre/preferences"] = Own,
        ["GET /api/ntf/centre/unread-count"] = Own,
        ["GET /api/ntf/push-tokens/"] = Own,
        ["PUT /api/ntf/push-tokens/"] = Own,
        ["DELETE /api/ntf/push-tokens/{provider}"] = Own,
        ["GET /api/sync/entities"] = Own,
        ["GET /api/sync/receipts"] = Own,
        ["POST /api/sync/uploads"] = Own,
        ["GET /api/sync/uploads/{id:guid}"] = Own,
        ["POST /api/sync/uploads/{id:guid}/abort"] = Own,
        ["PUT /api/sync/uploads/{id:guid}/chunks/{index:int}"] = Own,
        ["GET /api/sync/{entity}"] = Own,
        ["GET /api/itg/exports/"] = OwnFiles,
        ["GET /api/itg/exports/{id:guid}"] = OwnFiles,
        ["GET /api/itg/imports/batches"] = OwnFiles,
        ["GET /api/itg/imports/batches/{id:guid}"] = OwnFiles,
        ["GET /api/itg/imports/batches/{id:guid}/errors"] = OwnFiles,
        ["GET /api/itg/imports/batches/{id:guid}/errors.csv"] = OwnFiles,
        ["GET /api/doc/attachments/"] = Record,
        ["POST /api/doc/attachments/"] = Record,
        ["DELETE /api/doc/attachments/{id:guid}"] = Record,
        ["GET /api/doc/attachments/{id:guid}"] = Record,
        ["GET /api/doc/attachments/{id:guid}/content"] = Record,
        ["POST /api/doc/attachments/{id:guid}/restore"] = Record,
        ["GET /api/doc/attachments/{id:guid}/versions"] = Record,
        ["GET /api/wf/inbox"] = Workflow,
        ["GET /api/wf/inbox/counts"] = Workflow,
        ["GET /api/wf/inbox/summary"] = Workflow,
        ["GET /api/wf/instances"] = Workflow,
        ["GET /api/wf/instances/{id:guid}"] = Workflow,
        ["POST /api/wf/instances/{id:guid}/answer"] = Workflow,
        ["POST /api/wf/instances/{id:guid}/cancel"] = Workflow,
        ["POST /api/wf/instances/{id:guid}/withdraw"] = Workflow,
        ["GET /api/wf/my-requests"] = Workflow,
        ["POST /api/wf/tasks/bulk-approve"] = Workflow,
        ["POST /api/wf/tasks/bulk-check"] = Workflow,
        ["GET /api/wf/tasks/{id:guid}"] = Workflow,
        ["POST /api/wf/tasks/{id:guid}/approve"] = Workflow,
        ["POST /api/wf/tasks/{id:guid}/ask"] = Workflow,
        ["POST /api/wf/tasks/{id:guid}/claim"] = Workflow,
        ["GET /api/wf/tasks/{id:guid}/people"] = Workflow,
        ["POST /api/wf/tasks/{id:guid}/reassign"] = Workflow,
        ["POST /api/wf/tasks/{id:guid}/reject"] = Workflow,
        ["POST /api/wf/tasks/{id:guid}/release"] = Workflow,
        ["POST /api/wf/tasks/{id:guid}/return"] = Workflow,
        ["GET /api/wf/users/{id:guid}/open-tasks"] = Workflow,
        ["POST /api/wf/users/{id:guid}/reassign-open-tasks"] = Workflow,
        ["GET /api/itg/exports/sources"] = NoCompany,
        ["GET /api/doc/templates/generated"] = Record,
        ["GET /api/doc/templates/{id:guid}/uses"] = AllCompanies,
        ["GET /api/iam/maker-checker-requests/pending"] = AllCompanies,
        ["POST /api/iam/maker-checker-requests/{id:guid}/approve"] = AllCompanies,
        ["POST /api/iam/maker-checker-requests/{id:guid}/reject"] = AllCompanies,
        ["GET /api/iam/reports/permission-changes"] = AllCompanies,
        ["GET /api/iam/sod/conflicts"] = AllCompanies,
        ["GET /api/iam/sod/findings"] = AllCompanies,
        ["POST /api/iam/sod/conflicts/acknowledge"] = AllCompanies,
        ["GET /api/ntf/rules"] = AllCompanies,
        ["GET /api/org/hierarchies/{id:guid}/compare"] = "the hierarchy belongs to the whole customer; its units are shown by the right for their company (OrgUnitService.LoadAsync)",
        ["GET /api/org/hierarchies/{id:guid}/tree"] = "the hierarchy belongs to the whole customer; its units are shown by the right for their company (OrgUnitService.LoadAsync)",
        ["GET /api/aud/history/{entityType}/{id:guid}"] = AllCompanies,
        ["GET /api/doc/attachments/retention-review"] = "the suite has no file due; the right is asked for the company of each file and the record of the file for its reader (KernelRightsElsewhereTests)",
        ["GET /api/doc/attachments/holdable"] = "the right is asked for the company of each file and the record of the file for its reader (AttachmentTests, KernelRightsElsewhereTests)",
        ["GET /api/doc/attachments/blocked"] = "the suite has no blocked file; the right is asked for the company of each file and the record of the file for its reader (BlockedFileTests)",
        ["GET /api/doc/attachments/legal-holds"] = "the suite holds no file by hand when this is asked; the right is asked for the company of each file (KernelRightsElsewhereTests)",
    };

    private const string NoCompany = "read only: belongs to the whole customer and to no company, so the permission decides (S1.06, ruling A); a change of it needs the right for all companies (S1.94, R-2860)";
    private const string ChangesNothing = "checks or shows and changes nothing";
    private const string Account = "a person's account belongs to no company; the shipped Company Admin looks after accounts (S1.06, R-2862); what gives an account away or shuts it out is asked for every company its roles reach (R-2982)";
    private const string AllCompanies = "what the suite reads here counts for all companies, so everybody who holds the right sees it; a record of one company is asked for it (KernelRightsElsewhereTests)";
    private const string Own = "the person's own";
    private const string OwnFiles = "the files the person made; those of others by the right for the company (S1.16a, S1.16b)";
    private const string Record = "the record's own rules decide (S1.11c, S1.84a)";
    private const string Workflow = "the person's own tasks and requests; the monitor asks the right for the company by itself (WorkflowCoverage, S1.10)";
    private const string Agent = "a print agent's own printers, by its API key (S1.74c)";

    internal static IEnumerable<string> Reviewed => ServesTheHolder.Keys.Concat(ProvenElsewhere.Keys);

    /// <summary>Endpoints whose request of this suite does not work for the ordinary caller either, with the test or the code that shows the right is asked for the company (S1.94).</summary>
    private static readonly Dictionary<string, string> ProvenElsewhere = new(StringComparer.Ordinal)
    {
        ["GET /api/doc/print-agent/jobs/{id:guid}/content"] = Agent,
        ["GET /api/itg/exports/{id:guid}/download"] = OwnFiles,
        ["GET /api/itg/webhook-attempts/{id:guid}"] = NoCompany,
        ["POST /api/sync/uploads/{id:guid}/complete"] = Own,
        ["DELETE /api/itg/scheduled-reports/{id:guid}"] = "KernelRightsElsewhereTests (R2671)",
        ["POST /api/itg/scheduled-reports/"] = "KernelRightsElsewhereTests (R2671)",
        ["PUT /api/itg/scheduled-reports/{id:guid}"] = "KernelRightsElsewhereTests (R2671)",
        ["POST /api/doc/generated/{id:guid}/send"] = "DocumentPrintTests (S194)",
        ["POST /api/doc/generated/{id:guid}/sign"] = "DocumentPrintTests (S194)",
        ["POST /api/doc/print-jobs/"] = "DocumentPrintTests (S194)",
        ["POST /api/doc/templates/generate"] = "DocumentPrintTests (S194)",
    };

    /// <summary>Writes on the list with the reason that is for reading only (S1.94): there are none.</summary>
    internal static IEnumerable<string> UnguardedWrites => ServesTheHolder.Where(e => e.Value == NoCompany && !e.Key.StartsWith("GET ", StringComparison.Ordinal)).Select(e => e.Key);

    internal static bool Asked(ApiEndpoint endpoint) => endpoint.Permission is not null && !ServesTheHolder.ContainsKey(endpoint.Key);

    /// <summary>Asks first as the holder of the right for other companies, then sends the ordinary caller's request and gives its answer back to the probe.</summary>
    public static async Task<T> ServedAsync<T>(ApiEndpoint endpoint, List<string> failures, Func<Task<T>> send, Func<T, (HttpStatusCode Status, string Body)> read)
    {
        if (!Asked(endpoint))
        {
            return await send();
        }

        var first = read(await ActsElsewhere.AsAsync(endpoint.Permission!, send));
        var own = await send();
        if (Missing(endpoint, first, read(own).Body) is { } missing)
        {
            failures.Add(missing);
        }
        else if (!ProvenElsewhere.ContainsKey(endpoint.Key) && (int)read(own).Status >= 300 && read(own).Status == first.Status && Title(read(own).Body) == Title(first.Body))
        {
            failures.Add($"{endpoint}: the ordinary caller is refused with the same answer ({(int)first.Status} {Title(first.Body)}), so nothing shows whether the right is asked. Send a request that works."); // S1.94
        }

        return own;
    }

    /// <summary>The same for a generated write, whose probe has its own positive control.</summary>
    public static async Task RefusedAsync(ApiEndpoint endpoint, List<string> failures, Func<Task<(HttpStatusCode Status, string Body)>> send)
    {
        if (Missing(endpoint, await ActsElsewhere.AsAsync(endpoint.Permission!, send), string.Empty) is { } missing)
        {
            failures.Add(missing);
        }
    }

    private static string? Missing(ApiEndpoint endpoint, (HttpStatusCode Status, string Body) first, string own)
    {
        var status = (int)first.Status;
        if (status is >= 300 and < 500)
        {
            return null;
        }

        var ids = Id().Matches(first.Body).Select(m => m.Value).Where(id => id != BaselineSeed.SystemUserId.ToString()).ToList();
        return status < 300 && endpoint.Method == "GET" && ids.Count == 0 && first.Body != own
            ? null // an answer without a record
            : $"{endpoint} [the caller's right covers other companies]: answered {status}. Ask {endpoint.Permission} for the record's company (ICallerAccess.CoversCompanyAsync; null: all companies). {(first.Body.Length > 200 ? first.Body[..200] : first.Body)}";
    }

    private static string Title(string body) => TitleOf().Match(body).Groups[1].Value;

    [GeneratedRegex("\"title\":\"([^\"]*)\"", RegexOptions.CultureInvariant)]
    private static partial Regex TitleOf();

    [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.CultureInvariant)]
    private static partial Regex Id();
}
