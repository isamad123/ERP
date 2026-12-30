using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Time;
using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Attendance;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Publications;
using Erp.Hrm.Infrastructure.Checklists;
using Erp.Hrm.Infrastructure.Learning;
using Erp.Hrm.Infrastructure.Compliance;
using Erp.Hrm.Infrastructure.Separations;
using Erp.Hrm.Infrastructure.Performance;
using Erp.Hrm.Api.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Api.Generated;
using Erp.Kernel.Infrastructure.Itg;
using Erp.Kernel.Infrastructure.Itg.Journal;
using Erp.Kernel.Infrastructure.Itg.Portable;
using Erp.Kernel.Infrastructure.Itg.Connectors;
using Erp.Kernel.Infrastructure.Itg.FileExchange;
using Erp.Kernel.Infrastructure.Itg.ReportSchedules;
using Erp.Kernel.Infrastructure.Itg.Webhooks;
using Erp.Hrm.Infrastructure.Payroll.Journal;
using Erp.Hrm.Infrastructure.Positions;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Entitlements;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Infrastructure.Org;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.ControlPlane.Secrets;
using Erp.Kernel.Infrastructure.Entitlements;
using Erp.Kernel.Infrastructure.Generated;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Jobs;
using Erp.Kernel.Infrastructure.Notifications;
using Erp.Kernel.Infrastructure.Notifications.Email;
using Erp.Kernel.Infrastructure.Settings;
using Erp.Kernel.Infrastructure.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Host.Worker;

/// <summary>
/// Composition of the worker host (slice S1.11a): the job scheduler and runner and the event dispatcher, with what job runs
/// need (tenancy, audit, the customer DbContexts and generated repositories, the access engine, settings, licence and
/// the workflow engine). Used by Program and by the integration tests, so tests run jobs exactly as the worker does.
/// <para>Settings (environment variables, as the migrator's; docs/runbooks/tenant-operations.md): <c>ERP_CONTROL_PLANE</c>,
/// <c>ERP_SECRETS_FILE</c>, <c>ERP_SECRETS_KEY</c>, <c>ERP_PLATFORM_ACTOR</c> (ruling P6); <c>Jobs:Slots</c> (4),
/// <c>Jobs:PerTenantSlots</c> (2), <c>Jobs:LeaseSeconds</c> (60), <c>Jobs:PollMilliseconds</c> (2000),
/// <c>Events:PollMilliseconds</c> (2000), <c>Events:BatchSize</c> (100), <c>Settings:RefreshMilliseconds</c> (1000); the
/// mail settings <c>Mail:*</c> and <c>Alerts:OperatorEmail</c> of S1.11b2 (see <see cref="MailOptions"/>).</para>
/// </summary>
public static class WorkerHost
{
    /// <summary>The poll intervals of the two loops (rulings Q5, Q7).</summary>
    public sealed record LoopOptions(TimeSpan JobPoll, TimeSpan EventPoll);

    public static IServiceCollection Configure(IServiceCollection services, IConfiguration config, ISecretStore? secrets = null, Action<IServiceCollection>? overrides = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);
        var controlPlane = config["ERP_CONTROL_PLANE"] ?? config.GetConnectionString("ControlPlane")
            ?? throw new InvalidOperationException("ERP_CONTROL_PLANE is not set (docs/runbooks/tenant-operations.md).");
        var options = new ControlPlaneOptions { ConnectionString = controlPlane, DeploymentMode = DeploymentModes.FromSetting(config["Deployment:Mode"]) }; // S1.74a-r1 (R-1253)
        ISecretStore secretStore = new HostSecretStore(secrets ?? EncryptedFileSecretStore.FromSettings(config["ERP_SECRETS_FILE"], config["ERP_SECRETS_KEY"])); // X2 (R-3340)
        services.AddSingleton(sp => new Erp.Kernel.Infrastructure.ControlPlane.Entitlements.LicenceStartupCheck(options, secretStore, sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Erp.Kernel.Infrastructure.ControlPlane.Entitlements.LicenceStartupCheck>>()));
        services.AddHostedService<LicenceStartupService>(); // S1.74a-r1 (FR-KRN-ENT-07): the stored licences verified again at start

        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton(TimeProvider.System);
        services.AddErpTenancy(options, secretStore);
        services.AddKernelAudit([.. KernelAuditCatalog.All, .. HrmAuditCatalog.All]);
        services.AddDbContext<KernelDbContext>((sp, o) => o.UseNpgsql(sp.GetRequiredService<ITenantConnectionProvider>().DataSource).UseErpAudit(sp)
            .AddInterceptors(sp.GetRequiredService<CompanyLimitInterceptor>(), sp.GetRequiredService<OrgUnitUseInterceptor>(), sp.GetRequiredService<Erp.Kernel.Infrastructure.Access.AccountChangeInterceptor>()));
        services.AddDbContext<HrmDbContext>((sp, o) => o.UseNpgsql(sp.GetRequiredService<ITenantConnectionProvider>().DataSource).UseErpAudit(sp));
        services.AddKernelGeneratedRepositories().AddHrmGeneratedRepositories();
        services.AddKernelImportEngine().AddKernelImportWriters();
        // G16 (R-3848): nobody types in the worker (imports, jobs, repeating tasks): a compulsory own field is asked for on the web.
        services.AddScoped<Erp.Kernel.Contracts.Metadata.IOwnFieldDemand>(_ => new Erp.Kernel.Infrastructure.Metadata.OwnFieldDemand(() => false));
        services.AddKernelExportEngine().AddKernelExportReaders().AddHrmExportReaders().AddKernelJournals(); // S1.16b, S1.45
        services.AddKernelWebhookWorker(); // S1.74b: webhook consumer and sender
        services.AddSingleton<Erp.Kernel.Contracts.Jobs.IEventConsumer, Erp.Kernel.Infrastructure.Workflow.WorkflowActionConsumer>(); // S1.74c: module actions of approval routes
        services.AddKernelReportSchedules(); // S1.74b2: scheduled report delivery
        services.AddKernelPortableExport(); // S1.74b2 (FR-ADM-DAT-09)
        services.AddKernelFileExchange(config).AddKernelConnectors(); // S1.74d (FR-KRN-INT-06, FR-ADM-INT-03)
        services.AddScoped<Erp.Kernel.Application.Org.ICurrencyService, Erp.Kernel.Infrastructure.Org.CurrencyService>(); // S1.74d: a rates file of the exchange (FR-ADM-LOC-03)
        services.AddScoped<Erp.Kernel.Application.Audit.IAuditQueryService, Erp.Kernel.Infrastructure.Audit.AuditQueryService>(); // the audit export reader
        services.AddScoped<Erp.BuildingBlocks.Application.Audit.IRecordValueGate, Erp.Kernel.Infrastructure.Metadata.CustomRecordValueGate>(); // the export applies a custom object's roles too
        services.AddScoped<Erp.Kernel.Application.Access.IUserConsoleService, Erp.Kernel.Infrastructure.Access.UserConsoleService>(); // the user list export reader
        services.AddLogging(); // the generated import writers run the endpoints' results, which log (S1.16a)

        // Field encryption of the customer (S1.05 P7): generated repositories encrypt enc columns on write.
        services.AddSingleton<FieldKeyCache>();
        services.AddScoped<IFieldEncryptorProvider, TenantFieldEncryptorProvider>();
        // The invitation e-mail an import of users sends after its records are saved (S1.16a).
        services.AddSingleton<Erp.Kernel.Application.Identity.IPasswordHasher, Argon2idPasswordHasher>();
        services.AddScoped<Erp.Kernel.Application.Identity.IIdentityEmailService, IdentityEmailService>();
        services.AddKernelAccess();
        services.AddHrmAccess();
        services.AddSingleton(new ResourceCatalog([.. KernelResourceCatalog.All, .. HrmResourceCatalog.All, .. Erp.Hrm.Infrastructure.Access.HrmFieldResources.All], Erp.Hrm.Infrastructure.Access.HrmFieldResources.HandWritten));
        services.AddScoped<AccessAdministrationService>();

        services.AddSingleton(new SettingsCacheOptions(TimeSpan.FromMilliseconds(config.GetValue("Settings:RefreshMilliseconds", 1000))));
        services.AddSingleton<SettingsCache>();
        services.AddScoped<Erp.Kernel.Application.Access.IFieldClassOverlaySource, Erp.Kernel.Infrastructure.Settings.FieldClassOverlaySource>(); // S1.74a (FR-ADM-SEC-05)
        services.AddSingleton<ILicenceResolver, LicenceResolver>();
        services.AddScoped<ILicensedFeatures, EntitlementFeatures>();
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

        // Workflow (S1.10b): modules register their document types and, for HR, the approver directory here as in the API host.
        // Employments (S1.20b): the document type hrm.employment_event with its handler, the line-manager directory, the active
        // employee counters and the daily job hrm.employment_events_due.
        services.AddHrmEmployment().AddHrmEmploymentWorker();
        services.AddHrmEmployeeImport(); // S1.21b: the import type hrm.employees (CR-123)
        // The import job hires through the hire service: the series numbers and the user directory it asks for (S1.21b).
        services.AddSingleton<Erp.Kernel.Contracts.Numbering.IDocumentTypeSource, Erp.Hrm.Infrastructure.Generated.HrmNumberingTypes>();
        services.AddSingleton(sp => new Erp.Kernel.Infrastructure.Numbering.DocumentTypeRegistry(sp.GetServices<Erp.Kernel.Contracts.Numbering.IDocumentTypeSource>()));
        services.AddScoped<Erp.Kernel.Contracts.Numbering.INumberAllocator, Erp.Kernel.Infrastructure.Numbering.NumberAllocator>();
        services.AddScoped<Erp.Kernel.Contracts.Identity.IUserDirectory, Erp.Kernel.Infrastructure.Identity.UserDirectory>();
        services.AddHrmPositions(); // the outcome handler of strength exceptions (S1.22a)
        // Policies (S1.23a): the transfer job and the probation reminders resolve the probation policy (the kernel answers unit subtrees).
        services.AddScoped<Erp.Kernel.Contracts.Org.IOrgStructure, Erp.Kernel.Infrastructure.Org.OrgStructure>();
        services.AddScoped<Erp.Kernel.Contracts.Org.IHolidayCalendars, Erp.Kernel.Infrastructure.Org.HolidayCalendars>(); // S1.29a: the day plan reads holidays (R-158)
        services.AddSingleton<Erp.Kernel.Contracts.Geo.IGeoService, Erp.Kernel.Application.Geo.GeoService>(); // S1.64a: distances and boundaries in the application (D-36)
        services.AddScoped<Erp.Kernel.Contracts.Metadata.ICustomFieldCatalog, Erp.Kernel.Infrastructure.Metadata.CustomFieldCatalog>();
        services.AddScoped<Erp.Kernel.Contracts.Metadata.IOptionListReader, Erp.Kernel.Infrastructure.Metadata.OptionListReader>(); // CR-122
        services.AddHrmAttendanceWorker(); // S1.27a attendance purge
        services.AddHrmDocumentsWorker(); // S1.24a document expiry and overdue request reminders
        services.AddHrmCopiedFileOwners(); // G19 (R-3370): the records asked for each file of a copy of all data
        services.AddHrmPublicationsWorker(); // S1.24c daily audience and reminders
        services.AddHrmJournalWorker(); // S1.45 accounting events of finalized runs, loans and claims
        services.AddHrmChecklistsWorker(); // S1.25a onboarding checklist at hire and its reminders
        services.AddHrmLearningWorker(); // S1.50b required training and certification reminders
        services.AddHrmComplianceWorker(); // S1.46a daily compliance tasks and reminders
        services.AddHrmComplianceExports(); // S1.46a the registers as exportable lists
        Erp.Hrm.Infrastructure.Employments.EmploymentServices.AddHrmBulkUpdatesWorker(services); // S1.73a the bulk update approval's end
        Erp.Hrm.Infrastructure.Positions.PositionServices.AddHrmRestructuresWorker(services); // S1.73a the restructure approval's end
        services.AddHrmSeparationsWorker(); // S1.25b separations completed on the last working day
        Erp.Hrm.Infrastructure.Recruitment.RecruitmentServices.AddHrmRecruitmentWorker(services); // S1.66a the requisition approval's end and the application file owner
        Erp.Hrm.Infrastructure.Attendance.Sites.SiteServices.AddHrmSitesWorker(services); // S1.64a the temporary-site approval's end, the expiry job, site imports and export
        Erp.Hrm.Infrastructure.Tasks.TaskServices.AddHrmTasksWorker(services); // S1.67a the task review's end, the auto-close job, the separation consumer, mode D field duty
        Erp.Hrm.Infrastructure.Trails.TrailServices.AddHrmTrailsWorker(services); // S1.81b trails: forgotten sessions, the purge, the phone's ends, held changes and the export
        Erp.Hrm.Infrastructure.Relations.CaseServices.AddHrmCasesWorker(services); // S1.72a the case decision's end, the chain check and the deadline notices
        Erp.Hrm.Infrastructure.Relations.Helpdesk.HelpdeskServices.AddHrmHelpdeskWorker(services); // S1.72c the helpdesk deadline job
        Erp.Hrm.Infrastructure.Relations.Assets.AssetServices.AddHrmAssets(services); // S1.72d the clearance source of unreturned assets
        services.AddScoped<Erp.Kernel.Contracts.Identity.IRoleDirectory, Erp.Kernel.Infrastructure.Identity.RoleDirectory>(); // S1.25a owners by role
        services.AddScoped<Erp.Kernel.Contracts.Identity.IUserDisabling, Erp.Kernel.Infrastructure.Identity.UserDisabling>(); // S1.25b the user is disabled at separation
        services.AddScoped<Erp.Kernel.Contracts.Identity.ILeaverAccess, Erp.Kernel.Infrastructure.Identity.LeaverAccess>(); // G24 the limited sign-in of a leaver
        Erp.Kernel.Infrastructure.Identity.DeviceRegistration.AddKernelDevices(services); // S1.61a: phones revoked at separation, the wipe reminder job, the module gate
        Erp.Kernel.Infrastructure.Sync.SyncRegistration.AddKernelSync(services); // S1.61b: push sender, receipt purge, upload expiry
        Erp.Kernel.Infrastructure.Sync.SyncRegistration.AddPushProviders(services, config, secretStore); // S1.77a: the FCM adapter when Push:Provider is fcm (R-777)
        Erp.Kernel.Infrastructure.Sync.SyncRegistration.AddMobileManifest(services, "hrm", Erp.Hrm.Infrastructure.Attendance.Location.LocationServices.MobileManifest); // S1.64b: the phone punch command
        services.AddHrmPerformanceWorker(); // S1.49a review phase reminders
        services.AddSingleton<Erp.Kernel.Contracts.Workflow.IWorkflowDocumentTypeSource>(new WorkflowManifestSource(EmploymentServices.WorkflowManifest));
        services.AddSingleton(new NotificationManifestSource(EmploymentServices.NotificationManifest)); // S1.20c reminders
        services.AddKernelWorkflow();

        // Notifications (S1.11b1): the consumer that turns events into in-app items; modules register their catalogue sources here.
        // E-mail (S1.11b2, plan points P2, P6, P13; docs/runbooks/mail-setup.md): the operator's relay, bounce mailbox and alert address.
        services.AddKernelNotificationConsumer(new MailOptions(
            config["Mail:Smtp:Host"], config.GetValue("Mail:Smtp:Port", 587), config["Mail:Smtp:Security"] ?? "starttls", config["Mail:Smtp:Username"], config["Mail:Smtp:PasswordRef"],
            config["Mail:From"],
            config["Mail:Bounce:Host"], config.GetValue("Mail:Bounce:Port", 993), config["Mail:Bounce:Security"] ?? "ssl", config["Mail:Bounce:Username"], config["Mail:Bounce:PasswordRef"],
            config["Mail:Bounce:Folder"] ?? "INBOX",
            config["Alerts:OperatorEmail"]));

        // Files (S1.11c1): the same store and scanner settings as the API host; the scan, retention and expiry jobs run here.
        services.AddKernelDocuments(key => config[key]);

        // Jobs and events (S1.11a, rulings Q5, Q7, P6).
        var lease = TimeSpan.FromSeconds(config.GetValue("Jobs:LeaseSeconds", 60));
        services.AddKernelJobWorker(
            new JobWorkerOptions(JobWorkerOptions.NewWorkerId(), config.GetValue("Jobs:Slots", 4), config.GetValue("Jobs:PerTenantSlots", 2), lease),
            new EventDispatcherOptions(config.GetValue("Events:BatchSize", 100)),
            new KernelJobOptions(config["ERP_PLATFORM_ACTOR"]));
        services.AddSingleton(new LoopOptions(
            TimeSpan.FromMilliseconds(config.GetValue("Jobs:PollMilliseconds", 2000)),
            TimeSpan.FromMilliseconds(config.GetValue("Events:PollMilliseconds", 2000))));
        overrides?.Invoke(services);
        return services;
    }
}
