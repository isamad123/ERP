using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Host.Api;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>What an endpoint does with a record, judged from its HTTP method and route (S1.04).</summary>
public enum EndpointKind
{
    Unclassified,
    List,
    Get,
    Create,
    Update,
    Delete,

    /// <summary>Anonymous sign-in step (S1.05): the customer comes from the host; A's credentials and tokens must fail on B.</summary>
    IdentityAnonymous,

    /// <summary>Acts only on the signed-in user (S1.05): B's session never sees or changes A's sessions or devices.</summary>
    IdentitySelf,

    /// <summary>Administrator action on <c>/api/iam/users/{id}/...</c> (S1.05): A's user id on B's host is 404.</summary>
    IdentityUserAction,

    /// <summary>Access-control create (S1.06): a body naming A's ids is refused on B's host and creates nothing in A.</summary>
    AccessCreate,

    /// <summary>Access-control action on a record's route (S1.06): A's id on B's host is 404.</summary>
    AccessRecordAction,

    /// <summary>Access-control query (S1.06): a query string naming A's ids is 404 or returns nothing of A's.</summary>
    AccessQuery,

    /// <summary>Access-control catalogue (S1.06): B's catalogue never shows A's roles.</summary>
    AccessCatalog,

    /// <summary>One decision about several of A's requests (G28, approving gifts together): B's answer refuses each as not found.</summary>
    AccessBulk,

    /// <summary>Audit search or list (S1.07): filters naming A's ids return nothing of A's.</summary>
    AuditQuery,

    /// <summary>One record's audit history (S1.07): A's record id on B's host is 404.</summary>
    AuditRecord,

    /// <summary>The signed-in user's own sign-ins (S1.07): B's session never sees A's.</summary>
    AuditSelf,

    /// <summary>Chain check (S1.07): checks only the bound customer's chain.</summary>
    AuditVerify,

    /// <summary>Numbering scheme create (S1.08): a body naming A's company is refused on B's host and creates nothing in A.</summary>
    NumberingCreate,

    /// <summary>Action on a numbering scheme's route (S1.08): A's scheme id on B's host is 404.</summary>
    NumberingRecordAction,

    /// <summary>Registered document types (S1.08): B's list shows nothing of A's, even when the query names A's company.</summary>
    NumberingCatalog,

    /// <summary>Void report (S1.08): A's scheme named in the query string on B's host is 404.</summary>
    NumberingQuery,

    /// <summary>Settings or flags read (S1.09a): a query naming A's company, role or user answers B's data only.</summary>
    SettingsRead,

    /// <summary>Settings or flags change (S1.09a): a body or route naming A's company, group or history row is refused on B's host.</summary>
    SettingsWrite,

    /// <summary>Change of the signed-in user's own value (S1.09a): B's session never changes anything of A's.</summary>
    SettingsSelf,

    /// <summary>Licence read (S1.09b: capabilities, licence page, usage): B's answer shows B's licence and usage only.</summary>
    Licence,

    /// <summary>Workflow list (S1.10a: document types, routes, inbox): B's answer shows nothing of A's.</summary>
    WorkflowCatalog,

    /// <summary>Workflow action on a route, version, task or request id (S1.10a): A's id on B's host is 404.</summary>
    WorkflowRecordAction,

    /// <summary>Workflow create naming A's people (S1.10b delegations): refused on B's host (A's ids are unknown there), nothing written.</summary>
    WorkflowCreate,

    /// <summary>Workflow bulk action on A's task ids (S1.10b bulk approval): B's answer refuses each as not found.</summary>
    WorkflowBulk,

    /// <summary>Job-centre list or health numbers (S1.11a): B's answer shows nothing of A's.</summary>
    JobCatalog,

    /// <summary>Job-centre action on a job or run id (S1.11a): A's id on B's host is 404.</summary>
    JobRecordAction,

    /// <summary>Notification list, preference or administration call of the bound customer (S1.11b1): B's answer shows nothing of A's.</summary>
    NotificationCatalog,

    /// <summary>Notification action on an item or rule id (S1.11b1): A's id on B's host is 404.</summary>
    NotificationRecordAction,

    /// <summary>HR create (S1.20a): B's create writes nothing in A and answers nothing of A's.</summary>
    HrmCreate,

    /// <summary>HR action on a record's route (S1.20a: persons, their sections, review cases): A's id on B's host is 404.</summary>
    HrmRecordAction,

    /// <summary>HR list or catalogue of the bound customer (S1.20a): B's answer shows nothing of A's.</summary>
    HrmCatalog,

    /// <summary>The readiness checklist of the bound customer (S1.18a): B's answer for A's company is 404 and shows nothing of A's.</summary>
    SetupCatalog,

    /// <summary>A tick, skip, re-open or go-live naming a company (S1.18a): A's company on B's host is 404 and nothing changes in A.</summary>
    SetupAction,

    /// <summary>The pack manager of the bound customer (S1.23b): B's answer is B's own and shows nothing of A's.</summary>
    PackCatalog,

    /// <summary>The objects of one installed pack by pack id (S1.23b): B's answer is B's own and shows nothing of A's.</summary>
    PackQuery,

    /// <summary>Install or upgrade by pack id (S1.23b): B's call acts on B only; nothing changes in A.</summary>
    PackAction,

    /// <summary>"Take the pack value" of a pack item (S1.23b): A's item on B's host is 404 and nothing changes in A.</summary>
    PackRecordAction,

    /// <summary>A sign-in step of the vendor platform console (S1.17a): unreachable on customer hosts; a customer's token or login never signs in.</summary>
    PlatformAnonymous,

    /// <summary>A signed-in platform console endpoint (S1.17a): unreachable on customer hosts, refuses customer tokens on the console host.</summary>
    PlatformSigned,

    /// <summary>
    /// A public control-plane endpoint (S1.65b, R-850): anonymous on the console host names only (404 with no body on every customer host); probed by
    /// <see cref="PlatformProbe"/>: it gives a customer's host name for its code and nothing of the customer's data, and changes no customer database.
    /// </summary>
    PlatformPublic,

    /// <summary>
    /// An endpoint of the vendor's push relay (S1.77a, R-770): anonymous at the token level on the console host names only (404 with no body on every customer
    /// host), authenticated by the installation key's signature; probed by <see cref="PlatformProbe"/>: a customer's token or none gets the relay's own
    /// refusal and no customer database changes.
    /// </summary>
    PlatformRelay,

    /// <summary>A sync endpoint of phones or the sync health (S1.61b): probed by <see cref="SyncProbe"/>; B's phone never reaches A's receipts, uploads or tokens.</summary>
    Sync,

    /// <summary>
    /// A public careers endpoint (slice S1.66a, D-02): anonymous on the customer's own host; A's posting ids, form tokens, candidate sessions and application ids are
    /// refused on B's host (404, 400 or 401) and nothing of A's is answered or changed.
    /// </summary>
    CareersPublic,

    /// <summary>
    /// A public anonymous-report endpoint (slice S1.72b, D-02, finding 5): anonymous on the customer's own host; A's case types, form tokens and report codes are refused on
    /// B's host (400 or 404), nothing of A's is answered or changed, and no address is recorded. Probed by <see cref="RelationsPublicProbe"/>.
    /// </summary>
    RelationsPublic,
}

/// <summary>One API endpoint as the API host maps it: method, route and the table it serves.</summary>
public sealed record ApiEndpoint(string Method, string Pattern, string? Resource, bool Anonymous, string? IdentityKind = null, string? AccessKind = null, string? AuditKind = null, string? NumberingKind = null, string? SettingsKind = null, string? LicenceKind = null, string? WorkflowKind = null, string? JobKind = null, string? NotificationKind = null, string? HrmKind = null, string? SetupKind = null, string? PackKind = null, string? PlatformKind = null, string? PlatformPermission = null, string? SyncKind = null, string? Permission = null, string? MobileCommand = null, string? DeviceGate = null, bool Generated = false, string? HrmPermission = null, bool CustomerWide = false)
{
    private const string IdSegment = "/{id:guid}";

    /// <summary>Stable key, also the xUnit theory argument: "GET /api/org/companies/{id:guid}".</summary>
    public string Key => Method + " " + Pattern;

    /// <summary>The collection route without the trailing id segment.</summary>
    public string BasePath => (Pattern.EndsWith(IdSegment, StringComparison.Ordinal) ? Pattern[..^IdSegment.Length] : Pattern).TrimEnd('/');

    public EndpointKind Kind
    {
        get
        {
            if (SyncKind is "device" or "catalog")
            {
                return EndpointKind.Sync; // S1.61b
            }

            switch (PlatformKind)
            {
                case "anonymous": return EndpointKind.PlatformAnonymous;
                case "public": return EndpointKind.PlatformPublic;
                case "relay": return EndpointKind.PlatformRelay;
                case "self" or "action": return EndpointKind.PlatformSigned;
                case not null: return EndpointKind.Unclassified;
            }

            switch (HrmKind)
            {
                case "create": return EndpointKind.HrmCreate;
                case "record_action": return EndpointKind.HrmRecordAction;
                case "catalog": return EndpointKind.HrmCatalog;
                case "public": return EndpointKind.CareersPublic;
                case "relations_public": return EndpointKind.RelationsPublic;
                case not null: return EndpointKind.Unclassified;
            }

            switch (NotificationKind)
            {
                case "catalog" or "own_catalog": return EndpointKind.NotificationCatalog;
                case "record_action": return EndpointKind.NotificationRecordAction;
                case not null: return EndpointKind.Unclassified;
            }

            switch (JobKind)
            {
                case "catalog": return EndpointKind.JobCatalog;
                case "record_action": return EndpointKind.JobRecordAction;
                case not null: return EndpointKind.Unclassified;
            }

            switch (WorkflowKind)
            {
                case "catalog": return EndpointKind.WorkflowCatalog;
                case "record_action": return EndpointKind.WorkflowRecordAction;
                case "create": return EndpointKind.WorkflowCreate;
                case "bulk": return EndpointKind.WorkflowBulk;
                case not null: return EndpointKind.Unclassified;
            }

            if (LicenceKind is not null)
            {
                return LicenceKind is "capabilities" or "licence" or "usage" or "version" or "upload" or "diagnostics" ? EndpointKind.Licence : EndpointKind.Unclassified;
            }

            switch (SettingsKind)
            {
                case "read": return EndpointKind.SettingsRead;
                case "write": return EndpointKind.SettingsWrite;
                case "self": return EndpointKind.SettingsSelf;
                case not null: return EndpointKind.Unclassified;
            }

            switch (PackKind)
            {
                case "catalog": return EndpointKind.PackCatalog;
                case "query": return EndpointKind.PackQuery;
                case "action": return EndpointKind.PackAction;
                case "record_action": return EndpointKind.PackRecordAction;
                case not null: return EndpointKind.Unclassified;
            }

            switch (SetupKind)
            {
                case "catalog": return EndpointKind.SetupCatalog;
                case "action": return EndpointKind.SetupAction;
                case not null: return EndpointKind.Unclassified;
            }

            switch (NumberingKind)
            {
                case "create": return EndpointKind.NumberingCreate;
                case "record_action": return EndpointKind.NumberingRecordAction;
                case "catalog": return EndpointKind.NumberingCatalog;
                case "query": return EndpointKind.NumberingQuery;
                case not null: return EndpointKind.Unclassified;
            }

            switch (AuditKind)
            {
                case "query": return EndpointKind.AuditQuery;
                case "record": return EndpointKind.AuditRecord;
                case "self": return EndpointKind.AuditSelf;
                case "verify": return EndpointKind.AuditVerify;
                case not null: return EndpointKind.Unclassified;
            }

            switch (AccessKind)
            {
                case "create": return EndpointKind.AccessCreate;
                case "record_action": return EndpointKind.AccessRecordAction;
                case "query": return EndpointKind.AccessQuery;
                case "catalog": return EndpointKind.AccessCatalog;
                case "bulk": return EndpointKind.AccessBulk;
                case not null: return EndpointKind.Unclassified;
            }

            switch (IdentityKind)
            {
                case "anonymous": return EndpointKind.IdentityAnonymous;
                case "self": return EndpointKind.IdentitySelf;
                case "user_action": return EndpointKind.IdentityUserAction;
                case not null: return EndpointKind.Unclassified;
            }

            var byId = Pattern.EndsWith(IdSegment, StringComparison.Ordinal) && Pattern.IndexOf('{', StringComparison.Ordinal) == Pattern.Length - IdSegment.Length + 1;
            var hasParameter = Pattern.Contains('{', StringComparison.Ordinal);
            return (Method, byId, hasParameter) switch
            {
                ("GET", false, false) => EndpointKind.List,
                ("GET", true, _) => EndpointKind.Get,
                ("POST", false, false) => EndpointKind.Create,
                ("PUT", true, _) => EndpointKind.Update,
                ("DELETE", true, _) => EndpointKind.Delete,
                _ => EndpointKind.Unclassified,
            };
        }
    }

    public override string ToString() => Key;
}

/// <summary>
/// Every endpoint of the API host, read from the endpoint metadata of the real pipeline (S1.04 build item 1). New
/// endpoints join the isolation suite automatically; one that cannot be probed fails the suite instead of being skipped.
/// </summary>
public static class EndpointInventory
{
    /// <summary>
    /// Endpoints that need no login and serve no customer data, so there is nothing to cross. Adding to this list is a
    /// security decision: it needs the product owner's approval and a note in the slice report.
    /// </summary>
    /// <remarks>
    /// S1.74a-r1 (FR-KRN-TEN-08, R-1254, listed in the slice report): the custom-domain check answers a pending domain's random token as itself and 404 otherwise;
    /// it names no customer and changes nothing (<c>TenantDomainTests</c>).
    /// </remarks>
    public static readonly IReadOnlySet<string> TenantFree = new HashSet<string>(StringComparer.Ordinal) { "* /health", "GET /.well-known/erp-domain/{token}" };

    /// <summary>
    /// Sign-in steps that answer without a login (slice S1.05). They are customer endpoints: the customer comes from the
    /// host, and the suite probes each with customer A's credentials and tokens on B's host. Reviewed list: a new
    /// anonymous endpoint fails the suite until it is added here (security decision, noted in the slice report).
    /// </summary>
    public static readonly IReadOnlySet<string> AnonymousSignIn = new HashSet<string>(StringComparer.Ordinal)
    {
        "POST /api/iam/auth/sign-in",
        "POST /api/iam/auth/mfa",
        "POST /api/iam/auth/password-change",
        "POST /api/iam/auth/mfa-enrolment",
        "POST /api/iam/auth/mfa-enrolment/confirm",
        "POST /api/iam/auth/refresh",
        "POST /api/iam/auth/activate",

        // Slice S1.74a (FR-KRN-IAM-05, R-1261): the OAuth client-credentials token; the client id and secret are the login, the customer comes from the host.
        "POST /api/iam/oauth/token",

        // Slice S1.11b2 (security review, plan points P9 and P11): forgot password answers the same for any login; the
        // reset needs the e-mailed single-use token; the e-mail code needs a valid second-factor challenge.
        "POST /api/iam/auth/password/forgot",
        "POST /api/iam/auth/password/reset",
        "POST /api/iam/auth/mfa/email-code",

        // Slice S1.15a (FR-ADM-SEC-08, S1.15 ruling Q3): the sign-in page needs the customer's logo, product name, banner and
        // terms before anyone is known. They answer from the host's customer only and carry no other data. Security decision of
        // the product owner (CR-071), noted in the slice report.
        "GET /api/kernel/branding",
        "GET /api/kernel/branding/logo",

        // Slice S1.61a (Build item 4, FR-HRM-MOB-28, OFF-12): a revoked phone confirms that it erased the app's data; its session has ended, so it proves
        // itself with that session's refresh token only. Security decision noted in the slice report (R-633).
        "POST /api/iam/auth/device-wipe",
    };

    /// <summary>
    /// Sign-in steps of the vendor platform console (slice S1.17a, ruling Q1). They answer without a login on the console host
    /// names only, never on a customer's host; the suite probes each from both. Reviewed list: a new anonymous platform endpoint
    /// fails the suite until it is added here (security decision, noted in the slice report).
    /// </summary>
    public static readonly IReadOnlySet<string> PlatformAnonymous = new HashSet<string>(StringComparer.Ordinal)
    {
        "POST /api/platform/auth/sign-in",
        "POST /api/platform/auth/mfa",
        "POST /api/platform/auth/refresh",
        "POST /api/platform/auth/activation",
        "POST /api/platform/auth/activation/complete",
    };

    /// <summary>
    /// The public control-plane endpoints (slice S1.65b Build item 6, R-850): the phone's company-code lookup, anonymous on the console host names only, limited per
    /// address and per host, one identical answer for unknown, inactive and malformed codes. Reviewed list: a new public control-plane endpoint fails the suite until
    /// it is added here (security decision, noted in the slice report and the fresh review docs/reviews/S1.65-review.md).
    /// </summary>
    public static readonly IReadOnlySet<string> PlatformPublic = new HashSet<string>(StringComparer.Ordinal)
    {
        "GET /api/public/tenant-endpoint",
    };

    /// <summary>
    /// The push relay's endpoints (slice S1.77a Build item 1, R-770): on the console host names only, no login, every request signed by a registered installation
    /// key (time, one-use nonce, body hash). Reviewed list: a new relay endpoint fails the suite until it is added here (security decision, noted in the slice report
    /// and the fresh review docs/reviews/S1.77-review.md).
    /// </summary>
    public static readonly IReadOnlySet<string> PlatformRelay = new HashSet<string>(StringComparer.Ordinal)
    {
        "POST /api/push-relay/send",
        "POST /api/push-relay/installations",
        // S1.74a2 (FR-KRN-ENT-11, R-1378): the licence service, signed by the same installation key; reviewed in docs/reviews/S1.74-review.md part a2.
        "POST /api/licence-service/activation",
        "POST /api/licence-service/usage",
    };

    /// <summary>
    /// The public careers page of a customer (slice S1.66a, Build items 3 to 5; finding 3 of the slice, approved by the product owner 2026-12-12, CR-132). They answer
    /// without a login on the customer's own host (the customer comes from the host name only, D-02), take no tenant, company or user id, only a posting's random public
    /// id, pass the careers gate (switch, notice, call limits per address and per customer) and are probed by <see cref="CareersProbe"/>. Reviewed list: a new public
    /// endpoint fails the suite until it is added here (security decision, noted in the slice report and the fresh review docs/reviews/S1.66-review.md).
    /// </summary>
    public static readonly IReadOnlySet<string> CareersPublic = new HashSet<string>(StringComparer.Ordinal)
    {
        "GET /api/public/careers",
        "GET /api/public/careers/postings",
        "GET /api/public/careers/postings/{publicId}",
        "GET /api/public/careers/postings/{publicId}/form",
        "POST /api/public/careers/codes",
        "POST /api/public/careers/postings/{publicId}/applications",
        "POST /api/public/careers/session",
        "DELETE /api/public/careers/session",
        "GET /api/public/careers/me",
        "POST /api/public/careers/me/applications/{id:guid}/withdraw",
        "POST /api/public/careers/me/talent-pool",
        // S1.66c (CR-160): the offer page (single-use link and e-mailed code), reference-check consent, a copy of the candidate's own data and erasure on their request.
        "GET /api/public/careers/offers/{token}",
        "POST /api/public/careers/offers/{token}/code",
        "POST /api/public/careers/offers/{token}/decision",
        // S1.66d (CR-167): the terms and amounts behind the code, and the posting feed for job boards.
        "POST /api/public/careers/offers/{token}/read",
        "GET /api/public/careers/feed",
        "POST /api/public/careers/me/reference-consent",
        "GET /api/public/careers/me/data",
        "POST /api/public/careers/me/erasure",
        // S1.73a (CR-149, R-957; FR-HRM-EMP-14): the public ID card check, probed by CareersProbe.RunIdCardAsync (one word answer, no personal data, closed until its limits are set).
        "GET /api/public/id-cards/{reference}",
    };

    /// <summary>
    /// The public anonymous-report page of a customer (slice S1.72b Build item 10, finding 5; CR-166; threat model docs/security/employee-relations-threat-model.md). They
    /// answer without a login on the customer's own host, run as the system whatever token is sent, take no tenant, company or user id (only a case type's id, a form token
    /// and a report code in the body), record no client address, pass the report gate (switch, notice, call limits per address and per customer) and are probed by
    /// <see cref="RelationsPublicProbe"/>. Reviewed list: a new public endpoint fails the suite until it is added here (security decision, noted in the slice report and the
    /// fresh review docs/reviews/S1.72-review.md part b).
    /// </summary>
    public static readonly IReadOnlySet<string> RelationsPublic = new HashSet<string>(StringComparer.Ordinal)
    {
        "GET /api/public/relations",
        "POST /api/public/relations/reports",
        "POST /api/public/relations/reports/status",
        "POST /api/public/relations/reports/messages",
    };

    private static readonly Lazy<IReadOnlyList<ApiEndpoint>> Discovered = new(DiscoverFromHost);

    /// <summary>The endpoints of <see cref="ApiHost"/> as built for production (not started, no database needed).</summary>
    public static IReadOnlyList<ApiEndpoint> All => Discovered.Value;

    /// <summary>xUnit theory rows: one per endpoint that needs a customer.</summary>
    public static TheoryData<string> CustomerEndpoints()
    {
        var data = new TheoryData<string>();
        foreach (var endpoint in All.Where(e => !TenantFree.Contains(e.Key)))
        {
            data.Add(endpoint.Key);
        }

        return data;
    }

    public static ApiEndpoint Find(string key) => All.Single(e => e.Key == key);

    /// <summary>Reads the endpoints of a built host.</summary>
    public static IReadOnlyList<ApiEndpoint> Read(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var list = new List<ApiEndpoint>();
        foreach (var endpoint in ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>())
        {
            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
            var access = endpoint.Metadata.GetMetadata<AccessEndpointMetadata>();
            var audit = endpoint.Metadata.GetMetadata<AuditEndpointMetadata>();
            var numbering = endpoint.Metadata.GetMetadata<NumberingEndpointMetadata>();
            var settings = endpoint.Metadata.GetMetadata<SettingsEndpointMetadata>();
            var licence = endpoint.Metadata.GetMetadata<LicenceEndpointMetadata>();
            var workflow = endpoint.Metadata.GetMetadata<WorkflowEndpointMetadata>();
            var job = endpoint.Metadata.GetMetadata<JobEndpointMetadata>();
            var notification = endpoint.Metadata.GetMetadata<NotificationEndpointMetadata>();
            var hrm = endpoint.Metadata.GetMetadata<Erp.Hrm.Contracts.HrmEndpointMetadata>();
            var setup = endpoint.Metadata.GetMetadata<SetupEndpointMetadata>();
            var pack = endpoint.Metadata.GetMetadata<PackEndpointMetadata>();
            var platform = endpoint.Metadata.GetMetadata<PlatformEndpointMetadata>();
            var sync = endpoint.Metadata.GetMetadata<Erp.Kernel.Contracts.Sync.SyncEndpointMetadata>(); // S1.61b
            var resource = endpoint.Metadata.GetMetadata<GeneratedEndpointMetadata>()?.Resource ?? access?.Resource ?? audit?.Resource ?? numbering?.Resource ?? settings?.Resource ?? workflow?.Resource ?? job?.Resource ?? notification?.Resource ?? hrm?.Resource ?? setup?.Resource ?? pack?.Resource
                ?? (licence is null ? null : "cp.entitlements") ?? (platform is null ? null : "cp.platform_users") ?? (sync is null ? null : "itg.client_actions");
            var identity = endpoint.Metadata.GetMetadata<IdentityEndpointMetadata>()?.Kind;
            var permission = endpoint.Metadata.GetMetadata<GeneratedEndpointMetadata>()?.Permission ?? access?.Permission ?? audit?.Permission ?? numbering?.Permission ?? settings?.Permission ?? licence?.Permission
                ?? workflow?.Permission ?? job?.Permission ?? notification?.Permission ?? hrm?.Permission ?? setup?.Permission ?? pack?.Permission ?? platform?.Permission ?? sync?.Permission
                ?? endpoint.Metadata.GetMetadata<IdentityEndpointMetadata>()?.Permission; // S1.76b: read by the mobile endpoint review only
            var anonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null || endpoint.Metadata.GetMetadata<IAuthorizeData>() is null;
            foreach (var method in methods is { Count: > 0 } ? methods : ["*"])
            {
                list.Add(new ApiEndpoint(method, "/" + endpoint.RoutePattern.RawText!.TrimStart('/'), resource, anonymous, identity, access?.Kind, audit?.Kind, numbering?.Kind, settings?.Kind, licence?.Kind, workflow?.Kind, job?.Kind, notification?.Kind, hrm?.Kind, setup?.Kind, pack?.Kind, platform?.Kind, platform?.Permission, sync?.Kind, permission,
                    endpoint.Metadata.GetMetadata<Erp.Kernel.Contracts.Sync.MobileCommandMetadata>()?.Command,
                    endpoint.Metadata.GetMetadata<Erp.Kernel.Contracts.Identity.DeviceGateMetadata>()?.FunctionCode, endpoint.Metadata.GetMetadata<GeneratedEndpointMetadata>() is not null, hrm?.Permission, endpoint.Metadata.GetMetadata<CustomerWideMetadata>() is not null)); // S1.76b: read by the pay gate test only
            }
        }

        return [.. list.OrderBy(e => e.Pattern, StringComparer.Ordinal).ThenBy(e => e.Method, StringComparer.Ordinal)];
    }

    private static IReadOnlyList<ApiEndpoint> DiscoverFromHost()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration["ConnectionStrings:ControlPlane"] = "Host=discovery.invalid;Database=unused";
        builder.Configuration["Auth:Issuer"] = "https://discovery.invalid";
        builder.Configuration["Auth:Audience"] = "discovery";
        var secrets = new SigningKeyOnly();
        TokenSigningKeys.EnsureAsync(secrets, "discovery", CancellationToken.None).GetAwaiter().GetResult();
        var app = ApiHost.Build(builder, secrets);
        return Read(app);
    }

    /// <summary>
    /// Discovery never opens a database. The host only reads its token signing key at start-up (S1.05), so this store
    /// holds a throw-away key in memory and nothing else.
    /// </summary>
    private sealed class SigningKeyOnly : ISecretStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public Task<string?> GetAsync(string reference, CancellationToken cancellationToken) =>
            reference.StartsWith("platform/token-signing/", StringComparison.Ordinal)
                ? Task.FromResult(_values.GetValueOrDefault(reference))
                : throw new InvalidOperationException("not used during discovery");

        public Task PutAsync(string reference, string value, CancellationToken cancellationToken)
        {
            _values[reference] = value;
            return Task.CompletedTask;
        }
    }
}
