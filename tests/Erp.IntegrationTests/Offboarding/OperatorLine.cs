using System.Security.Cryptography;
using Erp.Host.Migrator;
using Erp.IntegrationTests.PlatformConsole;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Offboarding;

/// <summary>The operator's command line, as a person of the vendor types it on the server.</summary>
internal static class OperatorLine
{
    /// <summary>Runs one command with the settings of an installation and, when <paramref name="person"/> is given, in their name with an authenticator code.</summary>
    public static async Task<(int Exit, string Output, string Errors)> RunAsync(TenancyFixture fx, PlatformPerson? person, Dictionary<string, string?> more, CancellationToken ct, params string[] args)
    {
        var names = new Dictionary<string, string?>
        {
            ["ERP_CONTROL_PLANE"] = fx.Options.ConnectionString, ["ERP_SECRETS_FILE"] = fx.SecretsFile, ["ERP_SECRETS_KEY"] = fx.SecretsKeyBase64, ["ERP_OPERATOR_SECRETS_FILE"] = fx.SecretsFile, ["ERP_OPERATOR_SECRETS_KEY"] = fx.SecretsKeyBase64, ["ERP_MIGRATIONS_ROOT"] = Infrastructure.MigratedDatabases.Root,
            ["ERP_BACKUP_KEY"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        };
        foreach (var (name, value) in more)
        {
            names[name] = value;
        }

        var saved = names.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (name, value) in names)
            {
                Environment.SetEnvironmentVariable(name, value);
            }

            if (person is not null)
            {
                // Every command takes an authenticator code of its own: a code is good once.
                await using var cp = await fx.OpenControlPlaneAsync(ct);
                await TenancyFixture.ExecAsync(cp, "update cp.platform_mfa_devices set last_used_at = null where platform_user_id = $1", ct, person.Id);
            }

            string[] named = person is null ? [] : ["--as", person.Email, "--otp", Kernel.Domain.Identity.Totp.Code(person.Secret, Kernel.Domain.Identity.Totp.StepAt(DateTimeOffset.UtcNow))];
            using var output = new StringWriter();
            using var errors = new StringWriter();
            var exit = await OperatorCommands.RunAsync([.. args, .. named], output, errors, ct);
            return (exit, output.ToString(), errors.ToString());
        }
        finally
        {
            foreach (var (k, v) in saved)
            {
                Environment.SetEnvironmentVariable(k, v);
            }
        }
    }
}
