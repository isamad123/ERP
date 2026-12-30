using Erp.BuildingBlocks.Application.Tenancy;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Time;
using Erp.Kernel.Contracts.Packs;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane.Audit;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Backup;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Releases;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Secrets;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Notifications.Email;
using Erp.Kernel.Infrastructure.Packs;
using Erp.Kernel.Infrastructure.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Host.Migrator;

/// <summary>
/// Command line of the migrator host. Settings come from environment variables only (never the repository):
/// ERP_CONTROL_PLANE (connection string), ERP_SECRETS_FILE, ERP_SECRETS_KEY, ERP_PLATFORM_ADMIN_EMAIL,
/// ERP_PLATFORM_ADMIN_NAME, ERP_PLATFORM_ADMIN2_EMAIL and ERP_PLATFORM_ADMIN2_NAME (the second platform admin, G31), ERP_PLATFORM_ACTOR (defaults to the admin), ERP_BACKUP_KEY, ERP_CLUSTER_ADMIN_PASSWORD,
/// ERP_MIGRATIONS_ROOT (defaults to the copy next to the executable). See docs/runbooks/tenant-operations.md.
/// </summary>
public static class OperatorCommands
{
    private const string Usage = """
        Usage: Erp.Host.Migrator <command> [options]
          migrate [--tenant <code>] [--control-plane-only yes]
                                                         control-plane set-up, then pending migrations for every customer
                                                         (control-plane only: before a fleet release, S1.63a)
          installation mark [--exchange-folder <path>]   writes this installation's mark into the file store, the backup folder and the exchange folder
                                                         where there is none and nothing is kept yet (migrate does it too); without it no customer can
                                                         be deleted (G19)
          installation mark --take-over yes --reason <text> [--exchange-folder <path>]
                                                         marks a place that already holds files, or (after a restore on another server) carries the mark
                                                         of another installation. Never while another installation works with the same place   [as]
          cluster add --name <n> --region <r> --host <h> --port <p> --max-databases <n> --admin-user <u>
                                                         [--change-address yes] (only to re-point a cluster that holds databases)
                                                         (password from ERP_CLUSTER_ADMIN_PASSWORD; kept in the operator's store, ERP_OPERATOR_SECRETS_FILE)
          cluster credentials                            every database server: administrator credential in the operator's store and no longer in the
                                                         hosts', console login repaired; `migrate` does it by itself, after a fleet run this command does
          signing-key add --key-id <id> --public-key <file.pem> [--purpose entitlement|pack|revocation]
          signing-key revoke --key-id <id>              every file the key signed is refused from now on (S1.74a-r1)
          licence trust                                  the vendor licence keys built into this release (on premises, R-1255); exit 3 when none
          licence revoke --licence-id <id> --reason <text>
                                                         vendor side: revokes one licence file (S1.74a-r1, FR-KRN-ENT-10)   [as]
          licence record --tenant <code> --file <signed.json> [--name <n> --country <cc> --region <r> --size micro|sme|mid|enterprise]
                                                         vendor side: records an on-premises customer's issued licence (no database) so the
                                                         licence service can serve it and count its usage (S1.74a2 review M2)   [as]
          licence clock-reset-request --tenant <code> --reason <text>
                                                         asks to set the licence clock marks back to this server's clock after the
                                                         clock was set ahead by mistake (S1.74a2 review M5); another platform admin approves   [as]
          licence clock-reset --tenant <code>            applies the approved reset (within 24 hours of the approval); recorded as the
                                                         critical security event kernel.licence.clock_reset   [as]
          licence revocation-list --key-id <id> --private-key <file.pem> --out <file.json>
                                                         vendor side, off-line: signs the list of every revoked licence id
          licence revocation-list apply --file <list.json>
                                                         installation side: verifies and applies a vendor list; a customer whose licence
                                                         in force is listed becomes read-only (exit 3 names it)
          pack build --folder <packs/id> --out <file.zip>  checks every object, writes manifest.json, writes the unsigned pack
          pack validate --folder <packs/id>              checks a pack source as build does, writes nothing; exit 3 on a problem (warnings do not fail)
          pack sign --pack <file.zip> --key-id <id> --private-key <file.pem> --out <signed.zip>
                                                         offline, with the vendor's pack key (never in the repository)
          pack publish --file <signed.zip>               verifies and stores the pack in the catalogue (cp.pack_catalog) [as]
          pack list                                      published packs and versions
          release manifest --folder <dir> --version <v> --commit <sha> --built-at <iso time> [--product <name>]
                                                         lists every file of a release folder with its SHA-256 (unsigned; S1.53b)
          release sign --folder <dir> --key-id <id> --private-key <file.pem>
                                                         signs the folder's release-manifest.json, offline, with the vendor's release key
          release maintenance-check                      every customer's maintenance date against this release's date (S1.74a-r1,
                                                         FR-KRN-ENT-09); exit 3 when a customer's maintenance ended before it: do not
                                                         install this release (install.sh stops; migrate refuses that customer)
          release verify --folder <dir> --public-key <file.pem> [--unsigned yes]
                                                         checks the signature and every file; exit 4 when anything differs
          entitlement sign --payload <file.json> --key-id <id> --private-key <file.pem> --out <file.json>
                                                         gives the file a new unique licence id (S1.74a-r1) unless the payload has one
          entitlement draft --edition <starter|business|enterprise> --tenant <code> --out <file.json> [--from <yyyy-mm-dd>] [--to <yyyy-mm-dd>]
                                                         unsigned payload of the next version, pre-filled from the edition template
          entitlement apply --tenant <code> --file <signed.json>
                                                         checks and applies a signed entitlement (future start date: scheduled) [as]
          entitlement history --tenant <code>
          tenant report-refresh [--tenant <code>]        measures each production database (size, job queue, installed packs) for the console's capacity and pack
                                                         views (S1.74b); exit 3 when a database could not be measured
          licence online [--tenant <code>]               on premises: the consented online activation and usage report now
                                                         (cfg.licence.online_activation, cfg.licence.usage_reporting; S1.74a2); exit 3 unless each is ok or off
          licence refresh [--tenant <code>]              records licence-state changes, activates scheduled entitlements,
                                                         takes usage readings (the worker does this every hour)
          usage statement --tenant <code> --month <yyyymm>
          push relay register --tenant <code> [--new-key yes]
                                                         on an on-premises server that sends push through the vendor's relay (Push__Provider=relay):
                                                         makes this installation's signing key, kept in the secret store, and registers it with the
                                                         licence; --new-key makes the next key (a rotation, or after the vendor revoked the old one)
          push relay status                              the relay state, the key id and fingerprint (never the key); exit 3 unless ok
          workflow escalate [--tenant <code>]            moves approval tasks past their time limit to the next level
                                                         (the worker does this every minute; never approves anything)
        Commands marked [as] change customers or entitlements (slice S1.17a, R-037): add --as <platform e-mail> --otp <current
        authenticator code>; the platform user's role must allow the command, and every attempt is in the platform audit. (--code is still
        taken as the authenticator code by the commands that name the customer with --tenant; the tenant commands need --otp, R-541.)
          platform admin-link --email <e> --host <console host> [--recover yes --reason <text>]
                                                         host-only: activation link of a platform admin made by migrate who has
                                                         not activated yet (both of them at the first set-up), or of any while no
                                                         platform admin can sign in; with --recover, of an admin who lost their
                                                         authenticator or password, even while others can sign in (audited)
          tenant provision --code <c> --name <n> --host <h[,h2]> --region <r> --country <CC> --currency <CUR>
                           --size-profile <micro|sme|mid|enterprise> --cluster <n> --legal-name <n>
                           --admin-email <e> --admin-name <n> --entitlement <file.json> [--packs <id[@version],...>]   [as]
          tenant admin-activation-link --code <c>        prints a new activation link for the invited first administrator [as]
          tenant admin-role-repair --code <c> --reason <text>
                                                         Super Admin: restores the protected Tenant Admin role (CR-024) [as]
          tenant admin-grant --code <c> --email <e> --reason <text>
                                                         Super Admin: gives the Tenant Admin role to that user [as]
          tenant admin-revoke --code <c> --email <e> --reason <text>
                                                         Super Admin: takes the Tenant Admin role away, even from the last admin [as]
          auth-key rotate                                adds a new access-token signing key and makes it current
          tenant list
          tenant move-request --tenant <code> --cluster <name> --reason <text>
                                                         asks to move the customer's database to another cluster or region (S1.74a-r1,
                                                         FR-KRN-TEN-06); another platform admin approves it in the console   [as]
          tenant move --tenant <code> --cluster <name> [--backup-folder <dir>]
                                                         carries out the approved move: maintenance, backup, restore on the target, table-by-
                                                         table check, switch; a failed check switches nothing; exit 3 when not moved   [as]
          tenant move-abort --tenant <code> --reason <text>
                                                         ends a move whose process was stopped: connect and service on the source again, the target
                                                         copy dropped; a move that had switched is recorded as moved (S1.74a2 review M3)   [as]
          tenant move-list --tenant <code>               the customer's moves, with the source database each left for the operator
          cluster status --name <n> --status active|full|draining|retired
                                                         provisioning and moves take only an active cluster   [as]
          tenant domain add|verify|remove --tenant <code> --host <h>
                                                         a custom domain (S1.74a-r1, FR-KRN-TEN-08): pending until verify fetched its token from
                                                         http://<h>/.well-known/erp-domain/<token>; a removed domain is never served again   [as]
          tenant domain make-first --tenant <code> --host <h>
                                                         a served domain becomes the first one: links in e-mails and the company code name it; the
                                                         earlier one stays served   [as]
          tenant domain list --tenant <code>
          tenant suspend|resume --code <c> --reason <text>                                          [as]
          tenant backup --code <c> --out <file>          (key from ERP_BACKUP_KEY)                  [as]
          tenant restore --code <c> --file <file> --target-database <name>                          [as]
          audit anchors-publish [--tenant <code>]        copies finished days' audit-chain anchors to the control plane (S1.07 P5);
                                                         without --tenant every customer; exit code 3 when an anchor differs
                                                         from its earlier copy, 4 when a customer could not be done
          audit verify --tenant <code> --from <yyyy-mm-dd> --to <yyyy-mm-dd>
                                                         recomputes the audit hash chain; exit code 3 names the first broken row [as]
          audit archive-drop --tenant <code>             removes from the live log the archived audit months whose archive verifies
                                                         again here, oldest first, at least a day after archival (S1.74a, review H1);
                                                         runs on the customer's owner login; files from Files__Store/Files__Root   [as]
          mail sender --tenant <code> --from <address> [--name <display name>] [--reply-to <address>]
                                                         sender address on the customer's own domain, after the SPF and DKIM
                                                         checks (docs/runbooks/mail-setup.md); sent through the operator relay [as]
          mail server --tenant <code> --host <h> --port <p> --security <starttls|ssl|none> --from <address> [--username <u>]
                                                         the customer's own mail server (on-premises); password from ERP_MAIL_PASSWORD [as]
          mail clear --tenant <code>                     back to the operator relay and its sender address [as]
          mail show --tenant <code>
          mail relay-password                            stores ERP_MAIL_PASSWORD as the password of the operator's own relay (host-only);
                                                         the hosts read it through Mail__Smtp__PasswordRef=platform/mail-smtp-password (R-3216)
          connector sftp-set --tenant <code> --connector <code> --name <n> --host <h> [--port 22] --username <u> --fingerprint <SHA256:...>
                             --auth password|key       an SFTP server for file exchange: address, user, host key and credential together;
                                                         ERP_SFTP_PASSWORD, or ERP_SFTP_KEY_FILE (a key without a passphrase)  [as]
          connector sftp-clear --tenant <code> --connector <code>   switches it off and forgets its credential [as]
          connector list --tenant <code>                 the SFTP servers of a customer (docs/runbooks/file-exchange.md)
          fleet plan --limit <percent> --parallel <n> [--batch-size <n>] [--canaries <code,...>] [--flagged yes|no]
                     [--tenants <code,...>] [--backup yes|no] [--continue-after-canary yes|no]                [as]
                                                         plans a release of pending migrations in batches, canaries first (S1.63a)
          fleet start --run <n> [--reason <text>]      a run over production databases waits for a second platform
                                                         person (console requests); otherwise it runs here, now   [as]
          fleet status [--run <n>]                       runs, or one run's tenants with their outcome
          fleet pause|resume|abort --run <n>             resume runs the rest here, now                             [as]
          fleet retry --run <n> --tenant <code>          migrates a tenant the run left in maintenance again, here  [as]
          fleet hold --run <n> --tenant <code>           keeps that tenant in maintenance on purpose                [as]
          fleet maintenance --tenant <code> --on yes|no --reason <text>
                                                         asks a second platform person to put the database into
                                                         maintenance or take it out (console requests)            [as]
          fleet rollback --run <n> --tenant <code> --reason <text>
                                                         asks a second platform person to restore the tenant's
                                                         pre-migration backup (console requests)                  [as]
          (fleet backups: folder from --backup-folder or ERP_BACKUP_FOLDER, key from ERP_BACKUP_KEY, tools from ERP_PG_BIN)
          tenant environment create --code <c> --kind uat|sandbox --admin-email <e> [--hosts <h,...>] [--allow <e,...>] [--days <n>]
                                                         a masked copy of production in its own database (S1.63b); a sandbox
                                                         needs --days (1 to 90); files to Files__Store/Files__Root  [as]
          tenant environment retire --code <c>-uat|<c>-sandbox --reason <text>                        [as]
          tenant environment expire                      retires every sandbox past its date (cp.sandbox_expiry)   [as]
          tenant environment list [--code <c>]
        """;

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter errors, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(errors);
        if (args.Length == 0 || args[0] is "help" or "--help")
        {
            await output.WriteLineAsync(Usage).ConfigureAwait(false);
            return args.Length == 0 ? 1 : 0;
        }

        try
        {
            var command = args[0] is "migrate" ? "migrate"
                : args.Length > 2 && args[0] == "tenant" && args[1] == "environment" ? "tenant environment " + args[2] // S1.63b: three words
                : args.Length > 2 && args[0] == "push" && args[1] == "relay" ? "push relay " + args[2] // S1.77b: three words
                : args.Length > 2 && args[0] == "licence" && args[1] == "revocation-list" && args[2] == "apply" ? "licence revocation-list apply" // S1.74a-r1
                : args.Length > 2 && args[0] == "tenant" && args[1] == "domain" ? "tenant domain " + args[2] // S1.74a-r1: three words
                : args.Length > 1 ? args[0] + " " + args[1] : args[0];
            var options = Options(args.Skip(command.Count(ch => ch == ' ') + 1).ToArray());
            var context = new Context(output, options);
            return command switch
            {
                "migrate" => await MigrateAsync(context, cancellationToken).ConfigureAwait(false),
                "cluster add" => await ClusterAddAsync(context, cancellationToken).ConfigureAwait(false),
                "cluster credentials" => await ArrangeClustersAsync(context, context.Clusters, takeFromHosts: true, null, cancellationToken).ConfigureAwait(false),
                "signing-key add" => await SigningKeyAddAsync(context, cancellationToken).ConfigureAwait(false),
                "entitlement sign" => await EntitlementSignAsync(context).ConfigureAwait(false),
                "pack build" => await PackBuildAsync(context, cancellationToken).ConfigureAwait(false),
                "pack validate" => await PackValidateAsync(context, cancellationToken).ConfigureAwait(false),
                "pack sign" => await PackSignAsync(context, cancellationToken).ConfigureAwait(false),
                "pack publish" => await PackPublishAsync(context, cancellationToken).ConfigureAwait(false),
                "pack list" => await PackListAsync(context, cancellationToken).ConfigureAwait(false),
                "release manifest" => await ReleaseManifestAsync(context, cancellationToken).ConfigureAwait(false),
                "release sign" => await ReleaseSignAsync(context, cancellationToken).ConfigureAwait(false),
                "release verify" => await ReleaseVerifyAsync(context, cancellationToken).ConfigureAwait(false),
                "release maintenance-check" => await ReleaseMaintenanceCheckAsync(context, cancellationToken).ConfigureAwait(false),
                "entitlement draft" => await EntitlementDraftAsync(context, cancellationToken).ConfigureAwait(false),
                "entitlement apply" => await EntitlementApplyAsync(context, cancellationToken).ConfigureAwait(false),
                "entitlement history" => await EntitlementHistoryAsync(context, cancellationToken).ConfigureAwait(false),
                "push relay register" or "push relay status"
                    => await PushRelayCommands.RunAsync(command, context.Output, context.Option, context.OptionalOption, Context.ControlPlane, context.Secrets, context.Clock, cancellationToken).ConfigureAwait(false),
                "licence refresh" => await LicenceRefreshAsync(context, cancellationToken).ConfigureAwait(false),
                "tenant report-refresh" => await TenantReportAsync(context, cancellationToken).ConfigureAwait(false), // S1.74b (FR-ADM-PLT-06, -08)
                "licence online" => await LicenceOnlineAsync(context, cancellationToken).ConfigureAwait(false), // S1.74a2 (FR-KRN-ENT-11)
                "installation mark" => await InstallationMarkAsync(context, cancellationToken).ConfigureAwait(false),
                "tenant move-request" or "tenant move" or "tenant move-list" or "tenant move-abort" or "cluster status"
                    => await MoveCommands.RunAsync(command, context.Output, context.Option, context.OptionalOption, Context.ControlPlane, context.Secrets, context.Clock,
                        (permission, name, ct) => context.AuthorizedAsync(permission, name, ct), cancellationToken).ConfigureAwait(false),
                "tenant domain add" or "tenant domain verify" or "tenant domain make-first" or "tenant domain remove" or "tenant domain list"
                    => await DomainCommands.RunAsync(command, context.Output, context.Option, Context.ControlPlane, context.Clock,
                        (permission, name, ct) => context.AuthorizedAsync(permission, name, ct), cancellationToken).ConfigureAwait(false),
                // S1.78d: before any arm that reads ERP_CONTROL_PLANE, because install.sh asks this before there is a control plane.
                "licence trust" => await LicenceCommands.TrustAsync(context.Output).ConfigureAwait(false),
                "licence revoke" or "licence revocation-list" or "licence revocation-list apply" or "signing-key revoke" or "licence record"
                    or "licence clock-reset-request" or "licence clock-reset"
                    => await LicenceCommands.RunAsync(command, context.Output, context.Option, context.OptionalOption, Context.ControlPlane, context.Secrets, context.Clock,
                        (permission, name, ct) => context.AuthorizedAsync(permission, name, ct), context.ActorAsync, cancellationToken).ConfigureAwait(false),
                "usage statement" => await UsageStatementAsync(context, cancellationToken).ConfigureAwait(false),
                "workflow escalate" => await WorkflowEscalateAsync(context, cancellationToken).ConfigureAwait(false),
                "platform admin-link" => await PlatformAdminLinkAsync(context, cancellationToken).ConfigureAwait(false),
                "tenant provision" => await ProvisionAsync(context, cancellationToken).ConfigureAwait(false),
                "tenant list" => await ListAsync(context, cancellationToken).ConfigureAwait(false),
                "tenant admin-activation-link" => await ActivationLinkAsync(context, cancellationToken).ConfigureAwait(false),
                "tenant admin-role-repair" => await RecoveryAsync(context, command, (r, a) => r.RepairRoleAsync(a, context.Option("code"), context.OptionalOption("reason"), cancellationToken)).ConfigureAwait(false),
                "tenant admin-grant" => await RecoveryAsync(context, command, (r, a) => r.GrantAsync(a, context.Option("code"), context.Option("email"), context.OptionalOption("reason"), cancellationToken)).ConfigureAwait(false),
                "tenant admin-revoke" => await RecoveryAsync(context, command, (r, a) => r.RevokeAsync(a, context.Option("code"), context.Option("email"), context.OptionalOption("reason"), cancellationToken)).ConfigureAwait(false),
                "auth-key rotate" => await RotateTokenKeyAsync(context, cancellationToken).ConfigureAwait(false),
                "tenant suspend" => await LifecycleAsync(context, suspend: true, cancellationToken).ConfigureAwait(false),
                "tenant resume" => await LifecycleAsync(context, suspend: false, cancellationToken).ConfigureAwait(false),
                "tenant backup" => await BackupAsync(context, cancellationToken).ConfigureAwait(false),
                "tenant restore" => await RestoreAsync(context, cancellationToken).ConfigureAwait(false),
                "audit anchors-publish" => await AnchorsPublishAsync(context, cancellationToken).ConfigureAwait(false),
                "audit verify" => await AuditVerifyAsync(context, cancellationToken).ConfigureAwait(false),
                "audit archive-drop" => await AuditArchiveDropAsync(context, cancellationToken).ConfigureAwait(false),
                "mail sender" => await MailAsync(context, command, (m, a) => m.SetSenderAsync(context.Option("tenant"), context.Option("from"), a, cancellationToken,
                    context.OptionalOption("name"), context.OptionalOption("reply-to"))).ConfigureAwait(false),
                "mail server" => await MailAsync(context, command, (m, a) => m.SetServerAsync(context.Option("tenant"), context.Option("host"),
                    Int(context.Option("port")), context.OptionalOption("security") ?? "starttls", context.OptionalOption("username"), context.Option("from"),
                    Env("ERP_MAIL_PASSWORD"), a, cancellationToken)).ConfigureAwait(false),
                "mail clear" => await MailAsync(context, command, async (m, a) =>
                {
                    if (!await m.ClearAsync(context.Option("tenant"), a, cancellationToken).ConfigureAwait(false))
                    {
                        await context.Output.WriteLineAsync("no mail connector was active").ConfigureAwait(false);
                    }
                }).ConfigureAwait(false),
                "mail show" => await MailShowAsync(context, cancellationToken).ConfigureAwait(false),
                "mail relay-password" => await RelayPasswordAsync(context, cancellationToken).ConfigureAwait(false),
                "connector sftp-set" or "connector sftp-clear" or "connector list" => await SftpAsync(context, command, cancellationToken).ConfigureAwait(false),
                "fleet plan" or "fleet start" or "fleet status" or "fleet pause" or "fleet resume" or "fleet abort" or "fleet retry" or "fleet hold" or "fleet maintenance" or "fleet rollback"
                    => await FleetCommands.RunAsync(command, context.Output, context.Option, context.OptionalOption, Context.ControlPlane, context.Secrets, context.Clock, Context.Migrations,
                        (permission, name, ct) => context.AuthorizedAsync(permission, name, ct), cancellationToken).ConfigureAwait(false),
                "tenant environment create" or "tenant environment retire" or "tenant environment expire" or "tenant environment list"
                    => await EnvironmentCommands.RunAsync(command, context.Output, context.Option, context.OptionalOption, Context.ControlPlane, context.Secrets, context.Clock, Context.Migrations,
                        (permission, name, ct) => context.AuthorizedAsync(permission, name, ct), cancellationToken).ConfigureAwait(false),
                _ => throw new ArgumentException($"Unknown command '{command}'.\n{Usage}"),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or IOException or CryptographicException or Npgsql.NpgsqlException)
        {
            await errors.WriteLineAsync("error: " + ex.Message).ConfigureAwait(false);
            return 2;
        }
    }

    private sealed class Context(TextWriter output, Dictionary<string, string> options)
    {
        private readonly Lazy<EncryptedFileSecretStore> _hosts = new(() => EncryptedFileSecretStore.FromSettings(Env("ERP_SECRETS_FILE"), Env("ERP_SECRETS_KEY")));

        // X2 (R-3340): the credentials of the database servers' administrators, in a file and under a key no host has.
        private readonly Lazy<EncryptedFileSecretStore> _operators = new(() => new EncryptedFileSecretStore(
            Required(Env("ERP_OPERATOR_SECRETS_FILE"), "ERP_OPERATOR_SECRETS_FILE"), Convert.FromBase64String(Required(Env("ERP_OPERATOR_SECRETS_KEY"), "ERP_OPERATOR_SECRETS_KEY")), ownerOnly: true));

        public TextWriter Output { get; } = output;

#pragma warning disable CA1859 // the commands take the clock as IClock (injected clock rule), not the concrete system clock
        public IClock Clock { get; } = new SystemClock();
#pragma warning restore CA1859

        /// <remarks>S1.74a-r1 (R-1253): <c>Deployment__Mode</c> is the same host setting the API and worker read (<c>saas</c> when absent).</remarks>
        public static ControlPlaneOptions ControlPlane => new()
        {
            ConnectionString = Required(Env("ERP_CONTROL_PLANE"), "ERP_CONTROL_PLANE"),
            DeploymentMode = DeploymentModes.FromSetting(Env("Deployment__Mode")),
        };

        public ISecretStore Secrets => field ??= new OperatorSecretStore(_hosts.Value, new LazyStore(_operators));

        public ClusterCredentials Clusters => new(ControlPlane, _hosts.Value, _operators.Value);

        /// <summary>The operator's settings are asked for only by a command that needs an administrator's credential.</summary>
        private sealed class LazyStore(Lazy<EncryptedFileSecretStore> store) : ISecretStore
        {
            public Task<string?> GetAsync(string reference, CancellationToken cancellationToken) => store.Value.GetAsync(reference, cancellationToken);

            public Task PutAsync(string reference, string value, CancellationToken cancellationToken) => store.Value.PutAsync(reference, value, cancellationToken);

            public Task RemoveFolderAsync(string folder, CancellationToken cancellationToken) => store.Value.RemoveFolderAsync(folder, cancellationToken);

            public Task<int> CountFolderAsync(string folder, CancellationToken cancellationToken) => store.Value.CountFolderAsync(folder, cancellationToken);
        }

        public static MigrationSet Migrations
        {
            get
            {
                var root = Env("ERP_MIGRATIONS_ROOT") ?? Path.Combine(AppContext.BaseDirectory, "migrations");
                return MigrationSet.FromRoot(root);
            }
        }

        public ControlPlaneAdmin Admin => new(ControlPlane, Secrets, Clock);

        public string Option(string name) => options.TryGetValue(name, out var value) ? value : throw new ArgumentException($"--{name} is required.");

        public string? OptionalOption(string name) => options.GetValueOrDefault(name);

        /// <summary>Host-only commands: the platform user named in ERP_PLATFORM_ACTOR (default the first admin), as before S1.17a.</summary>
        public Task<PlatformActor> ActorAsync(CancellationToken cancellationToken) =>
            Admin.ActorAsync(Required(Env("ERP_PLATFORM_ACTOR") ?? Env("ERP_PLATFORM_ADMIN_EMAIL"), "ERP_PLATFORM_ACTOR"), cancellationToken);

        /// <summary>
        /// Commands that change customers or entitlements (slice S1.17a, ruling Q5, R-037): the platform user of <c>--as</c>,
        /// proven by a current authenticator code in <c>--otp</c> (or <c>--code</c>, see <see cref="AuthenticatorCode"/>), whose role holds <paramref name="permission"/>.
        /// </summary>
        public Task<PlatformActor> AuthorizedAsync(string permission, string command, CancellationToken cancellationToken) =>
            new PlatformCommandAuthority(ControlPlane, Secrets, Clock).AuthorizeAsync(OptionalOption("as"), AuthenticatorCode(command), permission, command, cancellationToken);

        /// <summary>
        /// The authenticator code: <c>--otp</c>, or <c>--code</c> on a command that does not use <c>--code</c> for the customer (R-541, found by the
        /// S1.53b install test: the <c>tenant</c> commands name the customer with <c>--code</c>, so their authenticator code could never be given).
        /// </summary>
        public string? AuthenticatorCode(string command) =>
            OptionalOption("otp") ?? (CustomerByCode.Contains(command) ? null : OptionalOption("code"));
    }

    /// <summary>The <c>[as]</c> commands whose <c>--code</c> is the customer's code; their authenticator code is given with <c>--otp</c> (R-541).</summary>
    public static IReadOnlySet<string> CustomerByCode { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "tenant provision", "tenant admin-activation-link", "tenant admin-role-repair", "tenant admin-grant", "tenant admin-revoke",
        "tenant suspend", "tenant resume", "tenant backup", "tenant restore", "tenant environment create", "tenant environment retire",
    };

    private static async Task<int> MigrateAsync(Context c, CancellationToken cancellationToken)
    {
        SchemaMigrationResult? controlPlane = null;
        var clusters = c.Clusters; // its settings are missing: said before anything is changed
        var admin = await c.Admin.BootstrapAsync(Context.Migrations, Required(Env("ERP_PLATFORM_ADMIN_EMAIL"), "ERP_PLATFORM_ADMIN_EMAIL"),
            Required(Env("ERP_PLATFORM_ADMIN_NAME"), "ERP_PLATFORM_ADMIN_NAME"), cancellationToken, r => controlPlane = r,
            Env("ERP_PLATFORM_ADMIN2_EMAIL") is { } second ? (second, Required(Env("ERP_PLATFORM_ADMIN2_NAME"), "ERP_PLATFORM_ADMIN2_NAME")) : null).ConfigureAwait(false);
        await TokenSigningKeys.EnsureAsync(c.Secrets, NewTokenKeyId(c.Clock), cancellationToken).ConfigureAwait(false);
        // Slice S1.17a: the platform console's own token key and the platform field key (authenticator secrets of vendor staff).
        await TokenSigningKeys.EnsureAsync(c.Secrets, "ck-" + c.Clock.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), TokenSigningKeys.ConsolePrefix, cancellationToken).ConfigureAwait(false);
        await PlatformFieldKey.EnsureAsync(c.Secrets, cancellationToken).ConfigureAwait(false);
        // G19 (R-3379): the key of the deletion certificates is made with the installation, so that a restored backup of it can check a certificate made later.
        await TokenSigningKeys.EnsureAsync(c.Secrets, "dc-" + c.Clock.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), TokenSigningKeys.CertificatePrefix, cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"control plane: up to date, {controlPlane?.Applied} applied, {controlPlane?.AlreadyApplied} already applied (token signing keys present)").ConfigureAwait(false);
        var admins = await c.Admin.ActiveAdminsAsync(cancellationToken).ConfigureAwait(false);
        var hindrance = admins.Count < 2 && Env("ERP_PLATFORM_ADMIN2_EMAIL") is { } named ? await c.Admin.SecondAdminHindranceAsync(named, cancellationToken).ConfigureAwait(false) : null;
        await c.Output.WriteLineAsync(admins.Count >= 2
            ? $"platform administrators: {admins.Count}"
            : "platform administrators: 1; WARNING nobody can approve their requests (people, licences, releases): " + (hindrance is null
                ? "set ERP_PLATFORM_ADMIN2_EMAIL and ERP_PLATFORM_ADMIN2_NAME to a second person and run migrate again"
                : $"{Env("ERP_PLATFORM_ADMIN2_EMAIL")} (ERP_PLATFORM_ADMIN2_EMAIL) {hindrance}, so no second administrator was made: name another person there and run migrate again")).ConfigureAwait(false);
        await MarkStoresAsync(c, takeOver: null, cancellationToken).ConfigureAwait(false);
        if (c.OptionalOption("control-plane-only") == "yes")
        {
            // Slice S1.63a: the customers are migrated by a fleet release (fleet plan, fleet start), not all at once.
            await c.Output.WriteLineAsync("customers: not migrated (control plane only); plan a fleet release next").ConfigureAwait(false);
            await ArrangeClustersAsync(c, clusters, takeFromHosts: false, null, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        var actor = Env("ERP_PLATFORM_ACTOR") is { } email ? await c.Admin.ActorAsync(email, cancellationToken).ConfigureAwait(false) : admin;
        var outcomes = await new FleetMigrator(Context.ControlPlane, c.Secrets, c.Clock, Context.Migrations).MigrateAsync(actor, c.OptionalOption("tenant"), cancellationToken).ConfigureAwait(false);
        foreach (var o in outcomes)
        {
            await c.Output.WriteLineAsync(o.Succeeded
                ? $"{o.Code}: ok, {o.Applied} applied, schema {o.SchemaVersion}"
                : $"{o.Code}: FAILED, now in maintenance: {o.Error}").ConfigureAwait(false);
            foreach (var warning in o.Warnings)
            {
                await c.Output.WriteLineAsync($"{o.Code}: WARNING {warning}; a platform Super Admin can run `tenant admin-role-repair --code {o.Code} --reason ...`").ConfigureAwait(false);
            }

            if (o.GrantsRevoked > 0)
            {
                await c.Output.WriteLineAsync($"{o.Code}: {o.GrantsRevoked} permission(s) taken from shipped roles that no longer include them").ConfigureAwait(false);
            }

            foreach (var role in o.RolesHoldingExcluded)
            {
                await c.Output.WriteLineAsync($"{o.Code}: REVIEW role {role}: no shipped role of this kind includes them; the role is the customer's own, so its administrator decides").ConfigureAwait(false);
            }

            foreach (var role in o.RolesLackingAnnounced)
            {
                await c.Output.WriteLineAsync($"{o.Code}: REVIEW role {role}: the shipped role now includes them because its pages need them; the role is the customer's own, so its administrator adds them or leaves them out on purpose").ConfigureAwait(false);
            }

            foreach (var off in o.SwitchesOff)
            {
                await c.Output.WriteLineAsync($"{o.Code}: REVIEW setting {off}").ConfigureAwait(false);
            }

            if (o.Authenticator is { } box)
            {
                await c.Output.WriteLineAsync($"{o.Code}: the box \"needs an authenticator app\" is ticked for {box.Ticked} user(s)" + (box.TickedFromSetting > 0 ? $", for {box.TickedFromSetting} of them because a setting asked it of that one person" : string.Empty)).ConfigureAwait(false);
                if (box.NoLongerAsked > 0)
                {
                    await c.Output.WriteLineAsync($"{o.Code}: REVIEW authenticator: {box.NoLongerAsked} user(s) were asked for an app only because the role Employee counted as a powerful one and are asked no longer; {box.NoLongerAskedWithApp} of them set an app up and are still asked for its code until they remove it; an administrator ticks the box of anybody who needs one").ConfigureAwait(false);
                }
            }

            foreach (var sending in o.SendingNames)
            {
                await c.Output.WriteLineAsync($"{o.Code}: REVIEW {sending}: it sent names of people, which are personal now, so from this release its files leave the name columns out and keep the employee number; tell whoever receives them (a file with names is made by hand in the export centre, with a reason)").ConfigureAwait(false);
            }

            if (o.NoAdministratorOfAllCompanies)
            {
                await c.Output.WriteLineAsync($"{o.Code}: REVIEW administrators: the customer has several companies and no tenant administrator for all of them, so nobody there can change what the companies share; a platform Super Admin gives somebody the role with `tenant admin-grant --code {o.Code} --email ... --reason ...`").ConfigureAwait(false);
            }

            foreach (var account in o.AccountsPastTheirLastDay)
            {
                await c.Output.WriteLineAsync($"{o.Code}: REVIEW account {account}: its access has ended by its date, so it no longer signs in and the next daily run disables it; an administrator gives it a later date first if the person still needs it").ConfigureAwait(false);
            }

            if (o.AllAdministratorsEnded)
            {
                await c.Output.WriteLineAsync($"{o.Code}: REVIEW administrators: the access of every active tenant administrator has ended by its date, so none of them can sign in; a platform Super Admin removes the date with `tenant admin-grant --code {o.Code} --email ... --reason ...`").ConfigureAwait(false);
            }

            else if (o.NoAdministratorStays)
            {
                await c.Output.WriteLineAsync($"{o.Code}: REVIEW administrators: every active tenant administrator (or every one for all companies) has an end date, so after the last of these days nobody can administer what the customer shares; an administrator removes the date of a colleague, or a platform Super Admin does with `tenant admin-grant --code {o.Code} --email ... --reason ...`").ConfigureAwait(false);
            }

            foreach (var template in o.ImportTemplatesLeavingOut)
            {
                await c.Output.WriteLineAsync($"{o.Code}: REVIEW import template {template}: the customer changed this template, so it was not updated; its administrator adds the columns in the template designer").ConfigureAwait(false);
            }

            foreach (var template in o.DocumentTemplatesKept)
            {
                await c.Output.WriteLineAsync($"{o.Code}: REVIEW document template {template}: the customer changed this text, so it was not updated; the shipped text also prints these fields, and its administrator decides whether to add them").ConfigureAwait(false);
            }

            foreach (var choice in o.ChoicesKept)
            {
                await c.Output.WriteLineAsync($"{o.Code}: REVIEW choice {choice}: the customer changed this entry, so what the release adds to it was left out; its administrator sets it on the page of the list (for letters: Letters, Letter types)").ConfigureAwait(false);
            }
        }

        await c.Output.WriteLineAsync($"customers: {outcomes.Count(o => o.Succeeded)} migrated, {outcomes.Count(o => !o.Succeeded)} failed").ConfigureAwait(false);
        if (outcomes.Any(o => !o.Succeeded))
        {
            return 3; // the way back to the release before stays open: the credentials are arranged by the run that succeeds
        }

        if (c.OptionalOption("tenant") is null)
        {
            await ArrangeClustersAsync(c, clusters, takeFromHosts: true, null, cancellationToken).ConfigureAwait(false); // what is left to do stands in its REVIEW line
        }

        return 0;
    }

    /// <summary>X2 (R-3340): administrator credentials into the operator's store, the console's login on every database server; exit 3 when something is left to do.</summary>
    private static async Task<int> ArrangeClustersAsync(Context c, ClusterCredentials clusters, bool takeFromHosts, string? name, CancellationToken cancellationToken)
    {
        var outcomes = await clusters.ArrangeAsync(takeFromHosts, name, cancellationToken).ConfigureAwait(false);
        foreach (var o in outcomes)
        {
            await c.Output.WriteLineAsync($"cluster {o.Cluster}: " + (o.Missing ? "REVIEW no administrator credential is stored; give it again with `cluster add`"
                : o.Refused ? "REVIEW the server cannot be reached or does not take the stored administrator credential, nothing was taken out of a store; the console has no login there until `cluster add` or `cluster credentials` succeeds"
                : "administrator credential in the operator's store, console login ready"
                    + (o.Taken ? ", taken out of the hosts' store: give the administrator a new password when convenient" : string.Empty)
                    + (o.StillWithHosts ? "; still in the hosts' store for the hosts of the release before: run `cluster credentials` when they are out of service" : string.Empty))).ConfigureAwait(false);
        }

        return outcomes.Any(o => o.Missing || o.Refused) ? 3 : 0;
    }

    private static async Task<int> InstallationMarkAsync(Context c, CancellationToken cancellationToken)
    {
        (PlatformActor, string)? takeOver = null;
        if (c.OptionalOption("take-over") == "yes")
        {
            takeOver = (await c.AuthorizedAsync(PlatformPermissions.TenantsDelete, "installation mark", cancellationToken).ConfigureAwait(false), c.Option("reason"));
        }

        return await MarkStoresAsync(c, takeOver, cancellationToken).ConfigureAwait(false) ? 0 : 3;
    }

    /// <summary>
    /// G19 (R-3721): the mark of this installation in every place customers' data stands outside the databases, as far as this command knows the places (the settings of the hosts as environment variables). It never fails
    /// `migrate`: a place without the mark only means that no customer can be deleted. True when every place asked for carries it.
    /// </summary>
    private static async Task<bool> MarkStoresAsync(Context c, (PlatformActor Actor, string Reason)? takeOver, CancellationToken cancellationToken)
    {
        await using var control = new Npgsql.NpgsqlConnection(Context.ControlPlane.ConnectionString);
        await control.OpenAsync(cancellationToken).ConfigureAwait(false);
        var id = await InstallationMark.IdAsync(control, cancellationToken).ConfigureAwait(false);
        var (store, _, s3) = DocumentRegistration.HostSettings(name => Env(name.Replace(":", "__", StringComparison.Ordinal)));
        var all = true;
        foreach (var (place, folder, known) in new[]
        {
            ("file store", store.Store == "local" ? store.Root : null, store.Store != "local" || store.Root is not null),
            ("backup folder", Env("ERP_BACKUP_FOLDER"), Env("ERP_BACKUP_FOLDER") is not null),
            ("exchange folder", c.OptionalOption("exchange-folder"), c.OptionalOption("exchange-folder") is not null),
        })
        {
            if (!known)
            {
                continue;
            }

            string said;
            try
            {
                var kept = folder is not null ? InstallationMark.Folder(folder) : DocumentRegistration.CreateStore(store, s3, c.Secrets);
                var before = await InstallationMark.EnsureAsync(kept, ct => place == "file store" ? kept.HoldsCustomersAsync(ct) : Task.FromResult(InstallationMark.HoldsFiles(folder!)),
                    id, c.Clock.UtcNow, takeOver is not null, cancellationToken).ConfigureAwait(false);
                said = before switch
                {
                    MarkState.Own => "carries this installation's mark",
                    MarkState.None => "marked as this installation's",
                    MarkState.Unclaimed when takeOver is not null => "marked as this installation's, with the files it already held",
                    MarkState.Unclaimed => "REVIEW not marked, because it already holds files: whether they are this installation's alone, a platform administrator says with 'installation mark --take-over yes --reason <text>'; until then no customer can be deleted (docs/runbooks/customer-leaves.md)",
                    _ when takeOver is not null => "taken over from another installation",
                    _ => "REVIEW it carries the mark of ANOTHER installation, so no customer can be deleted here: give each installation its own; after a restore on another server see docs/runbooks/customer-leaves.md",
                };
                var asked = before is MarkState.Foreign or MarkState.Unclaimed;
                all &= !asked || takeOver is not null;
                if (asked && takeOver is var (actor, reason))
                {
                    await PlatformAudit.WriteAsync(control, null, c.Clock, actor, "installation.mark_take_over", null, new { place, before = before.ToString().ToLowerInvariant(), reason }, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                all = false;
                said = $"WARNING not marked ({e.GetType().Name}: {e.Message}); until it is, no customer can be deleted";
            }

            await c.Output.WriteLineAsync($"{place}: {said}").ConfigureAwait(false);
        }

        return all;
    }

    private static async Task<int> ClusterAddAsync(Context c, CancellationToken cancellationToken)
    {
        var actor = await c.ActorAsync(cancellationToken).ConfigureAwait(false);
        var credential = new DatabaseCredential(c.Option("admin-user"), Required(Env("ERP_CLUSTER_ADMIN_PASSWORD"), "ERP_CLUSTER_ADMIN_PASSWORD"));
        await c.Admin.AddClusterAsync(actor, c.Option("name"), c.Option("region"), c.Option("host"), Int(c.Option("port")), Int(c.Option("max-databases")), credential, cancellationToken,
            allowAddressChange: c.OptionalOption("change-address") == "yes").ConfigureAwait(false);
        await c.Output.WriteLineAsync($"cluster {c.Option("name")}: registered").ConfigureAwait(false);
        return await ArrangeClustersAsync(c, c.Clusters, takeFromHosts: false, c.Option("name"), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> SigningKeyAddAsync(Context c, CancellationToken cancellationToken)
    {
        var actor = await c.ActorAsync(cancellationToken).ConfigureAwait(false);
        using var key = ECDsa.Create();
        key.ImportFromPem(await File.ReadAllTextAsync(c.Option("public-key"), cancellationToken).ConfigureAwait(false));
        await c.Admin.AddSigningKeyAsync(actor, c.Option("key-id"), c.OptionalOption("purpose") ?? "entitlement", key.ExportSubjectPublicKeyInfo(), cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"signing key {c.Option("key-id")}: registered").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> EntitlementSignAsync(Context c)
    {
        var payload = EntitlementPayload.FromJson(JsonNode.Parse(await File.ReadAllTextAsync(c.Option("payload")).ConfigureAwait(false)) as JsonObject
            ?? throw new InvalidDataException("The payload file is not a JSON object."));
        payload = payload.LicenceId is null ? payload with { LicenceId = Guid.CreateVersion7(c.Clock.UtcNow) } : payload; // S1.74a-r1 (FR-KRN-ENT-10): a unique id per file
        var signed = SignedEntitlement.Sign(payload, c.Option("key-id"), await File.ReadAllTextAsync(c.Option("private-key")).ConfigureAwait(false));
        await File.WriteAllTextAsync(c.Option("out"), signed.ToFileJson()).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"entitlement for {payload.Tenant} v{payload.Version}: signed, licence id {payload.LicenceId}").ConfigureAwait(false);
        return 0;
    }

    /// <summary>S1.74a-r1 (FR-KRN-ENT-09, R-1258): the maintenance block, before a release replaces anything.</summary>
    private static async Task<int> ReleaseMaintenanceCheckAsync(Context c, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(c.Clock.UtcNow.UtcDateTime);
        var checks = await ReleaseMaintenance.CheckAllAsync(Context.ControlPlane, today, cancellationToken).ConfigureAwait(false);
        var (version, releasedOn) = ReleaseMaintenance.Shipped;
        await c.Output.WriteLineAsync($"release {version} of {releasedOn:yyyy-MM-dd}: {checks.Count} customer(s)").ConfigureAwait(false);
        foreach (var check in checks)
        {
            await c.Output.WriteLineAsync(check.Unverified
                ? $"{check.Code}: BLOCKED, the stored licence does not verify (changed after signing); apply the vendor's file again"
                : check.Blocked
                ? $"{check.Code}: BLOCKED, maintenance ended {check.MaintenanceExpiresAt:yyyy-MM-dd}; keep the installed release or renew maintenance first"
                : $"{check.Code}: ok ({(check.MaintenanceExpiresAt is { } end ? "maintenance to " + end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "no maintenance date")})").ConfigureAwait(false);
        }

        return checks.Any(x => x.Blocked) ? 3 : 0;
    }

    /// <summary>Slice S1.53b (Build item 8): writes the unsigned manifest of a release folder (every file and its SHA-256).</summary>
    private static async Task<int> ReleaseManifestAsync(Context c, CancellationToken cancellationToken)
    {
        var folder = c.Option("folder");
        var builtAt = DateTimeOffset.Parse(c.Option("built-at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        var manifest = ReleaseManifest.FromFolder(folder, c.OptionalOption("product") ?? "erp", c.Option("version"), c.Option("commit"), builtAt);
        await File.WriteAllTextAsync(Path.Combine(folder, ReleaseManifest.FileName), new SignedRelease(manifest, null, null).ToFileJson(), cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"release {manifest.Version}: {manifest.Files.Count} files listed (check a folder with release verify)").ConfigureAwait(false);
        return 0;
    }

    /// <summary>Slice S1.53b: signs a release folder's manifest offline with the vendor's release key (never in the repository).</summary>
    private static async Task<int> ReleaseSignAsync(Context c, CancellationToken cancellationToken)
    {
        var path = Path.Combine(c.Option("folder"), ReleaseManifest.FileName);
        var unsigned = SignedRelease.Parse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
        var signed = SignedRelease.Sign(unsigned.Manifest, c.Option("key-id"), await File.ReadAllTextAsync(c.Option("private-key"), cancellationToken).ConfigureAwait(false));
        await File.WriteAllTextAsync(path, signed.ToFileJson(), cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"release {signed.Manifest.Version}: signed with {signed.KeyId}").ConfigureAwait(false);
        return 0;
    }

    /// <summary>Slice S1.53b: checks a release folder against its manifest and the manifest's signature against the vendor's public key; exit 4 on any difference.</summary>
    private static async Task<int> ReleaseVerifyAsync(Context c, CancellationToken cancellationToken)
    {
        var folder = c.Option("folder");
        var release = SignedRelease.Parse(await File.ReadAllTextAsync(Path.Combine(folder, ReleaseManifest.FileName), cancellationToken).ConfigureAwait(false));
        var problems = new List<string>();
        if (release.IsSigned)
        {
            if (!release.Verify(await File.ReadAllTextAsync(c.Option("public-key"), cancellationToken).ConfigureAwait(false)))
            {
                problems.Add($"the signature (key {release.KeyId}) does not match the vendor's public key");
            }
        }
        else if (c.OptionalOption("unsigned") != "yes")
        {
            problems.Add("the release manifest is not signed (a test build may be checked with --unsigned yes)");
        }

        problems.AddRange(release.Manifest.Check(folder));
        foreach (var problem in problems)
        {
            await c.Output.WriteLineAsync("  " + problem).ConfigureAwait(false);
        }

        await c.Output.WriteLineAsync(problems.Count == 0
            ? $"release {release.Manifest.Version} ({release.Manifest.Commit}): {release.Manifest.Files.Count} files verified{(release.IsSigned ? ", signature valid (" + release.KeyId + ")" : ", not signed")}"
            : $"release {release.Manifest.Version}: {problems.Count} problem(s); do not install").ConfigureAwait(false);
        return problems.Count == 0 ? 0 : 4;
    }

    /// <summary>Every module's pack object handlers (D-10), for building and provisioning.</summary>
    private static IReadOnlyList<IPackObjectHandler> PackHandlers { get; } = [.. KernelPackHandlers.All, .. Erp.Hrm.Infrastructure.Policies.HrmPackHandlers.Default];

    /// <summary>Slice S1.23b (Build item 8): checks a pack source folder and writes its manifest and the unsigned pack file.</summary>
    private static async Task<int> PackBuildAsync(Context c, CancellationToken cancellationToken)
    {
        var (manifest, pack) = PackArchive.Build(c.Option("folder"), PackHandlers);
        await File.WriteAllBytesAsync(c.Option("out"), pack, cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"pack {manifest.Id} {manifest.Version}: built, {manifest.Objects.Count} objects ({string.Join(", ", manifest.Objects.GroupBy(o => o.Type).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Count()} {g.Key}"))}); sign it next").ConfigureAwait(false);
        return 0;
    }

    /// <summary>S1.74b (FR-KRN-CFG-07, R-1516): the vendor's check of a pack source before release; builds in a scratch copy and writes nothing.</summary>
    private static async Task<int> PackValidateAsync(Context c, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var report = PackAuthoring.ValidateFolder(c.Option("folder"), PackHandlers);
        await c.Output.WriteLineAsync(report.Ok
            ? $"pack {report.PackId} {report.Version}: valid, {report.Objects} objects"
            : "pack: not valid").ConfigureAwait(false);
        foreach (var problem in report.Problems)
        {
            await c.Output.WriteLineAsync("problem: " + problem).ConfigureAwait(false);
        }

        foreach (var warning in report.Warnings)
        {
            await c.Output.WriteLineAsync("warning: " + warning).ConfigureAwait(false);
        }

        return report.Ok ? 0 : 3;
    }

    /// <summary>Slice S1.23b: signs a built pack offline with the vendor's private pack key (ruling Q6: never in the repository or the control plane).</summary>
    private static async Task<int> PackSignAsync(Context c, CancellationToken cancellationToken)
    {
        var signed = PackArchive.Sign(await File.ReadAllBytesAsync(c.Option("pack"), cancellationToken).ConfigureAwait(false), c.Option("key-id"),
            await File.ReadAllTextAsync(c.Option("private-key"), cancellationToken).ConfigureAwait(false));
        await File.WriteAllBytesAsync(c.Option("out"), signed, cancellationToken).ConfigureAwait(false);
        var manifest = PackArchive.Open(signed).Manifest;
        await c.Output.WriteLineAsync($"pack {manifest.Id} {manifest.Version}: signed with {c.Option("key-id")}").ConfigureAwait(false);
        return 0;
    }

    /// <summary>Slice S1.23b: verifies a signed pack and adds it to the catalogue; customers then see it as available (ruling Q8).</summary>
    private static async Task<int> PackPublishAsync(Context c, CancellationToken cancellationToken)
    {
        var actor = await c.AuthorizedAsync(PlatformPermissions.PacksPublish, "pack publish", cancellationToken).ConfigureAwait(false);
        var result = await PackCatalog.PublishAsync(Context.ControlPlane.ConnectionString, actor, await File.ReadAllBytesAsync(c.Option("file"), cancellationToken).ConfigureAwait(false), c.Clock, cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync(result.AlreadyPublished
            ? $"pack {result.PackId} {result.Version}: already published (same file); nothing changed"
            : $"pack {result.PackId} {result.Version}: published").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> PackListAsync(Context c, CancellationToken cancellationToken)
    {
        await using var cp = new NpgsqlConnection(Context.ControlPlane.ConnectionString);
        await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync("pack\tkind\tversion\tcompatible_from\treleased_at\tobjects").ConfigureAwait(false);
        foreach (var p in await PackCatalog.ListAsync(cp, cancellationToken).ConfigureAwait(false))
        {
            await c.Output.WriteLineAsync(string.Join('\t', p.PackId, p.Kind, p.Version, p.CompatibleFrom, p.ReleasedAt.ToString("u", CultureInfo.InvariantCulture),
                (p.Manifest["objects"] as JsonArray)?.Count.ToString(CultureInfo.InvariantCulture) ?? "0")).ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> EntitlementDraftAsync(Context c, CancellationToken cancellationToken)
    {
        var edition = c.Option("edition");
        if (edition is not ("starter" or "business" or "enterprise"))
        {
            throw new ArgumentException("--edition is starter, business or enterprise (the three templates, D-26).");
        }

        var folder = Env("ERP_TEMPLATES_ROOT") ?? Path.Combine(AppContext.BaseDirectory, "EntitlementTemplates");
        var template = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, edition + ".json"), cancellationToken).ConfigureAwait(false)) as JsonObject
            ?? throw new InvalidDataException("The template is not a JSON object.");
        var payload = await Applier(c).DraftAsync(c.Option("tenant"), template, Date(c.OptionalOption("from")), Date(c.OptionalOption("to")), cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(c.Option("out"), payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"entitlement draft for {c.Option("tenant")} v{payload["version"]}: written to {c.Option("out")}; review every value (the template's are placeholders), then sign it").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> EntitlementApplyAsync(Context c, CancellationToken cancellationToken)
    {
        var actor = await c.AuthorizedAsync(PlatformPermissions.EntitlementsManage, "entitlement apply", cancellationToken).ConfigureAwait(false);
        var result = await Applier(c).ApplyAsync(actor, c.Option("tenant"), await File.ReadAllTextAsync(c.Option("file"), cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        var modules = result.ModulesInstalled.Count == 0 ? "no new modules" : "installed " + string.Join(", ", result.ModulesInstalled);
        await c.Output.WriteLineAsync(result.Status == "scheduled"
            ? $"{result.Tenant}: entitlement v{result.Version} scheduled from {result.EffectiveFrom:yyyy-MM-dd} ({modules})"
            : $"{result.Tenant}: entitlement v{result.Version} in force, state {result.Status}{(result.Superseded is { } old ? $", supersedes v{old}" : string.Empty)} ({modules}); API hosts apply it within their host cache time").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> EntitlementHistoryAsync(Context c, CancellationToken cancellationToken)
    {
        await c.Output.WriteLineAsync("version\tedition\tstatus\tfrom\tto\tstate_since\tapplied_at\tapplied_by\tmodules").ConfigureAwait(false);
        foreach (var r in await Applier(c).HistoryAsync(c.Option("tenant"), cancellationToken).ConfigureAwait(false))
        {
            await c.Output.WriteLineAsync(string.Join('\t', r.Version.ToString(CultureInfo.InvariantCulture), r.Edition, r.Status, r.EffectiveFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                r.ExpiresAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "perpetual", r.StateSince.ToString("u", CultureInfo.InvariantCulture),
                r.CreatedAt.ToString("u", CultureInfo.InvariantCulture), r.AppliedBy, string.Join(',', r.Modules))).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>One escalation run for every served customer, or one (slice S1.10b), as the worker's loop does it.</summary>
    private static async Task<int> WorkflowEscalateAsync(Context c, CancellationToken cancellationToken)
    {
        var services = new ServiceCollection();
        services.AddSingleton(c.Clock);
        services.AddSingleton(TimeProvider.System);
        services.AddWorkflowEscalation(Context.ControlPlane, c.Secrets, TimeSpan.Zero);
        await using var provider = services.BuildServiceProvider();
        var failed = false;
        foreach (var o in await provider.GetRequiredService<WorkflowEscalationRunner>().RunAsync(c.OptionalOption("tenant"), cancellationToken).ConfigureAwait(false))
        {
            failed |= o.Error is not null;
            await c.Output.WriteLineAsync(o switch
            {
                { Error: { } error } => $"{o.Code}: FAILED: {error}",
                { Skipped: { } mode } => $"{o.Code}: skipped (access mode {mode})",
                _ => $"{o.Code}: {o.Run!.Escalated} escalated, {o.Run.NotPossible} with nobody above (overdue), {o.Run.DueDatesSet} time limits set",
            }).ConfigureAwait(false);
        }

        return failed ? 3 : 0;
    }

    private static async Task<int> LicenceRefreshAsync(Context c, CancellationToken cancellationToken)
    {
        // S1.77b: with the push relay settings present, the refresh also presents the licence to the relay (R-1094).
        using var relay = Erp.Kernel.Infrastructure.Notifications.Push.Relay.PushRelayClientOptions.From(Env("Push__Relay__BaseAddress"), Env("Push__Relay__KeyRef")) is { } relayOptions
            ? new Erp.Kernel.Infrastructure.Notifications.Push.Relay.PushRelayRegistrar(relayOptions, new Erp.Kernel.Infrastructure.Notifications.Push.Relay.InstallationKeyStore(relayOptions, c.Secrets), c.Clock)
            : null;
        var outcomes = await new LicenceMaintenance(Context.ControlPlane, c.Secrets, c.Clock, new Erp.Hrm.Infrastructure.Employments.ActiveEmployeeCounter(), relay).RunAsync(c.OptionalOption("tenant"), cancellationToken).ConfigureAwait(false);
        foreach (var o in outcomes)
        {
            await c.Output.WriteLineAsync(o.Error is null
                ? $"{o.Code}: state {o.State}{(o.Changed ? $" (was {o.PreviousState})" : string.Empty)}{(o.Activated is { } v ? $", scheduled v{v} now in force" : string.Empty)}, {o.Readings} usage readings, {o.LimitEventsCopied} limit events copied{(o.PushRelay is { } relayState ? $", push relay {relayState}" : string.Empty)}"
                : $"{o.Code}: FAILED: {o.Error}").ConfigureAwait(false);
        }

        return outcomes.Any(o => o.Error is not null) ? 3 : 0;
    }

    /// <summary>S1.74a2 (FR-KRN-ENT-11, R-1378): the consented online activation and usage report now (on premises; host-only). Exit 3 when a step did not succeed.</summary>
    private static async Task<int> TenantReportAsync(Context c, CancellationToken cancellationToken)
    {
        var outcomes = await new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.TenantReports(Context.ControlPlane, c.Secrets, c.Clock)
            .RefreshAsync(c.OptionalOption("tenant"), cancellationToken).ConfigureAwait(false);
        foreach (var o in outcomes)
        {
            await c.Output.WriteLineAsync(o.Ok ? $"{o.Customer}: measured, {o.Packs} pack(s)" : $"{o.Customer}: FAILED: {o.Error}").ConfigureAwait(false);
        }

        return outcomes.Any(o => !o.Ok) ? 3 : 0;
    }

    private static async Task<int> LicenceOnlineAsync(Context c, CancellationToken cancellationToken)
    {
        using var online = new LicenceOnline(Context.ControlPlane, c.Secrets, c.Clock, Context.Migrations,
            Erp.Kernel.Infrastructure.Notifications.Push.Relay.PushRelayClientOptions.From(Env("Push__Relay__BaseAddress"), Env("Push__Relay__KeyRef")),
            revocationList: Uri.TryCreate(Env("Licence__RevocationUrl"), UriKind.Absolute, out var list) && list.Scheme == Uri.UriSchemeHttps ? list : null);
        var outcomes = await online.RunAsync(c.OptionalOption("tenant"), force: true, cancellationToken).ConfigureAwait(false);
        if (outcomes.Count == 0)
        {
            await c.Output.WriteLineAsync("nothing to do: online activation and usage reporting are for on-premises installations (Deployment__Mode=on_prem)").ConfigureAwait(false);
        }

        foreach (var o in outcomes)
        {
            await c.Output.WriteLineAsync(o.Error is null
                ? $"{o.Code}: activation {o.Activation ?? "-"}{(o.AppliedVersion is { } v ? $" (v{v} applied)" : string.Empty)}, usage report {o.Usage ?? "-"}"
                : $"{o.Code}: FAILED: {o.Error}").ConfigureAwait(false);
        }

        string[] good = ["off", "up_to_date", "applied", "reported"];
        return outcomes.Any(o => o.Error is not null || o.Activation is { } a && !good.Contains(a) || o.Usage is { } u && !good.Contains(u)) ? 3 : 0;
    }

    private static async Task<int> UsageStatementAsync(Context c, CancellationToken cancellationToken)
    {
        await using var cp = new NpgsqlConnection(Context.ControlPlane.ConnectionString);
        await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
        // The customer's time zone decides where its months end (S1.09b review finding 7).
        var tenant = await Erp.Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, c.Option("tenant"), cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Customer {c.Option("tenant")} is not registered.");
        string timeZone;
        await using (var owner = await TenantProvisioner.OpenTenantAsync(c.Secrets, tenant, TenantLogins.Owner, cancellationToken).ConfigureAwait(false))
        {
            timeZone = await Erp.Kernel.Infrastructure.Entitlements.CustomerLicence.TimeZoneAsync(owner, null, UtcToday(c.Clock), cancellationToken).ConfigureAwait(false);
        }

        var statement = await UsageMeters.StatementAsync(cp, c.Option("tenant"), c.Option("month"), timeZone, cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"usage statement {c.Option("tenant")} {statement.Period}").ConfigureAwait(false);
        await c.Output.WriteLineAsync("meter\tvalue\tlimit\tpercent").ConfigureAwait(false);
        foreach (var l in statement.Lines)
        {
            await c.Output.WriteLineAsync(string.Join('\t', l.Meter, l.Value.ToString(CultureInfo.InvariantCulture),
                l.Limit?.ToString(CultureInfo.InvariantCulture) ?? "none", l.Percent?.ToString(CultureInfo.InvariantCulture) ?? "-")).ConfigureAwait(false);
        }

        await c.Output.WriteLineAsync($"highest percent: {statement.HighestPercent?.ToString(CultureInfo.InvariantCulture) ?? "-"}").ConfigureAwait(false);
        return 0;
    }

    private static DateOnly UtcToday(IClock clock) => DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);

    private static EntitlementApplier Applier(Context c) => new(Context.ControlPlane, c.Secrets, c.Clock, Context.Migrations);

    private static DateOnly? Date(string? value) =>
        value is null ? null : DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static async Task<int> ProvisionAsync(Context c, CancellationToken cancellationToken)
    {
        var actor = await c.AuthorizedAsync(PlatformPermissions.TenantsProvision, "tenant provision", cancellationToken).ConfigureAwait(false);
        var request = new ProvisioningRequest(
            c.Option("code"), c.Option("name"), c.Option("host").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            c.Option("region"), c.Option("country"), c.Option("currency"), c.Option("size-profile"), c.Option("cluster"), c.Option("legal-name"),
            c.Option("admin-email"), c.Option("admin-name"), await File.ReadAllTextAsync(c.Option("entitlement"), cancellationToken).ConfigureAwait(false),
            Packs: c.OptionalOption("packs")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        var result = await new TenantProvisioner(Context.ControlPlane, c.Secrets, c.Clock, Context.Migrations) { PackHandlers = PackHandlers }
            .ProvisionAsync(actor, request, new ConsoleProgress(c.Output), cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync(result.AlreadyProvisioned
            ? $"{result.Code}: already provisioned (database {result.DatabaseName}); nothing changed"
            : $"{result.Code}: provisioned (database {result.DatabaseName})").ConfigureAwait(false);
        if (!result.AlreadyProvisioned)
        {
            await PrintActivationLinkAsync(c, result.Code, cancellationToken).ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> ActivationLinkAsync(Context c, CancellationToken cancellationToken)
    {
        await c.AuthorizedAsync(PlatformPermissions.TenantsProvision, "tenant admin-activation-link", cancellationToken).ConfigureAwait(false);
        return await PrintActivationLinkAsync(c, c.Option("code"), cancellationToken).ConfigureAwait(false) ? 0 : 4;
    }

    /// <summary>
    /// Platform Super Admin recovery and override of a customer's tenant administration (CR-024). The actor must be a
    /// platform user with role platform_admin; every run is recorded in cp.platform_audit and the customer's iam events.
    /// </summary>
    private static async Task<int> RecoveryAsync(Context c, string command, Func<PlatformAdminRecovery, PlatformActor, Task<PlatformAdminRecovery.Outcome>> action)
    {
        var actor = await c.AuthorizedAsync(PlatformPermissions.TenantAdminRecovery, command, CancellationToken.None).ConfigureAwait(false);
        var outcome = await action(new PlatformAdminRecovery(Context.ControlPlane, c.Secrets, c.Clock, Context.Migrations), actor).ConfigureAwait(false);
        foreach (var message in outcome.Messages)
        {
            await c.Output.WriteLineAsync(c.Option("code") + ": " + message).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>Prints the first administrator's activation link (slice S1.05 ruling Q6). The link is a secret: hand it over privately.</summary>
    private static async Task<bool> PrintActivationLinkAsync(Context c, string code, CancellationToken cancellationToken)
    {
        var link = await new FirstAdminActivation(Context.ControlPlane, c.Secrets, c.Clock, Context.Migrations).IssueAsync(code, cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync(link is null
            ? $"{code}: no invited tenant administrator is waiting for activation"
            : $"{code}: activation link for the first administrator (valid until {link.ExpiresAt:yyyy-MM-dd HH:mm} UTC, works once):\n{link.Url}").ConfigureAwait(false);
        return link is not null;
    }

    private static async Task<int> RotateTokenKeyAsync(Context c, CancellationToken cancellationToken)
    {
        await c.ActorAsync(cancellationToken).ConfigureAwait(false);
        var id = NewTokenKeyId(c.Clock);
        await TokenSigningKeys.RotateAsync(c.Secrets, id, cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"token signing key {id}: current (restart the API hosts to use it)").ConfigureAwait(false);
        return 0;
    }

    private static string NewTokenKeyId(IClock clock) => "tk-" + clock.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

    /// <summary>Slice S1.07 ruling P5: copy daily anchors to cp.audit_anchors; a changed anchor is a critical finding.</summary>
    private static async Task<int> AnchorsPublishAsync(Context c, CancellationToken cancellationToken)
    {
        var actor = await c.ActorAsync(cancellationToken).ConfigureAwait(false);
        var results = await new AnchorPublisher(Context.ControlPlane, c.Secrets, c.Clock, Context.Migrations).PublishAsync(actor, c.OptionalOption("tenant"), cancellationToken).ConfigureAwait(false);
        if (results.Count == 0)
        {
            await c.Output.WriteLineAsync("no customer with a database: nothing copied").ConfigureAwait(false);
        }

        foreach (var r in results)
        {
            await c.Output.WriteLineAsync(r.Error is not null ? $"{r.TenantCode}: NOT DONE: {r.Error}"
                : r.Mismatches.Count == 0
                ? $"{r.TenantCode}: {r.Copied} anchor(s) copied, {r.AlreadyCopied} already copied and unchanged"
                : $"{r.TenantCode}: CRITICAL: anchor(s) changed since they were copied: {string.Join(", ", r.Mismatches)}").ConfigureAwait(false);
        }

        return results.Any(r => r.Mismatches.Count > 0) ? 3 : results.Any(r => r.Error is not null) ? 4 : 0;
    }

    /// <summary>Slice S1.07 build item 2: the chain check as an operator command.</summary>
    private static async Task<int> AuditVerifyAsync(Context c, CancellationToken cancellationToken)
    {
        await c.AuthorizedAsync(PlatformPermissions.TenantsRead, "audit verify", cancellationToken).ConfigureAwait(false); // it marks the checked days in the customer's database
        var code = c.Option("tenant");
        var from = DateOnly.ParseExact(c.Option("from"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = DateOnly.ParseExact(c.Option("to"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var host = await Erp.Kernel.Infrastructure.ControlPlane.Tenancy.TenantHosts.PrimaryAsync(Context.ControlPlane, code, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Customer {code} is not registered.");
        var tenant = await new Erp.Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory(Context.ControlPlane).FindByHostAsync(host, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Customer {code} has no database yet.");
        var copies = await AuditAnchorCopies.ReadAsync(Context.ControlPlane, code, from, to, cancellationToken).ConfigureAwait(false);
        await using var db = await new TenantProvisioner(Context.ControlPlane, c.Secrets, c.Clock, Context.Migrations).OpenTenantAsync(tenant, TenantLogins.ReadWrite, cancellationToken).ConfigureAwait(false);
        var result = await ChainVerifier.VerifyAsync(db, copies, from, to, markVerified: true, c.Clock, cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"{code}: {result.RowsChecked} row(s) on {result.DaysChecked} day(s) checked; control-plane copies compared: {(result.ControlPlaneCompared ? "yes" : "no")}").ConfigureAwait(false);
        await c.Output.WriteLineAsync(result.Intact ? $"{code}: intact" : $"{code}: BROKEN at row {result.BrokenRowId?.ToString() ?? "-"} ({result.BrokenAt:O}): {result.Problem}").ConfigureAwait(false);
        foreach (var finding in result.Findings)
        {
            await c.Output.WriteLineAsync("  " + finding).ConfigureAwait(false);
        }

        return result.Intact ? 0 : 3;
    }

    /// <summary>
    /// Slice S1.74a (FR-KRN-AUD-05, review S1.74a1 H1): removes verified archived months from a customer's live audit log on the owner's login. Exit 3 when a month due
    /// could not be removed (not verified, too young or refused); the reason is printed.
    /// </summary>
    private static async Task<int> AuditArchiveDropAsync(Context c, CancellationToken cancellationToken)
    {
        var actor = await c.AuthorizedAsync(PlatformPermissions.TenantsLifecycle, "audit archive-drop", cancellationToken).ConfigureAwait(false);
        var (store, _, s3) = DocumentRegistration.HostSettings(name => Env(name.Replace(":", "__", StringComparison.Ordinal)));
        if (store.Store == "local" && store.Root is null)
        {
            throw new ArgumentException("Files__Store and Files__Root (or the S3 settings) name the customer's file store: the archive files are read from it.");
        }

        var code = c.Option("tenant");
        var run = await Erp.Kernel.Infrastructure.ControlPlane.Audit.AuditArchiveOperator.DropAsync(Context.ControlPlane, c.Secrets, c.Clock,
            DocumentRegistration.CreateStore(store, s3, c.Secrets), actor, code, cancellationToken).ConfigureAwait(false);
        foreach (var message in run.Messages)
        {
            await c.Output.WriteLineAsync($"{code}: {message}").ConfigureAwait(false);
        }

        await c.Output.WriteLineAsync($"{code}: {run.Dropped} month(s) removed from the live log").ConfigureAwait(false);
        return run.Messages.Any(m => m.Contains("not ", StringComparison.Ordinal)) ? 3 : 0;
    }

    /// <summary>Slice S1.11b2 (ruling Q10, plan point P2): a customer's mail connector; only a registered platform operator may change it.</summary>
    private static async Task<int> MailAsync(Context c, string command, Func<MailSetup, string, Task> action)
    {
        var actor = await c.AuthorizedAsync(PlatformPermissions.TenantsMail, command, CancellationToken.None).ConfigureAwait(false);
        await action(new MailSetup(Context.ControlPlane, c.Secrets, c.Clock, Context.Migrations), actor.Email).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"{c.Option("tenant")}: mail connector saved").ConfigureAwait(false);
        return 0;
    }

    /// <summary>CR-229 (R-3216): the one writer of the operator relay's password. Host-only like <c>cluster add</c>: whoever can run it holds the secret store's key already.</summary>
    private static async Task<int> RelayPasswordAsync(Context c, CancellationToken cancellationToken)
    {
        await c.ActorAsync(cancellationToken).ConfigureAwait(false);
        await c.Secrets.PutAsync(MailSetup.RelayPasswordReference, Required(Env("ERP_MAIL_PASSWORD"), "ERP_MAIL_PASSWORD"), cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"the relay's password is stored as {MailSetup.RelayPasswordReference}").ConfigureAwait(false);
        return 0;
    }

    /// <summary>Slice S1.74d (FR-KRN-INT-06, FR-ADM-INT-03, R-2070): a customer's SFTP servers. They are connectors like the mail server, so the same operator right sets them; the credential comes from the environment, never from the command line.</summary>
    private static async Task<int> SftpAsync(Context c, string command, CancellationToken cancellationToken)
    {
        var setup = new Erp.Kernel.Infrastructure.Itg.FileExchange.SftpSetup(Context.ControlPlane, c.Secrets, c.Clock, Context.Migrations);
        var tenant = c.Option("tenant");
        if (command == "connector list")
        {
            await c.ActorAsync(cancellationToken).ConfigureAwait(false);
            foreach (var s in await setup.ListAsync(tenant, cancellationToken).ConfigureAwait(false))
            {
                await c.Output.WriteLineAsync($"{s.Code}\t{(s is { SetByOperator: false, Status: "active" } ? "ignored: changed outside this command, set it again" : s.Status)}\t{s.Username}@{s.Host}:{s.Port}\tSHA256:{s.Fingerprint}\t{s.Auth} {(s.HasCredential ? "stored" : "missing")}").ConfigureAwait(false);
            }

            return 0;
        }

        var actor = await c.AuthorizedAsync(PlatformPermissions.TenantsMail, command, cancellationToken).ConfigureAwait(false);
        if (command == "connector sftp-clear")
        {
            var cleared = await setup.ClearAsync(tenant, c.Option("connector"), actor.Email, cancellationToken).ConfigureAwait(false);
            await c.Output.WriteLineAsync(cleared ? $"{tenant}: SFTP server {c.Option("connector")} switched off" : $"{tenant}: no SFTP server {c.Option("connector")}").ConfigureAwait(false);
            return cleared ? 0 : 3;
        }

        var auth = c.OptionalOption("auth") ?? "password";
        var credential = auth == "key" ? Env("ERP_SFTP_KEY_FILE") is { } file ? await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false) : null : Env("ERP_SFTP_PASSWORD");
        await setup.SetAsync(tenant, c.Option("connector"), c.Option("name"), c.Option("host"), Int(c.OptionalOption("port") ?? "22"), c.Option("username"), c.Option("fingerprint"), auth, credential ?? string.Empty, actor.Email,
            cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"{tenant}: SFTP server {c.Option("connector")} saved").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> MailShowAsync(Context c, CancellationToken cancellationToken)
    {
        await c.ActorAsync(cancellationToken).ConfigureAwait(false);
        var view = await new MailSetup(Context.ControlPlane, c.Secrets, c.Clock, Context.Migrations).ShowAsync(c.Option("tenant"), cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync(view is null
            ? $"{c.Option("tenant")}: no mail connector (the operator relay and its sender address are used)"
            : $"{c.Option("tenant")}: {view.Provider} {view.Status} from {view.FromAddress ?? "-"}{(view.Host is null ? string.Empty : $" via {view.Host}:{view.Port} ({view.Security}, user {view.Username ?? "-"}, password {(view.HasPassword ? "stored" : "none")})")}").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ListAsync(Context c, CancellationToken cancellationToken)
    {
        var rows = await new TenantLifecycle(Context.ControlPlane, c.Clock).ListAsync(cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync("code\tstatus\tdatabase\tregion\tcluster\tedition\tentitlement\tmodules\tschema\tlegal_hold\tlast_backup\tlast_restore_test\tname").ConfigureAwait(false);
        foreach (var r in rows)
        {
            await c.Output.WriteLineAsync(string.Join('\t', r.Code, r.Status, r.DatabaseStatus, r.RegionCode, r.Cluster, r.Edition ?? "-", r.EntitlementStatus ?? "-",
                string.Join(',', r.Modules), r.SchemaVersion ?? "-", r.LegalHold ? "yes" : "no",
                r.LastBackupAt?.ToString("u", CultureInfo.InvariantCulture) ?? "-", r.LastRestoreTestAt?.ToString("u", CultureInfo.InvariantCulture) ?? "-", r.Name)).ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> LifecycleAsync(Context c, bool suspend, CancellationToken cancellationToken)
    {
        var actor = await c.AuthorizedAsync(PlatformPermissions.TenantsLifecycle, suspend ? "tenant suspend" : "tenant resume", cancellationToken).ConfigureAwait(false);
        var lifecycle = new TenantLifecycle(Context.ControlPlane, c.Clock);
        if (suspend)
        {
            await lifecycle.SuspendAsync(actor, c.Option("code"), c.Option("reason"), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await lifecycle.ResumeAsync(actor, c.Option("code"), c.Option("reason"), cancellationToken).ConfigureAwait(false);
        }

        await c.Output.WriteLineAsync($"{c.Option("code")}: {(suspend ? "suspended" : "resumed")} (API hosts apply it within their host cache time)").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> BackupAsync(Context c, CancellationToken cancellationToken)
    {
        var actor = await c.AuthorizedAsync(PlatformPermissions.Backups, "tenant backup", cancellationToken).ConfigureAwait(false);
        var bytes = await new TenantBackup(Context.ControlPlane, c.Secrets, c.Clock, Env("ERP_PG_BIN"))
            .BackupAsync(actor, c.Option("code"), c.Option("out"), BackupCipher.KeyFromSetting(Env("ERP_BACKUP_KEY")), cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"{c.Option("code")}: backup written to {c.Option("out")} ({bytes} bytes before encryption)").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RestoreAsync(Context c, CancellationToken cancellationToken)
    {
        var actor = await c.AuthorizedAsync(PlatformPermissions.Backups, "tenant restore", cancellationToken).ConfigureAwait(false);
        var result = await new TenantBackup(Context.ControlPlane, c.Secrets, c.Clock, Env("ERP_PG_BIN"))
            .RestoreAsync(actor, c.Option("code"), c.Option("file"), c.Option("target-database"), BackupCipher.KeyFromSetting(Env("ERP_BACKUP_KEY")), cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync(result.Verified
            ? $"{c.Option("code")}: restored into {result.TargetDatabase}; {result.TablesCompared} tables match the source"
            : $"{c.Option("code")}: restored into {result.TargetDatabase} but {result.Differences.Count} tables differ: {string.Join(", ", result.Differences)}").ConfigureAwait(false);
        return result.Verified ? 0 : 4;
    }

    /// <summary>
    /// Slice S1.17a (Build item 2): the activation link of a platform admin, only while no platform admin can sign in. The link
    /// is a secret: hand it over privately. It opens the console's activation page on the console host given.
    /// </summary>
    private static async Task<int> PlatformAdminLinkAsync(Context c, CancellationToken cancellationToken)
    {
        var host = Erp.Kernel.Application.ControlPlane.Tenancy.HostNames.Normalize(c.Option("host")) ?? throw new ArgumentException("--host is the console's host name (one of Platform:HostNames).");
        var recover = c.OptionalOption("recover") switch
        {
            null => null,
            "yes" => c.OptionalOption("reason") ?? throw new ArgumentException("--reason is required with --recover yes."),
            _ => throw new ArgumentException("--recover takes the value yes."),
        };
        var link = await new PlatformCommandAuthority(Context.ControlPlane, c.Secrets, c.Clock).IssueAdminLinkAsync(c.Option("email"), recover, cancellationToken).ConfigureAwait(false);
        await c.Output.WriteLineAsync($"platform admin {c.Option("email")}: activation link (valid until {link.ExpiresAt:yyyy-MM-dd HH:mm} UTC, works once):\nhttps://{host}/activate?token={Uri.EscapeDataString(link.Token)}").ConfigureAwait(false);
        return 0;
    }

    private sealed class ConsoleProgress(TextWriter output) : IProvisioningProgress
    {
        public async ValueTask StepCompletedAsync(string stepName, CancellationToken cancellationToken) =>
            await output.WriteLineAsync($"  step {stepName}: done").ConfigureAwait(false);

        public async ValueTask WaitingForOtherRunAsync(string code, CancellationToken cancellationToken) =>
            await output.WriteLineAsync($"  another provisioning run of {code} is in progress; waiting for it to end (Ctrl+C stops waiting)").ConfigureAwait(false);
    }

    private static Dictionary<string, string> Options(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
            {
                throw new ArgumentException($"Expected --name value pairs, found '{args[i]}'.");
            }

            options[args[i][2..]] = args[i + 1];
        }

        return options;
    }

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    private static string Required(string? value, string name) => value ?? throw new InvalidOperationException($"{name} must be set.");

    private static int Int(string value) => int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
}
