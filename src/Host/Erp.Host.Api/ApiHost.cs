using Erp.Kernel.Application.Texts;
using System.Security.Cryptography;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Time;
using Erp.Hrm.Api.Generated;
using Erp.Hrm.Api.Employments;
using Erp.Hrm.Api.Attendance;
using Erp.Hrm.Infrastructure.Attendance;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Letters;
using Erp.Hrm.Infrastructure.SelfService;
using Erp.Hrm.Infrastructure.Separations;
using Erp.Hrm.Infrastructure.Publications;
using Erp.Hrm.Infrastructure.Checklists;
using Erp.Hrm.Infrastructure.Compliance;
using Erp.Hrm.Api.Forms;
using Erp.Hrm.Api.Payroll;
using Erp.Hrm.Api.People;
using Erp.Hrm.Api.Positions;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Employments.IdCards;
using Erp.Hrm.Infrastructure.People;
using Erp.Hrm.Infrastructure.Positions;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Hrm.Api.Policies;
using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Api.ControlPlane.Tenancy;
using Erp.Kernel.Api.Generated;
using Erp.Kernel.Api.Itg;
using Erp.Kernel.Infrastructure.Itg;
using Erp.Kernel.Infrastructure.Itg.Journal;
using Erp.Kernel.Infrastructure.Itg.Portable;
using Erp.Kernel.Infrastructure.Itg.Connectors;
using Erp.Kernel.Infrastructure.Itg.FileExchange;
using Erp.Kernel.Infrastructure.Itg.ReportSchedules;
using Erp.Kernel.Infrastructure.Itg.Webhooks;
using Erp.Kernel.Api.Access;
using Erp.Kernel.Api.Metadata;
using Erp.Kernel.Api.Texts;
using Erp.Kernel.Infrastructure.Texts;
using Erp.Kernel.Api.Setup;
using Erp.Kernel.Api.Org;
using Erp.Kernel.Application.Org;
using Erp.Kernel.Infrastructure.Org;
using Erp.Kernel.Api.Audit;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Api.Identity;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Api.Numbering;
using Erp.Kernel.Application.Numbering;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Infrastructure.Numbering;
using Erp.Kernel.Api.Settings;
using Erp.Kernel.Api.Jobs;
using Erp.Kernel.Api.Documents;
using Erp.Kernel.Api.Notifications;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Api.Drafts;
using Erp.Kernel.Api.Views;
using Erp.Kernel.Api.Workflow;
using Erp.Kernel.Infrastructure.Jobs;
using Erp.Kernel.Infrastructure.Notifications;
using Erp.Kernel.Infrastructure.Workflow;
using Erp.Kernel.Api.Entitlements;
using Erp.Kernel.Contracts.Entitlements;
using Erp.Kernel.Application.Settings;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Infrastructure.Settings;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Application.Audit;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Secrets;
using Erp.Kernel.Infrastructure.Entitlements;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Generated;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

using Erp.Kernel.Api;

namespace Erp.Host.Api;

/// <summary>
/// Composition of the API host (S1.03): tenant resolution by host name, token checks, per-customer DbContexts and the
/// generated endpoints. Used by Program and by the integration tests, so tests exercise the real pipeline.
/// </summary>
public static partial class ApiHost
{
    /// <summary>
    /// Settings read: <c>ConnectionStrings:ControlPlane</c>; <c>ERP_SECRETS_FILE</c>, <c>ERP_SECRETS_KEY</c>;
    /// <c>Auth:Issuer</c>, <c>Auth:Audience</c>, <c>Auth:SigningPublicKeys</c> (PEM, ECDSA P-256);
    /// <c>Tenancy:StatementTimeoutSeconds</c>, <c>Tenancy:HostCacheSeconds</c>, <c>Tenancy:MaxPoolSizePerTenant</c>;
    /// <c>Settings:RefreshMilliseconds</c> (how often a host checks for settings changes, slice S1.09a);
    /// <c>Web:Root</c> (the web application's build folder, slice S1.12a).
    /// <paramref name="overrides"/> runs last (tests replace the permission checker and data scopes there).
    /// </summary>
    public static WebApplication Build(WebApplicationBuilder builder, ISecretStore? secrets = null, Action<IServiceCollection>? overrides = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var config = builder.Configuration;
        var options = new ControlPlaneOptions
        {
            ConnectionString = config.GetConnectionString("ControlPlane") ?? throw new InvalidOperationException("ConnectionStrings:ControlPlane is not set."),
            StatementTimeoutSeconds = config.GetValue("Tenancy:StatementTimeoutSeconds", 30),
            HostCacheSeconds = config.GetValue("Tenancy:HostCacheSeconds", 30),
            MaxPoolSizePerTenant = config.GetValue("Tenancy:MaxPoolSizePerTenant", 20),
            DeploymentMode = DeploymentModes.FromSetting(config["Deployment:Mode"]), // S1.74a-r1 (R-1253)
        };
        var services = builder.Services;
        services.AddSingleton<IClock, SystemClock>();
        services.AddHealthChecks();
        services.AddHttpContextAccessor();
        ISecretStore secretStore = new HostSecretStore(secrets ?? EncryptedFileSecretStore.FromSettings(config["ERP_SECRETS_FILE"], config["ERP_SECRETS_KEY"])); // X2 (R-3340)
        services.AddErpTenancy(options, secretStore);
        // Audit (S1.07): every EF save writes its change-log entries in the same transaction; one correlation id per request.
        services.AddKernelAudit([.. KernelAuditCatalog.All, .. HrmAuditCatalog.All]);
        services.AddScoped<IAuditContext, HttpAuditContext>();
        services.AddScoped<IAuditQueryService, AuditQueryService>();
        services.AddScoped<IAuditVerifier, AuditVerifier>();
        services.AddDbContext<KernelDbContext>((sp, o) => o.UseNpgsql(sp.GetRequiredService<ITenantConnectionProvider>().DataSource).AddInterceptors(sp.GetRequiredService<Erp.Kernel.Infrastructure.Access.HiddenPayInterceptor>()).UseErpAudit(sp) // R-3190: before the audit opens its transaction
            .AddInterceptors(sp.GetRequiredService<CompanyLimitInterceptor>(), sp.GetRequiredService<OrgUnitUseInterceptor>(), sp.GetRequiredService<Erp.Kernel.Infrastructure.Access.AccountChangeInterceptor>())); // the company limit, after the audit interceptor (S1.09b)
        services.AddDbContext<HrmDbContext>((sp, o) => o.UseNpgsql(sp.GetRequiredService<ITenantConnectionProvider>().DataSource).AddInterceptors(sp.GetRequiredService<Erp.Kernel.Infrastructure.Access.HiddenPayInterceptor>()).UseErpAudit(sp)); // R-3190
        services.AddKernelGeneratedRepositories().AddHrmGeneratedRepositories();
        services.AddKernelImportEngine().AddKernelImportWriters();
        services.AddKernelExportEngine().AddKernelExportReaders().AddHrmExportReaders().AddKernelJournals(); // S1.16b, S1.45
        services.AddKernelWebhooks(); // S1.74b: the webhook manager
        services.AddKernelReportSchedules(); // S1.74b2: scheduled report delivery
        services.AddKernelPortableExport(); // S1.74b2 (FR-ADM-DAT-09)
        services.AddKernelFileExchange(config).AddKernelConnectors(); // S1.74d (FR-KRN-INT-06, FR-ADM-INT-03)
        services.AddKernelApiClients(); // S1.27c: API clients, key authentication, rate limits and usage
        services.AddScoped<Erp.Kernel.Contracts.Access.ApiClientContext>();
        services.AddHostedService<ApiUsageFlushService>();
        services.AddScoped<ICurrentActor, ClaimsCurrentActor>();

        // Access control (S1.06): one engine decides permissions, data scopes and field access for every endpoint. The HR
        // module answers the team and department questions through the kernel's Contracts interface (Q3, D-10).
        services.AddKernelAccess();
        services.AddHrmAccess();
        services.AddHrmPeople(); // person services and the handler of held merges (S1.20a)
        services.AddHrmEmployeeImport(); // S1.21b: the import type hrm.employees (CR-123)
        // Employments (S1.20b): hire, events, as-of reads, user link; the approval of held events, the line-manager directory and
        // the active employee counters. The kernel's user directory answers whether a user may be linked (D-10).
        services.AddHrmEmployment().AddHrmEmploymentApi();
        // Positions (S1.22a): positions, strength exceptions and their approval, department-head and position approvers.
        services.AddHrmPositions().AddHrmPositionsApi();
        // Policies (S1.23a): types, policies, versions, assignment sets, the resolver and its view; the kernel answers unit subtrees and custom
        // field definitions through its Contracts (D-10).
        services.AddHrmPoliciesApi();
        services.AddScoped<Erp.Kernel.Contracts.Org.IOrgStructure, Erp.Kernel.Infrastructure.Org.OrgStructure>();
        services.AddScoped<Erp.Kernel.Contracts.Org.IHolidayCalendars, Erp.Kernel.Infrastructure.Org.HolidayCalendars>(); // S1.28b: holidays for HR (D-10)
        services.AddSingleton<Erp.Kernel.Contracts.Geo.IGeoService, Erp.Kernel.Application.Geo.GeoService>(); // S1.64a: distances and boundaries in the application (D-36)
        services.AddScoped<Erp.Kernel.Contracts.Metadata.ICustomFieldCatalog, Erp.Kernel.Infrastructure.Metadata.CustomFieldCatalog>();
        services.AddScoped<Erp.Kernel.Contracts.Metadata.IOptionListReader, Erp.Kernel.Infrastructure.Metadata.OptionListReader>(); // CR-122
        services.AddHrmAttendance().AddHrmAttendanceApi().AddHrmRostering(); // S1.27a attendance capture, S1.28a shifts and rosters
        services.AddHrmDocuments(); // S1.24a employee document vault
        services.AddHrmLetters(); // S1.24b letters
        services.AddHrmIdCards(); // S1.73a ID cards (FR-HRM-EMP-14)
        services.AddHrmSelfService(); // S1.26a employee portal
        services.AddHrmPublications(); // S1.24c policy publications
        services.AddHrmChecklists(); // S1.25a checklist templates, checklists and tasks
        services.AddHrmCompliance(); // S1.46a compliance calendar, return templates and registers
        services.AddHrmSeparations(); // S1.25b separations, probation outcome, clearance contract
        Erp.Hrm.Infrastructure.Recruitment.RecruitmentServices.AddHrmRecruitment(services); // S1.66a requisitions, postings, candidates, the public careers page
        Erp.Hrm.Infrastructure.Attendance.Sites.SiteServices.AddHrmSites(services); // S1.64a attendance sites, geo-fences, applicability, the temporary-site approval
        Erp.Hrm.Infrastructure.Tasks.TaskServices.AddHrmTasks(services); // S1.67a field tasks, their review, files and field-duty assignments (mode D)
        Erp.Hrm.Infrastructure.Trails.TrailServices.AddHrmTrails(services); // S1.81b work-time trails: assignments, notice, points, views, export, the switch's guards
        Erp.Hrm.Infrastructure.Relations.CaseServices.AddHrmCases(services); // S1.72a employee-relations cases, their decision's end and files
        Erp.Hrm.Infrastructure.Relations.Helpdesk.HelpdeskServices.AddHrmHelpdesk(services); // S1.72c the HR helpdesk and the knowledge base
        Erp.Hrm.Infrastructure.Relations.Assets.AssetServices.AddHrmAssets(services); // S1.72d assets, resources and consumables
        services.AddScoped<Erp.Kernel.Contracts.Identity.IRoleDirectory, Erp.Kernel.Infrastructure.Identity.RoleDirectory>(); // S1.25a owners by role
        services.AddScoped<Erp.Kernel.Contracts.Identity.IUserDisabling, Erp.Kernel.Infrastructure.Identity.UserDisabling>(); // S1.25b the user is disabled at separation
        services.AddScoped<Erp.Kernel.Contracts.Identity.ILeaverAccess, Erp.Kernel.Infrastructure.Identity.LeaverAccess>(); // G24 the limited sign-in of a leaver
        services.AddSingleton<Erp.Kernel.Contracts.Workflow.IWorkflowDocumentTypeSource>(new WorkflowManifestSource(EmploymentServices.WorkflowManifest));
        services.AddSingleton(new NotificationManifestSource(EmploymentServices.NotificationManifest)); // S1.20c reminders
        services.AddScoped<Erp.Kernel.Contracts.Identity.IUserDirectory, Erp.Kernel.Infrastructure.Identity.UserDirectory>();
        services.AddSingleton(new ResourceCatalog([.. KernelResourceCatalog.All, .. HrmResourceCatalog.All, .. Erp.Hrm.Infrastructure.Access.HrmFieldResources.All], Erp.Hrm.Infrastructure.Access.HrmFieldResources.HandWritten));
        services.AddScoped<AccessAdministrationService>();
        services.AddScoped<IRoleService>(sp => sp.GetRequiredService<AccessAdministrationService>());
        services.AddScoped<IAssignmentService>(sp => sp.GetRequiredService<AccessAdministrationService>());
        services.AddSingleton<Erp.Kernel.Api.Access.HeldChangePermissions>();
        services.AddScoped<IMakerCheckerService>(sp => sp.GetRequiredService<AccessAdministrationService>());
        services.AddScoped<IAccessPreviewService>(sp => sp.GetRequiredService<AccessAdministrationService>());
        services.AddScoped<IUserConsoleService, UserConsoleService>();
        services.AddScoped<IOrganizationAdministration, OrganizationAdministrationService>(); // S1.14a: registrations, bank accounts, holiday years
        services.AddScoped<ICompanyRelationshipService, CompanyRelationshipService>(); // S1.74c: FR-KRN-ORG-07
        services.AddScoped<IFiscalCalendarService, FiscalCalendarService>(); // S1.74c: FR-KRN-ORG-05
        services.AddScoped<ICurrencyService, CurrencyService>(); // S1.74c: FR-KRN-LOC-04
        services.AddScoped<ITranslationService, TranslationService>(); // S1.74c: FR-KRN-LOC-05
        services.AddScoped<Erp.Kernel.Contracts.Documents.IPrintService, Erp.Kernel.Infrastructure.Documents.PrintService>(); // S1.74c: FR-KRN-DOC-09 to -11
        services.AddScoped<Erp.Kernel.Contracts.Documents.IDocumentDeliveries, Erp.Kernel.Infrastructure.Documents.DocumentDeliveryService>(); // S1.74c: FR-KRN-DOC-07
        services.AddScoped<Erp.Kernel.Contracts.Metadata.ICustomObjectService, Erp.Kernel.Infrastructure.Metadata.CustomObjectService>(); // S1.74c: FR-KRN-MET-10
        services.AddScoped<Erp.BuildingBlocks.Application.Audit.IRecordValueGate, Erp.Kernel.Infrastructure.Metadata.CustomRecordValueGate>();
        services.AddScoped<Erp.Kernel.Contracts.Metadata.IStatusModelAdministration, Erp.Kernel.Infrastructure.Metadata.StatusModelService>(); // S1.74c: FR-KRN-MET-30
        foreach (var table in KernelTranslatableTables.All.Concat(Erp.Hrm.Infrastructure.Persistence.HrmTranslatableTables.All))
        {
            services.AddSingleton(table);
        }
        services.AddScoped<IOrgUnitService, OrgUnitService>(); // S1.14b: hierarchy on a date, compare, move of a unit
        services.AddScoped<IAccessConsoleService, AccessConsoleService>();
        services.AddScoped<IAccessSettingsService>(sp => sp.GetRequiredService<AccessAdministrationService>());
        // Segregation of duties (S1.63c, CR-143): the rules' administration, findings and report; each module's shipped suggestions.
        services.AddScoped<ISodService>(sp => sp.GetRequiredService<AccessAdministrationService>());
        services.AddSingleton(new SodSuggestionSource(SodCatalog.KernelManifest));
        services.AddSingleton(new SodSuggestionSource(SodCatalog.Embedded(typeof(EmploymentServices).Assembly, "Erp.Hrm.Infrastructure.Access.sod-rules.json")));
        services.AddSingleton(new Erp.Kernel.Contracts.Access.SecondPersonPermissions([Erp.Hrm.Contracts.Attendance.LocationPermissions.MapExecutive, Erp.Hrm.Contracts.Tasks.TaskPermissions.MapExecutive])); // G35 (R-3948): the maps for senior management
        services.AddSingleton(sp => new SodCatalog(sp.GetServices<SodSuggestionSource>()));
        // S1.78b: each module's menu manifest, served to the web shell (GET /api/kernel/menu). The order here is the menu order.
        services.AddSingleton(new MenuSource(MenuCatalog.Embedded(typeof(SodCatalog).Assembly, "Erp.Kernel.Infrastructure.Access.menu.json")));
        services.AddSingleton(new MenuSource(MenuCatalog.Embedded(typeof(EmploymentServices).Assembly, "Erp.Hrm.Infrastructure.Access.menu.json")));
        services.AddSingleton(sp => new MenuCatalog(sp.GetServices<MenuSource>()));
        // Security administration (S1.74a, CR-164): alert rules (FR-ADM-SEC-03).
        services.AddScoped<ISecurityAlertRules, SecurityAlertService>();
        services.AddScoped<ISecurityDashboard, SecurityDashboardService>();
        services.AddScoped<IKeyStatus, KeyStatusService>();
        services.AddScoped<Erp.Kernel.Application.Access.IFieldKeyRotation, Erp.Kernel.Infrastructure.Access.FieldKeyRotationService>(); // S1.74a2 (FR-ADM-SEC-04, R-1380)
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddEnumerable(services,
            ServiceDescriptor.Scoped<Erp.Kernel.Contracts.Access.IHeldChangeHandler, Erp.Kernel.Infrastructure.Access.FieldKeyRotationHandler>());
        services.AddScoped<IAccessExplainer, AccessExplainer>();
        services.AddScoped<IRoleExport, RoleExportService>();
        services.AddScoped<IFieldClassifications, Erp.Kernel.Infrastructure.Settings.FieldClassificationService>();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddEnumerable(services, ServiceDescriptor.Scoped<Erp.Kernel.Contracts.Access.IHeldChangeHandler, Erp.Kernel.Infrastructure.Settings.FieldClassificationEndHandler>());

        // Identity (S1.05): the API trusts only tokens signed with the keys in the secret store (created by the migrator's
        // `migrate` command). Auth:SigningPublicKeys may add further public keys (the integration tests use one).
        var signing = TokenSigningKeys.LoadAsync(secretStore, CancellationToken.None).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException("No token signing key in the secret store. Run the migrator's `migrate` command first (docs/runbooks/tenant-operations.md).");
        var issuer = config["Auth:Issuer"] ?? throw new InvalidOperationException("Auth:Issuer is not set.");
        var audience = config["Auth:Audience"] ?? throw new InvalidOperationException("Auth:Audience is not set.");
        services.AddSingleton(signing);
        var tokenIssuer = new JwtAccessTokenIssuer(signing, issuer, audience);
        services.AddSingleton<IAccessTokenIssuer>(tokenIssuer);
        services.AddSingleton(tokenIssuer); // S1.74a: client-credentials tokens (FR-KRN-IAM-05)
        services.AddScoped<Erp.Kernel.Contracts.Access.IApiClientTokens, ApiClientTokenService>();
        services.AddSingleton(tokenIssuer); // S1.63b: also issues support tokens
        services.AddSingleton<IPasswordHasher, Argon2idPasswordHasher>();
        services.AddSingleton<Erp.Kernel.Contracts.Security.ISlowHashes, SlowHashes>(); // G21: the PIN of the shared check-in screen
        services.AddSingleton<FieldKeyCache>();
        services.AddScoped<IFieldEncryptorProvider, TenantFieldEncryptorProvider>();
        services.AddScoped<IAuthenticationService, AuthenticationService>();
        services.AddScoped<IIdentityEmailService, IdentityEmailService>();
        services.AddScoped<IAccountService, AccountService>();
        services.AddScoped<IUserAdministrationService, UserAdministrationService>();
        services.AddKernelDevices(); // S1.61a: device registry, device-bound sessions, step-up, mobile policy and the module gate
        Erp.Kernel.Infrastructure.Sync.SyncRegistration.AddKernelSync(services); // S1.61b: receipts, delta sync, chunked uploads, push tokens, sync health, phone rate limits
        Erp.Kernel.Infrastructure.Sync.SyncRegistration.AddPushProviders(services, config, secretStore); // S1.77a: the FCM adapter when Push:Provider is fcm (R-777)
        Erp.Kernel.Infrastructure.Sync.SyncRegistration.AddMobileManifest(services, "hrm", Erp.Hrm.Infrastructure.Attendance.Location.LocationServices.MobileManifest); // S1.64b: the phone punch command

        // Numbering (S1.08): one kernel service gives every document number; modules declare their document types.
        services.AddSingleton<IDocumentTypeSource, HrmNumberingTypes>();
        services.AddSingleton(sp => new DocumentTypeRegistry(sp.GetServices<IDocumentTypeSource>()));
        services.AddScoped<INumberAllocator, NumberAllocator>();
        services.AddScoped<INumberVoids, NumberVoids>();
        services.AddScoped<INumberingAdministration, NumberingAdministrationService>();

        // Settings and feature flags (S1.09a): one resolver over a per-host cache that follows cfg.config_versions, so a
        // change is in force on every host within about Settings:RefreshMilliseconds (default 1000, ruling Q13).
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new SettingsCacheOptions(TimeSpan.FromMilliseconds(config.GetValue("Settings:RefreshMilliseconds", 1000))));
        services.AddSingleton<SettingsCache>();
        services.AddScoped<Erp.Kernel.Application.Access.IFieldClassOverlaySource, Erp.Kernel.Infrastructure.Settings.FieldClassOverlaySource>(); // S1.74a (FR-ADM-SEC-05)
        // Entitlements (S1.09b): the licence of each request is worked out from the stored entitlements and the customer's day.
        services.AddSingleton<ILicenceResolver, LicenceResolver>();
        services.AddScoped<ILicensedFeatures, EntitlementFeatures>();
        services.AddScoped<ILicenceService, LicenceService>();
        // The version page (S1.63a, FR-ADM-OPS-09, R-679): installed and shipped versions, the change log and, on premises, the release folder check.
        services.AddSingleton(Erp.Kernel.Infrastructure.ControlPlane.Releases.ReleaseInstallation.Detect(config["Migrations:Root"] ?? config["ERP_MIGRATIONS_ROOT"] ?? Path.Combine(AppContext.BaseDirectory, "migrations")));
        services.AddSingleton<Erp.Kernel.Infrastructure.ControlPlane.Releases.ReleaseCheckCache>();
        services.AddScoped<Erp.Kernel.Contracts.Releases.IDiagnosticsBundle>(sp => new Erp.Kernel.Infrastructure.ControlPlane.Releases.DiagnosticsBundle(options,
            sp.GetRequiredService<Erp.Kernel.Contracts.Releases.IReleaseVersions>(), sp.GetRequiredService<Erp.Kernel.Application.ControlPlane.Tenancy.ILicenceService>(),
            sp.GetRequiredService<global::Erp.Kernel.Application.Jobs.ISystemHealth>(), sp.GetRequiredService<Erp.BuildingBlocks.Application.Tenancy.ITenantConnectionProvider>(), sp.GetRequiredService<IClock>()));
        services.AddScoped<Erp.Kernel.Contracts.Releases.IReleaseVersions>(sp => new Erp.Kernel.Infrastructure.ControlPlane.Releases.ReleaseVersions(
            sp.GetRequiredService<ControlPlaneOptions>(), sp.GetRequiredService<global::Erp.Kernel.Application.ControlPlane.Tenancy.TenantContext>(), sp.GetRequiredService<ILicenceService>(),
            sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.Releases.ReleaseInstallation>(), sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.Releases.ReleaseCheckCache>(),
            sp.GetRequiredService<IClock>()));
        services.AddScoped<global::Erp.Kernel.Application.Jobs.ISystemHealth, global::Erp.Kernel.Infrastructure.Jobs.SystemHealthService>();
        // Session context of the web shell (S1.12b, S1.12 ruling Q9).
        services.AddScoped<ISessionContextService, SessionContextService>();
        // Saved list views and label overrides of the web lists and forms (S1.12c, S1.12 rulings Q11 and Q12).
        services.AddScoped<Erp.Kernel.Contracts.Views.ISavedViewService, Erp.Kernel.Infrastructure.Views.SavedViewService>();
        services.AddScoped<Erp.Kernel.Contracts.Views.IHomeLayoutService, Erp.Kernel.Infrastructure.Views.HomeLayoutService>();
        services.AddScoped<Erp.Kernel.Contracts.Drafts.IFormDraftService, Erp.Kernel.Infrastructure.Drafts.FormDraftService>(); // S1.21a
        services.AddScoped<Erp.Kernel.Contracts.Views.ILabelOverrideService, Erp.Kernel.Infrastructure.Views.LabelOverrideService>();
        // Labels, option lists and custom fields (S1.15b): the services behind the editors and the check of custom values on every write.
        services.AddScoped<Erp.Kernel.Contracts.Metadata.ILabelAdministration, Erp.Kernel.Infrastructure.Metadata.LabelAdministration>();
        services.AddScoped<Erp.Kernel.Contracts.Metadata.IOptionListAdministration, Erp.Kernel.Infrastructure.Metadata.OptionListAdministration>();
        services.AddSingleton<Erp.Kernel.Contracts.Metadata.IDependencySource, Erp.Kernel.Infrastructure.Metadata.KernelDependencies>(); // S1.74d2 (FR-ADM-NAV-06)
        services.AddScoped<Erp.Kernel.Contracts.Metadata.IDependencies, Erp.Kernel.Infrastructure.Metadata.DependencyService>();
        services.AddScoped<Erp.Kernel.Contracts.Metadata.ICustomFieldAdministration, Erp.Kernel.Infrastructure.Metadata.CustomFieldAdministration>();
        services.AddScoped<Erp.Kernel.Application.Itg.IExportSources, Erp.Kernel.Infrastructure.Itg.ExportSources>(); // S1.74d4 (FR-ADM-INT-05, R-2208)
        services.AddScoped<Erp.Kernel.Contracts.Metadata.ICustomFieldValidator, Erp.Kernel.Infrastructure.Metadata.CustomFieldValidator>();
        // G16 (R-3848): a compulsory own field is demanded of a browser or an API client, never of a phone, which cannot send it.
        services.AddScoped<Erp.Kernel.Contracts.Metadata.IOwnFieldDemand>(sp => new Erp.Kernel.Infrastructure.Metadata.OwnFieldDemand(
            () => sp.GetService<Erp.Kernel.Application.Identity.CurrentDeviceSession>()?.IsDeviceSession != true));
        // Per-customer text overrides (S1.19c, CR-127): the service behind the Languages screen's texts tab and the served catalogues.
        services.AddKernelTexts();
        // First-run wizard and readiness checklist (S1.18a): the manifests of the installed modules, the kernel's checks and go-live.
        Erp.Kernel.Infrastructure.Setup.SetupRegistration.AddSetupReadiness(services);
        // Country and industry packs (S1.23b): the pack manager over every module's object handlers (HR registers its own).
        Erp.Kernel.Infrastructure.Packs.PackRegistration.AddPackManager(services);
        // Limits (S1.09b, ruling Q7): one guard; the kernel counts named users, concurrent users and companies.
        services.AddSingleton<ILimitCounter, NamedUserCounter>();
        services.AddSingleton<ILimitCounter, ConcurrentUserCounter>();
        services.AddSingleton<ILimitCounter, CompanyCounter>();
        services.AddScoped<LimitWarnings>();
        services.AddScoped<ILimitWarningSource>(sp => sp.GetRequiredService<LimitWarnings>());
        services.AddScoped<ILimitGuard, LimitGuard>();
        services.AddSingleton<CompanyLimitInterceptor>();
        services.AddSingleton<OrgUnitUseInterceptor>();
        services.AddSingleton<Erp.Kernel.Infrastructure.Access.AccountChangeInterceptor>(); // S1.94, R-2988; S1.94b, R-3111
        services.AddScoped<SettingsService>();
        services.AddScoped<ISettings>(sp => sp.GetRequiredService<SettingsService>());
        services.AddScoped<IFeatureFlags>(sp => sp.GetRequiredService<SettingsService>());
        services.AddScoped<ISettingChanges>(sp => sp.GetRequiredService<SettingsService>()); // S1.64c (R-981)
        services.AddScoped<ISettingsAdministration, SettingsAdministrationService>();
        services.AddScoped<ISettingsFileService, SettingsFileService>(); // S1.74d2 (FR-ADM-SET-05, FR-ADM-SET-09)
        Erp.Kernel.Infrastructure.Settings.LanguageSettingGuards.AddLanguageSettingGuards(services); // S1.19a
        Erp.Kernel.Infrastructure.Settings.BrandingColourGuards.AddBrandingColourGuards(services); // S1.74a-r1 (R-1254)
        services.AddScoped<Erp.Kernel.Contracts.Settings.IBrandingService, Erp.Kernel.Infrastructure.Settings.BrandingService>(); // S1.15a

        // Workflow engine (S1.10): modules register their document types (IWorkflowDocumentTypeSource), outcome handlers
        // and, for HR, the approver directory; routes are data seeded by provisioning and migrate.
        services.AddKernelWorkflow();

        // Job centre (S1.11a): lists and queues runs; the worker host runs them. Modules register their job manifests here too.
        services.AddKernelJobCentre();
        services.AddKernelNotifications();

        // Files (S1.11c1; docs/runbooks/file-store.md): the operator's store folder and virus scanner.
        services.AddKernelDocuments(key => config[key]);

        // Vendor platform console (slice S1.17a, rulings Q1 and Q2): platform endpoints answer only on Platform:HostNames, to
        // tokens of the console's own key (secret-store folder platform/console-token-signing/, created by `migrate`) and
        // audience (Platform:Audience, never the customer audience). Without platform host names the console is off: its
        // endpoints exist but no host reaches them, and nothing of it is read from the secret store.
        var platformHosts = PlatformHostNames(config);
        var platformAudience = config["Platform:Audience"] is { Length: > 0 } pa ? pa : "erp-platform-console";
        if (string.Equals(platformAudience, audience, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Platform:Audience must differ from Auth:Audience: a customer token must never pass as a platform token.");
        }

        var consoleStore = platformHosts.Count > 0 ? secretStore : new MemorySecrets();
        if (platformHosts.Count == 0)
        {
            TokenSigningKeys.EnsureAsync(consoleStore, "console-off", TokenSigningKeys.ConsolePrefix, CancellationToken.None).GetAwaiter().GetResult();
        }

        var consoleKeys = TokenSigningKeys.LoadAsync(consoleStore, TokenSigningKeys.ConsolePrefix, CancellationToken.None).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException("No platform console signing key in the secret store. Run the migrator's `migrate` command first (docs/runbooks/platform-console.md).");
        var platformEncryptor = platformHosts.Count > 0
            ? Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformFieldKey.LoadAsync(secretStore, CancellationToken.None).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException("No platform field key in the secret store. Run the migrator's `migrate` command first (docs/runbooks/platform-console.md).")
            : null;
        var platformIssuer = new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformTokenIssuer(consoleKeys, issuer, platformAudience);
        services.AddSingleton(platformIssuer);
        services.AddScoped<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformSignIn>(sp => new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformSignIn(
            options, sp.GetRequiredService<IClock>(), sp.GetRequiredService<IPasswordHasher>(), platformIssuer, platformEncryptor));
        services.AddSingleton<Erp.Kernel.Application.ControlPlane.Tenancy.IDomainCheck>(new Erp.Kernel.Infrastructure.ControlPlane.Tenancy.DomainCheck(options));
        AddPlatformOperations(services, config, options, secretStore, platformHosts);
        services.AddSingleton(sp => new Erp.Kernel.Infrastructure.ControlPlane.Entitlements.LicenceStartupCheck(options, secretStore, sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Erp.Kernel.Infrastructure.ControlPlane.Entitlements.LicenceStartupCheck>>()));
        services.AddHostedService<LicenceStartupService>(); // S1.74a-r1 (FR-KRN-ENT-07): the stored licences verified again at start
        AddPushRelay(services, config, options, secretStore); // S1.77a: the vendor's push relay (platform hosts only) and its console page

        // Slice S1.65b (Build item 6, R-850): the phone's setup turns a company code into the customer's host name on the control-plane host names only.
        services.AddSingleton<Erp.Kernel.Application.ControlPlane.Tenancy.ITenantEndpointLookup>(new Erp.Kernel.Infrastructure.ControlPlane.Tenancy.TenantEndpointLookup(options));
        services.AddSingleton<Erp.Kernel.Domain.ControlPlane.TenantEndpointRateCounters>();
        services.AddSingleton(new Erp.Kernel.Api.Platform.TenantEndpointLookupOptions
        {
            PerAddressPerMinute = config.GetValue("Platform:EndpointLookup:PerAddressPerMinute", 10),
            PerMinute = config.GetValue("Platform:EndpointLookup:PerMinute", 600),
        });
        services.AddSingleton(new Erp.Kernel.Domain.Identity.FailedSignInCounters(TimeProvider.System)); // S1.76b (R-574, R-1801)
        services.AddSingleton(new Erp.Kernel.Api.Identity.SignInThrottleOptions
        {
            FailuresPerAddressPerMinute = config.GetValue("SignIn:FailuresPerAddressPerMinute", 60),
            PasswordLinksPerAddressPerMinute = config.GetValue("SignIn:PasswordLinksPerAddressPerMinute", 20),
        });

        // Slice S1.63b (Build item 10): support grants. The vendor asks and opens on the console; the customer decides on its own host; the gate checks the control
        // plane on every request under a grant (the sign-in login of the control plane reads and writes cp.support_grants only).
        services.AddScoped<Erp.Kernel.Contracts.Access.SupportGrantContext>();
        services.AddSingleton(Erp.Kernel.Infrastructure.Access.KernelSupportReadable.List); // review H2/M2 (R-762): each module's reviewed list of what a grant may read
        services.AddScoped<Erp.Kernel.Contracts.Access.ISupportGrantRuntime>(sp => new Erp.Kernel.Infrastructure.Access.SupportGrantRuntime(sp.GetRequiredService<ITenantContext>(),
            sp.GetRequiredService<ITenantConnectionProvider>(), sp.GetRequiredService<IClock>(), options, sp.GetServices<Erp.Kernel.Contracts.Access.SupportReadable>()));
        services.AddScoped<Erp.Kernel.Contracts.Access.ISupportGrants>(sp => new Erp.Kernel.Infrastructure.Access.SupportGrantTenantService(sp.GetRequiredService<ITenantContext>(),
            sp.GetRequiredService<ITenantConnectionProvider>(), sp.GetRequiredService<ICurrentActor>(), sp.GetRequiredService<IClock>(), options, consoleKeys,
            sp.GetRequiredService<IPermissionChecker>()));
        services.AddScoped<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformSupport>(sp => new Erp.Kernel.Infrastructure.ControlPlane.Support.SupportGrantService(
            options, secretStore, sp.GetRequiredService<IClock>(), consoleKeys, tokenIssuer));

        var keys = signing.Validation.Concat((config.GetSection("Auth:SigningPublicKeys").Get<string[]>() ?? []).Select(ToKey)).ToList();
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, Erp.Kernel.Api.Access.ApiKeyAuthenticationHandler>(Erp.Kernel.Contracts.Access.ApiClientCodes.Scheme, _ => { })
            .AddJwtBearer(o =>
        {
            // S1.27c: a request that says "Authorization: ApiKey ..." is handled by the key scheme, everything else by the session token.
            o.ForwardDefaultSelector = context => Erp.Kernel.Api.Access.ApiKeyAuthenticationHandler.IsKeyRequest(context.Request) ? Erp.Kernel.Contracts.Access.ApiClientCodes.Scheme : null;
            o.MapInboundClaims = false;
            o.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = issuer,
                ValidAudience = audience,
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
                IssuerSigningKeys = keys, // no keys configured: every token is refused
                // The API issues and checks its own tokens on the same clock, so no skew is allowed: a revoked session's last
                // access token is refused at most 5 minutes later, as ruled (Q3; S1.05 review finding 7).
                ClockSkew = TimeSpan.Zero,
            };
        });
        services.AddAuthentication().AddJwtBearer(Erp.Kernel.Api.Platform.PlatformEndpoints.Scheme, o =>
        {
            o.MapInboundClaims = false;
            o.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = issuer,
                ValidAudience = platformAudience,
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
                IssuerSigningKeys = consoleKeys.Validation, // the console's keys only: a customer key never signs a platform token
                ClockSkew = TimeSpan.Zero,
            };
        });

        // The platform token's life is checked on the injected clock that issued it (CLAUDE.md "Time"), not the machine's.
        services.AddOptions<JwtBearerOptions>(Erp.Kernel.Api.Platform.PlatformEndpoints.Scheme).Configure<IClock>((o, clock) =>
            o.TokenValidationParameters.LifetimeValidator = (notBefore, expires, _, _) =>
            {
                var now = clock.UtcNow.UtcDateTime;
                return expires is { } end && now < end && (notBefore is not { } start || start <= now);
            });
        services.AddAuthorization();
        overrides?.Invoke(services);

        var app = builder.Build();
        app.Services.VerifyWorkflow(); // manifests and outcome handlers checked at start (review S1.10a finding 4)
        var webRoot = WebHosting.Root(config); // the web application (slice S1.12a, ruling Q2); null = API only
        UseTrustedProxies(app, config); // S1.27c: the caller address of an API key's allow list is the real client behind the customer's own proxies
        app.UseErpSecurityHeaders();
        app.UseErpApiVersion(); // S1.53b (NFR-15): Api-Version request and answer headers; an unserved version is refused before any work
        app.UseErpAuditCorrelation();
        app.UseRouting();
        app.UseErpWithheldClientAddresses(); // S1.72b: an anonymous report's request records no client address anywhere
        app.UseErpLimitResponses();
        app.UseErpTenantResolution(new TenantResolutionOptions { IsWebApplicationRequest = webRoot is null ? null : WebHosting.IsWebRequest, PlatformHosts = platformHosts });
        Erp.Kernel.Api.Identity.SignInThrottle.UseErpSignInThrottle(app); // S1.76b (R-574, R-2321): failed sign-ins per customer and caller address, before any work
        if (webRoot is not null)
        {
            app.UseErpWebApplication(webRoot);
        }

        app.UseErpApiClientMetering();
        app.UseAuthentication();
        app.UseErpTokenTenantCheck();
        app.UseErpDeviceSessions(); // S1.61a: every request of a device-bound session is checked against the registry
        Erp.Kernel.Api.Identity.LeaverAccessGate.UseErpLeaverAccess(app); // G24 (R-3861): a leaver's sign-in reaches only the addresses marked for it
        app.UseErpSupportGrants(); // S1.63b: a support grant reads only, only its areas, only while the control plane says it is approved
        Erp.Kernel.Api.Sync.SyncPipeline.UseErpMobileConventions(app); // S1.61b: phone rate limits, the receipt filter of mobile commands, conditional reads
        app.UseErpApiClientTokens(); // S1.74a: a client-credentials token is checked against its client, then gated like a key
        app.UseErpApiClientGate();
        app.UseAuthorization();
        app.MapHealthChecks("/health");
        Erp.Kernel.Api.ControlPlane.Tenancy.DomainCheckEndpoints.MapDomainCheckEndpoints(app); // S1.74a-r1 (FR-KRN-TEN-08): before tenant resolution, on any host
        app.MapIdentityAuthEndpoints();
        app.MapDeviceAuthEndpoints(); // S1.61a: the phone's wipe confirmation
        app.MapBrandingEndpoints(); // S1.15a: the public sign-in page's branding
        Erp.Hrm.Api.Employments.IdCardEndpoints.MapHrmIdCardPublicEndpoints(app); // S1.73a: the public ID card check (anonymous, host-name tenant only, closed until its limits are set, reviewed list)
        Erp.Hrm.Api.Recruitment.CareersEndpoints.MapHrmCareersEndpoints(app); // S1.66a: the public careers page (anonymous, host-name tenant only, reviewed list)
        Erp.Hrm.Api.Relations.RelationsPublicEndpoints.MapHrmRelationsPublicEndpoints(app); // S1.72b: the anonymous employee-relations report (anonymous, host-name tenant only, no address recorded, reviewed list)
        Erp.Kernel.Api.Platform.PlatformEndpoints.MapPlatformEndpoints(app); // S1.17a: the vendor platform console (platform hosts and tokens only)
        Erp.Kernel.Api.Platform.TenantEndpointEndpoints.MapTenantEndpointLookup(app); // S1.65b: the phone's company-code lookup (control-plane hosts only, anonymous, limited)
        Erp.Kernel.Api.Platform.PushRelayEndpoints.MapPushRelayEndpoints(app); // S1.77a: the vendor's push relay (platform hosts only, signed by the installation's key)
        var api = Erp.Kernel.Api.Identity.PayGate.AskWherePayIsClassed(app.MapGroup(string.Empty).RequireAuthorization()); // R-2698, R-3190
        Erp.Hrm.Api.PlainTables.MarkHrmPlainTables(api); // R-3190
        api.MapIdentityAccountEndpoints();
        api.MapAccessEndpoints();
        api.MapApiClientEndpoints(); // S1.27c
        api.MapWebhookEndpoints(); // S1.74b
        api.MapReportScheduleEndpoints(); // S1.74b2
        api.MapFileExchangeEndpoints(); // S1.74d
        api.MapConnectorEndpoints(); // S1.74d
        api.MapPortableExportEndpoints(); // S1.74b2 (FR-ADM-DAT-09)
        api.MapDeviceEndpoints(); // S1.61a
        Erp.Kernel.Api.Sync.SyncEndpoints.MapSyncEndpoints(api); // S1.61b
        api.MapUserConsoleEndpoints();
        api.MapOrganizationEndpoints();
        api.MapAccessConsoleEndpoints();
        api.MapAuditEndpoints();
        api.MapNumberingEndpoints();
        api.MapSettingsEndpoints();
        api.MapLicenceEndpoints();
        api.MapSessionContextEndpoints();
        api.MapSupportGrantEndpoints(); // S1.63b
        api.MapSodEndpoints(); // S1.63c segregation of duties
        api.MapSecurityAdminEndpoints(); // S1.74a security administration
        api.MapViewEndpoints();
        api.MapHomeEndpoints();
        api.MapDraftEndpoints();
        api.MapMetadataEndpoints();
        api.MapTextEndpoints(); // S1.19c
        api.MapTranslationEndpoints(); // S1.74c
        api.MapPrintEndpoints(); // S1.74c
        api.MapSetupEndpoints();
        Erp.Kernel.Api.Packs.PackEndpoints.MapPackEndpoints(api);
        api.MapWorkflowEndpoints();
        api.MapJobEndpoints();
        api.MapNotificationEndpoints();
        api.MapDocumentEndpoints();
        api.MapImportEndpoints();
        api.MapExportEndpoints();
        api.MapTemplateEndpoints();
        api.MapKernelGeneratedEndpoints();
        api.MapHrmGeneratedEndpoints();
        api.MapHrmPeopleEndpoints();
        api.MapHrmEmploymentEndpoints();
        api.MapHrmIdCardEndpoints(); // S1.73a ID cards
        api.MapHrmPositionEndpoints();
        api.MapHrmPolicyEndpoints();
        api.MapHrmAttendanceEndpoints(); // S1.27a
        api.MapHrmDeviceEndpoints(); // S1.27b
        api.MapHrmRosterEndpoints(); // S1.28a
        api.MapHrmHolidayEndpoints(); // S1.28b
        api.MapHrmPayEndpoints(); // S1.34a pay groups, calendar and readiness
        api.MapHrmJournalEndpoints(); // S1.45 journal export
        Erp.Hrm.Api.Payroll.TaxEndpoints.MapHrmTaxEndpoints(api); // S1.36b declarations, previous employers, preview, tables
        Erp.Hrm.Api.Payroll.CompanyFundEndpoints.MapHrmCompanyFundEndpoints(api); // S1.54d company funds, tax elections, taxpayer class
        Erp.Hrm.Api.Payroll.RetroEndpoints.MapHrmRetroEndpoints(api); // S1.39a the preview of retroactive differences
        Erp.Hrm.Api.Payroll.WhatIfEndpoints.MapHrmWhatIfEndpoints(api); // S1.75a the what-if simulation
        Erp.Hrm.Api.Payroll.OffCycleEndpoints.MapHrmOffCycleEndpoints(api); // S1.39b holds, reversals, bonus batches, adjustments of a pay group, off-cycle cancel
        api.MapHrmLoanEndpoints(); // S1.41 loans and advances
        Erp.Hrm.Api.Payroll.SettlementEndpoints.MapHrmSettlementEndpoints(api); // S1.43 final settlement
        api.MapHrmPaymentEndpoints(); // S1.40a payment batches, bank files, status and failed payments
        api.MapHrmPayslipEndpoints(); // S1.40b payslips, the protected copy, the slip password and the payroll reports
        api.MapHrmFormEndpoints(); // S1.48 form designer and responses
        Erp.Hrm.Api.Leave.LeaveEndpoints.MapHrmLeaveEndpoints(api); // S1.32a leave types, ledger, balances and recompute
        Erp.Hrm.Api.Attendance.AttendanceDayEndpoints.MapHrmAttendanceDayEndpoints(api); // S1.29a attendance engine: process, days, explanation, exception queue
        Erp.Hrm.Api.Attendance.AttendanceReportEndpoints.MapHrmAttendanceReportEndpoints(api); // S1.30b live dashboard and standard attendance reports
        Erp.Hrm.Api.Reports.HrReportEndpoints.MapHrmHrReportEndpoints(api); // S1.51a report catalogue and the standard HR reports
        Erp.Hrm.Api.Reports.ExecutiveEndpoints.MapHrmExecutiveEndpoints(api); // S1.69c executive workspace
        Erp.Hrm.Api.Reports.MobileReportEndpoints.MapHrmMobileReportEndpoints(api); // S1.69d mobile administrator reports
        Erp.Hrm.Api.Attendance.AttendanceRequestEndpoints.MapHrmAttendanceRequestEndpoints(api); // S1.30a regularization and duty requests
        Erp.Hrm.Api.Documents.DocumentEndpoints.MapHrmDocumentEndpoints(api); // S1.24a employee document vault
        Erp.Hrm.Api.Letters.LetterEndpoints.MapHrmLetterEndpoints(api); // S1.24b letters
        Erp.Hrm.Api.SelfService.MeEndpoints.MapHrmMeEndpoints(api); // S1.26a employee portal
        Erp.Hrm.Api.SelfService.TeamEndpoints.MapHrmTeamEndpoints(api); // S1.26b manager portal, workspaces, client availability
        Erp.Hrm.Api.Publications.PublicationEndpoints.MapHrmPublicationEndpoints(api); // S1.24c policy publications
        Erp.Hrm.Api.Checklists.ChecklistEndpoints.MapHrmChecklistEndpoints(api); // S1.25a checklists
        Erp.Hrm.Api.Compliance.ComplianceEndpoints.MapHrmComplianceEndpoints(api); // S1.46a compliance calendar and registers
        Erp.Hrm.Api.Separations.SeparationEndpoints.MapHrmSeparationEndpoints(api); // S1.25b separations and probation outcome
        Erp.Hrm.Api.Expenses.ExpenseEndpoints.MapHrmExpenseEndpoints(api); // S1.42 expense claims
        Erp.Hrm.Api.Learning.LearningEndpoints.MapHrmLearningEndpoints(api); // S1.50a learning
        Erp.Hrm.Api.Compensation.CompensationEndpoints.MapHrmCompensationEndpoints(api); // S1.44a bands, increment cycles, benefits
        Erp.Hrm.Api.Payroll.ParallelEndpoints.MapHrmParallelEndpoints(api); // S1.62a the parallel-run comparison
        Erp.Hrm.Api.Recruitment.RecruitmentEndpoints.MapHrmRecruitmentEndpoints(api); // S1.66a requisitions, postings, candidates and applications
        Erp.Hrm.Api.Recruitment.RecruitmentReportEndpoints.MapHrmRecruitmentReportEndpoints(api); // S1.66d recruitment reports, typed costs of hiring, internal postings of the employee
        Erp.Hrm.Api.Attendance.SiteEndpoints.MapHrmSiteEndpoints(api); // S1.64a attendance sites, geo-fences and applicability
        Erp.Hrm.Api.Attendance.LocationEndpoints.MapHrmLocationEndpoints(api); // S1.64b phone punches with location, notices, exceptions, simulator
        Erp.Hrm.Api.Tasks.TaskEndpoints.MapHrmTaskEndpoints(api); // S1.67a field tasks, task types and templates, field-duty assignments
        Erp.Hrm.Api.Trails.TrailEndpoints.MapHrmTrailEndpoints(api); // S1.81b work-time trails
        Erp.Hrm.Api.Relations.CaseEndpoints.MapHrmCaseEndpoints(api); // S1.72a case types and cases
        Erp.Hrm.Api.Relations.HelpdeskEndpoints.MapHrmHelpdeskEndpoints(api); // S1.72c the HR helpdesk and the knowledge base
        Erp.Hrm.Api.Relations.EngagementEndpoints.MapHrmEngagementEndpoints(api); // S1.72c instalment 2: announcements, polls, surveys, directory
        Erp.Hrm.Api.Relations.AssetEndpoints.MapHrmAssetEndpoints(api); // S1.72d assets, resources and consumables
        Erp.Hrm.Api.Compensation.FundEndpoints.MapHrmFundEndpoints(api); // S1.44b provident fund, liabilities, total rewards
        Erp.Hrm.Api.Learning.TrainingEndpoints.MapHrmTrainingEndpoints(api); // S1.50b mandatory training, certifications, learning reports
        Erp.Hrm.Api.Learning.BondEndpoints.MapHrmBondEndpoints(api); // S1.50b training bonds
        Erp.Hrm.Api.Privacy.PrivacyEndpoints.MapHrmPrivacyEndpoints(api); // S1.53a privacy tools
        Erp.Hrm.Api.Performance.PerformanceEndpoints.MapHrmPerformanceEndpoints(api); // S1.49a performance
        Erp.Hrm.Api.Attendance.AttendanceConsequenceEndpoints.MapHrmAttendanceConsequenceEndpoints(api); // S1.29b overtime claims and requests, penalty waivers
        Erp.Hrm.Api.Timesheets.TimesheetEndpoints.MapHrmTimesheetEndpoints(api); // S1.90 project timesheets
        Erp.Hrm.Api.Attendance.AttendanceLockEndpoints.MapHrmAttendanceLockEndpoints(api); // S1.31 period lock console, lock and reopen requests, retroactive adjustments
        return app;
    }

    /// <summary>
    /// Takes the caller's address from <c>X-Forwarded-For</c> only when the request comes from a proxy the operator lists in <c>Network:TrustedProxies</c>
    /// (addresses or CIDR ranges; a list, or one text with commas as <c>install.sh</c> writes it, S1.76b R-2311). With none listed the address is the one the server sees; the host name is never taken from a forwarded header.
    /// </summary>
    private static void UseTrustedProxies(WebApplication app, ConfigurationManager config)
    {
        var entries = TextList(config.GetSection("Network:TrustedProxies"));
        if (entries.Length == 0)
        {
            return;
        }

        // No fixed number of steps (review S1.76b M2): the header is followed from the end for as long as the sender of each step is a listed proxy, so a load balancer in front of the
        // machine's own proxy works, and what a caller wrote into the header is never reached.
        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardLimit = null };
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var entry in entries)
        {
            if (entry.Contains('/', StringComparison.Ordinal) && System.Net.IPNetwork.TryParse(entry, out var network))
            {
                options.KnownIPNetworks.Add(network);
            }
            else if (System.Net.IPAddress.TryParse(entry, out var address))
            {
                options.KnownProxies.Add(address);
            }
            else
            {
                throw new InvalidOperationException($"Network:TrustedProxies has an entry that is neither an address nor a CIDR range: {entry}");
            }
        }

        app.UseForwardedHeaders(options);
    }

    /// <summary>
    /// The vendor console's customer and approval services (slice S1.17b). Sign-in, users, requests and the customer list use the API's own control-plane login
    /// (<c>cp_api</c>); changing customers (creating one, applying an entitlement, suspend, resume, legal hold, backup) uses the second login
    /// <c>ConnectionStrings:ControlPlaneConsole</c> (role <c>cp_console</c>; the same login when none is set, R-099). Mail for activation links is the operator relay
    /// (<c>Mail:Smtp:*</c>, <c>Mail:From</c>); without one the link is not sent and the console says so.
    /// </summary>
    private static void AddPlatformOperations(IServiceCollection services, ConfigurationManager config, ControlPlaneOptions options, ISecretStore secretStore, IReadOnlySet<string> consoleHosts)
    {
        var customers = config.GetConnectionString("ControlPlaneConsole") is { Length: > 0 } consoleConnection
            ? new ControlPlaneOptions
            {
                ConnectionString = consoleConnection, StatementTimeoutSeconds = options.StatementTimeoutSeconds, HostCacheSeconds = options.HostCacheSeconds, MaxPoolSizePerTenant = options.MaxPoolSizePerTenant,
                DeploymentMode = options.DeploymentMode, Trust = options.Trust,
            }
            : options;
        var migrationsRoot = config["Migrations:Root"] ?? config["ERP_MIGRATIONS_ROOT"] ?? Path.Combine(AppContext.BaseDirectory, "migrations");
        var console = new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformConsoleOptions(customers, migrationsRoot, config["Backup:Folder"] ?? config["ERP_BACKUP_FOLDER"],
            config["ERP_BACKUP_KEY"], config["Backup:PostgresBin"] ?? config["ERP_PG_BIN"], [.. consoleHosts], config["Platform:SmokeTest:BaseAddress"]);
        IReadOnlyList<Erp.Kernel.Contracts.Packs.IPackObjectHandler> packHandlers = [.. Erp.Kernel.Infrastructure.Packs.KernelPackHandlers.All, .. Erp.Hrm.Infrastructure.Policies.HrmPackHandlers.Default];
        services.AddSingleton(console);
        // S1.74a-r1 (FR-KRN-ENT-08): the customer's licence upload applies with the console login, like the vendor's apply.
        services.AddScoped<Erp.Kernel.Contracts.Entitlements.ILicenceUpload>(sp => new Erp.Kernel.Infrastructure.Entitlements.LicenceUpload(
            customers.WithTrust(sp.GetService<Erp.Kernel.Infrastructure.ControlPlane.Entitlements.EntitlementTrust>()), secretStore, sp.GetRequiredService<IClock>(),
            Erp.Kernel.Infrastructure.ControlPlane.Migration.MigrationSet.FromRoot(migrationsRoot), sp.GetRequiredService<Erp.BuildingBlocks.Application.Tenancy.ITenantContext>(),
            sp.GetRequiredService<Erp.BuildingBlocks.Application.Security.ICurrentActor>(), sp.GetRequiredService<Erp.BuildingBlocks.Application.Tenancy.ITenantConnectionProvider>(),
            sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory>()));
        // S1.74a2 (FR-KRN-ENT-11, R-1378): on premises, the consented online activation and usage report run here (the console login may apply a licence).
        if (options.DeploymentMode == Erp.Kernel.Infrastructure.ControlPlane.DeploymentModes.OnPrem)
        {
            services.AddSingleton(sp => new Erp.Kernel.Infrastructure.ControlPlane.Entitlements.LicenceOnline(
                customers.WithTrust(sp.GetService<Erp.Kernel.Infrastructure.ControlPlane.Entitlements.EntitlementTrust>()), secretStore, sp.GetRequiredService<IClock>(),
                Erp.Kernel.Infrastructure.ControlPlane.Migration.MigrationSet.FromRoot(migrationsRoot), Erp.Kernel.Infrastructure.Notifications.Push.Relay.PushRelayClientOptions.From(config),
                applied: sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory>().Invalidate,
                revocationList: Uri.TryCreate(config["Licence:RevocationUrl"], UriKind.Absolute, out var list) && list.Scheme == Uri.UriSchemeHttps ? list : null));
            services.AddHostedService<LicenceOnlineService>();
        }
        services.AddSingleton(new Erp.Kernel.Infrastructure.Notifications.Email.MailOptions(
            config["Mail:Smtp:Host"], config.GetValue("Mail:Smtp:Port", 587), config["Mail:Smtp:Security"] ?? "starttls", config["Mail:Smtp:Username"], config["Mail:Smtp:PasswordRef"], config["Mail:From"],
            null, 993, "ssl", null, null, "INBOX", config["Alerts:OperatorEmail"]));
        services.AddSingleton<Erp.Kernel.Infrastructure.Notifications.Email.IEmailTransport, Erp.Kernel.Infrastructure.Notifications.Email.SmtpEmailTransport>();
        services.AddSingleton<Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformOperationRegistry>();
        services.AddSingleton<Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.IPlatformHttpProbe>(new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.HttpPlatformProbe(config["Platform:SmokeTest:BaseAddress"]));
        services.AddScoped<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformMailer>(sp => new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformMailer(
            sp.GetRequiredService<Erp.Kernel.Infrastructure.Notifications.Email.MailOptions>(), secretStore, sp.GetRequiredService<Erp.Kernel.Infrastructure.Notifications.Email.IEmailTransport>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformMailer>>()));
        services.AddScoped<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformUsers>(sp => new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformUsers(
            options, sp.GetRequiredService<IClock>(), sp.GetRequiredService<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformMailer>()));
        services.AddScoped<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformCustomers>(sp => new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformCustomers(options, sp.GetRequiredService<IClock>()));
        services.AddScoped<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformEntitlements>(sp => new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformEntitlements(options, sp.GetRequiredService<IClock>()));
        services.AddScoped<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformOperations>(sp => new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformOperations(
            console, options, secretStore, sp.GetRequiredService<IClock>(), sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformOperationRegistry>(),
            sp.GetRequiredService<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformMailer>(), sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.IPlatformHttpProbe>(),
            packHandlers, sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>().ApplicationStopping));
        // Slice S1.63a (R-670): fleet runs execute in this host's background, like provisioning, with the console login; the dashboard reads with the sign-in login.
        var onCall = config["Platform:OnCallEmail"];
        services.AddScoped(sp =>
        {
            var lifetime = sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>();
            var log = sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("Erp.Fleet");
            var fleetOptions = new Erp.Kernel.Infrastructure.ControlPlane.Fleet.FleetOptions(options, customers, secretStore, sp.GetRequiredService<IClock>(),
                Erp.Kernel.Infrastructure.ControlPlane.Migration.MigrationSet.FromRoot(migrationsRoot), console.BackupFolder, console.BackupKey, console.PostgresBin,
                new Erp.Kernel.Infrastructure.ControlPlane.Fleet.MailFleetAlerts(sp.GetRequiredService<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformMailer>(), onCall));
            return new Erp.Kernel.Infrastructure.ControlPlane.Fleet.FleetService(fleetOptions, work =>
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await work(lifetime.ApplicationStopping).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The run's rows say how far it got; resume continues it (R-670). Only the kind of error is logged, never its words.
                        FleetWorkFailed(log, ex.GetType().Name);
                    }
                    catch (OperationCanceledException)
                    {
                        // The host is stopping: the run shows as interrupted until it is resumed.
                    }
                }, CancellationToken.None);
                return Task.CompletedTask;
            });
        });
        // Slice S1.63b (Build item 6): UAT and sandbox copies are made in this host's background with the console login, like provisioning; the sandbox expiry
        // run (cp.sandbox_expiry) retires sandboxes past their date.
        services.AddScoped(sp => new Erp.Kernel.Infrastructure.ControlPlane.Environments.EnvironmentService(customers, secretStore, sp.GetRequiredService<IClock>(),
            Erp.Kernel.Infrastructure.ControlPlane.Migration.MigrationSet.FromRoot(migrationsRoot), [.. sp.GetRequiredService<Erp.BuildingBlocks.Application.Audit.AuditCatalog>().All],
            sp.GetRequiredService<Erp.Kernel.Infrastructure.Documents.IFileStore>(), console.BackupFolder,
            console.BackupKey is { Length: > 0 } backupKey ? Erp.Kernel.Infrastructure.ControlPlane.Backup.BackupCipher.KeyFromSetting(backupKey) : null, console.PostgresBin));
        services.AddScoped<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformEnvironments>(sp => new Erp.Kernel.Infrastructure.ControlPlane.Environments.PlatformEnvironments(
            sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.Environments.EnvironmentService>(), options, sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformOperationRegistry>(),
            sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>().ApplicationStopping));
        if (config.GetValue("Platform:SandboxExpiryMinutes", 10) is > 0 and var expiryMinutes)
        {
            services.AddHostedService(sp => new SandboxExpiryService(sp.GetRequiredService<IServiceScopeFactory>(), TimeSpan.FromMinutes(expiryMinutes),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SandboxExpiryService>>()));
        }

        // S1.74b (FR-ADM-PLT-06 and -08, R-1512, R-1513): the tenant report (sizes, queues, installed packs) is recorded in this host's background with the console login.
        services.AddSingleton(sp => new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.TenantReports(customers, secretStore, sp.GetRequiredService<IClock>()));
        services.AddScoped<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformCapacity>(sp => new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformCapacity(
            options, sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.TenantReports>(), sp.GetRequiredService<IClock>()));
        if (config.GetValue("Platform:TenantReportMinutes", 60) is > 0 and var reportMinutes)
        {
            services.AddHostedService(sp => new TenantReportService(sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.TenantReports>(), TimeSpan.FromMinutes(reportMinutes),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<TenantReportService>>()));
        }

        // Slice G19 (R-3372 to R-3379): a customer who leaves is closed, and after the waiting time deleted in this host's background; the legal period has no default, so without it nothing can be deleted.
        static Action<string> Forget(IServiceProvider sp)
        {
            var directory = sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory>(); // of the host, not of the request: the work goes on after the answer
            return _ => directory.Invalidate();
        }

        var legalKeepDays = Erp.Kernel.Domain.ControlPlane.OffboardingRules.KeepDays(config["Platform:Offboarding:LegalKeepDays"]);
        services.AddScoped(sp => new Erp.Kernel.Infrastructure.ControlPlane.Offboarding.OffboardingService(
            new Erp.Kernel.Infrastructure.ControlPlane.Offboarding.OffboardingOptions(options, customers, secretStore, sp.GetRequiredService<IClock>(), sp.GetRequiredService<Erp.Kernel.Infrastructure.Documents.IFileStore>,
                console.BackupFolder, console.BackupKey is { Length: > 0 } leavingKey ? Erp.Kernel.Infrastructure.ControlPlane.Backup.BackupCipher.KeyFromSetting(leavingKey) : null,
                Erp.Kernel.Infrastructure.Itg.FileExchange.FileExchangeOptions.From(key => config[key]), legalKeepDays) { Hook = sp.GetService<Erp.Kernel.Infrastructure.ControlPlane.Offboarding.DeletionStepHook>() },
            sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.Environments.EnvironmentService>, sp.GetRequiredService<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformMailer>(),
            sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformOperationRegistry>(), Forget(sp),
            sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>().ApplicationStopping));
        services.AddScoped<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformOffboarding>(sp => sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.Offboarding.OffboardingService>());
        services.AddScoped<Erp.Kernel.Contracts.Itg.ICustomerClosing>(sp => new Erp.Kernel.Infrastructure.ControlPlane.Offboarding.CustomerClosing(options, legalKeepDays,
            sp.GetRequiredService<Erp.BuildingBlocks.Application.Tenancy.ITenantConnectionProvider>(), sp.GetRequiredService<Erp.BuildingBlocks.Application.Tenancy.ITenantContext>(),
            sp.GetRequiredService<Erp.BuildingBlocks.Application.Security.ICurrentActor>(), sp.GetRequiredService<Erp.BuildingBlocks.Application.Security.IPermissionChecker>(),
            sp.GetRequiredService<Erp.BuildingBlocks.Application.Security.ICallerAccess>(), sp.GetRequiredService<IClock>()));
        services.AddScoped<Erp.Kernel.Application.Itg.ICopyRights, Erp.Kernel.Infrastructure.ControlPlane.Offboarding.CopyRightsService>();
        services.AddScoped<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformMoves>(sp => new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformMoves(console, options, secretStore,
            sp.GetRequiredService<IClock>(), sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformOperationRegistry>(),
            Forget(sp), sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>().ApplicationStopping));

        services.AddScoped<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformFleet>(sp =>
            new Erp.Kernel.Infrastructure.ControlPlane.Fleet.PlatformFleet(sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.Fleet.FleetService>()));
        services.AddScoped<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformRequests>(sp =>
        {
            var clock = sp.GetRequiredService<IClock>();
            var migrations = Erp.Kernel.Infrastructure.ControlPlane.Migration.MigrationSet.FromRoot(migrationsRoot);
            return new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformRequests(options, clock, sp.GetRequiredService<Erp.Kernel.Application.ControlPlane.PlatformConsole.IPlatformUsers>(),
                new Erp.Kernel.Infrastructure.ControlPlane.Platform.TenantLifecycle(customers, clock),
                new Erp.Kernel.Infrastructure.ControlPlane.Entitlements.EntitlementApplier(customers, secretStore, clock, migrations),
                sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.Fleet.FleetService>(),
                sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.PushRelay.PushRelayConsole>(),
                sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.Offboarding.OffboardingService>);
        });
    }

    /// <summary>
    /// The vendor's push relay (slice S1.77a; R-770, R-771): served only where <c>PushRelay:Enabled</c> is on, on the relay's own control-plane login
    /// (<c>ConnectionStrings:ControlPlaneRelay</c>, role <c>cp_relay</c>), sending through the FCM adapter of this deployment (the <c>Push:Fcm:*</c> settings:
    /// the key only in the secret store). The endpoints exist on every host but answer only on the platform host names and refuse
    /// with <c>errors.push_relay.not_configured</c> where the relay is off. The console page uses the console's own login and is registered everywhere.
    /// </summary>
    private static void AddPushRelay(IServiceCollection services, ConfigurationManager config, ControlPlaneOptions options, ISecretStore secretStore)
    {
        var relay = Erp.Kernel.Infrastructure.ControlPlane.PushRelay.PushRelayOptions.From(config);
        var fcm = Erp.Kernel.Infrastructure.Notifications.Push.FcmOptions.From(config);
        services.AddSingleton(relay);
        services.AddSingleton(sp => new Erp.Kernel.Infrastructure.ControlPlane.PushRelay.PushRelayUpstream(relay.Enabled && fcm is not null
            ? new Erp.Kernel.Infrastructure.Notifications.Push.FcmPushProvider(fcm, secretStore, sp.GetRequiredService<IClock>())
            : null));
        services.AddSingleton(sp => new Erp.Kernel.Infrastructure.ControlPlane.PushRelay.PushRelayService(relay,
            sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.PushRelay.PushRelayUpstream>(), sp.GetRequiredService<IClock>()));
        services.AddSingleton<Erp.Kernel.Application.ControlPlane.PushRelay.IPushRelaySender>(sp => sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.PushRelay.PushRelayService>());
        services.AddSingleton<Erp.Kernel.Application.ControlPlane.PushRelay.IPushRelayRegistration>(sp => sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.PushRelay.PushRelayService>());
        // S1.74a2 (FR-KRN-ENT-11, R-1378): the licence service of the same deployment; LicenceService:Enabled has no default (503 when off).
        var licenceService = bool.TryParse(config["LicenceService:Enabled"], out var licenceServiceOn) && licenceServiceOn;
        services.AddSingleton<Erp.Kernel.Application.ControlPlane.PushRelay.ILicenceServiceVendor>(sp =>
            new Erp.Kernel.Infrastructure.ControlPlane.PushRelay.LicenceServiceVendor(relay, licenceService, sp.GetRequiredService<IClock>()));
        services.AddScoped(sp => new Erp.Kernel.Infrastructure.ControlPlane.PushRelay.PushRelayConsole(options, relay,
            sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.PushRelay.PushRelayUpstream>(), sp.GetRequiredService<IClock>()));
        services.AddScoped<Erp.Kernel.Application.ControlPlane.PushRelay.IPlatformPushRelay>(sp => sp.GetRequiredService<Erp.Kernel.Infrastructure.ControlPlane.PushRelay.PushRelayConsole>());
        if (relay.Enabled && relay.ConnectionString is not null)
        {
            services.AddHostedService(sp => new PushRelayPurgeService(relay, sp.GetRequiredService<IClock>(), sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PushRelayPurgeService>>()));
        }
    }

    private static readonly Action<Microsoft.Extensions.Logging.ILogger, string, Exception?> FleetWorkFailedMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string>(Microsoft.Extensions.Logging.LogLevel.Error, new Microsoft.Extensions.Logging.EventId(6301, nameof(FleetWorkFailed)), "Fleet work stopped with {ErrorType}; resume the run from the fleet dashboard.");

    private static void FleetWorkFailed(Microsoft.Extensions.Logging.ILogger logger, string errorType) => FleetWorkFailedMessage(logger, errorType, null);

    /// <summary>A setting that is a list (<c>Name__0</c>, <c>Name__1</c>) or one text with commas, the form an environment file gives. Binding alone would drop the text without a word.</summary>
    private static string[] TextList(IConfigurationSection section) =>
        section.Get<string[]>() ?? (section.Value is { Length: > 0 } text ? text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : []);

    /// <summary>
    /// <c>Platform:HostNames</c> (a list, or one text with commas), normalized like customer host names. A name that is not a
    /// plausible DNS host name stops the start: a mistyped console name must not quietly turn the console off.
    /// </summary>
    public static IReadOnlySet<string> PlatformHostNames(IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var section = config.GetSection("Platform:HostNames");
        var raw = TextList(section);
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in raw)
        {
            set.Add(HostNames.Normalize(name) ?? throw new InvalidOperationException($"Platform:HostNames has an entry that is not a host name: {name}"));
        }

        return set;
    }

    /// <summary>A throw-away key store for the console's signing key while the console is off (no platform host names).</summary>
    private sealed class MemorySecrets : ISecretStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public Task<string?> GetAsync(string reference, CancellationToken cancellationToken) => Task.FromResult(_values.GetValueOrDefault(reference));

        public Task PutAsync(string reference, string value, CancellationToken cancellationToken)
        {
            _values[reference] = value;
            return Task.CompletedTask;
        }
    }

    private static ECDsaSecurityKey ToKey(string pem)
    {
        var key = ECDsa.Create();
        key.ImportFromPem(pem);
        return new ECDsaSecurityKey(key);
    }
}
