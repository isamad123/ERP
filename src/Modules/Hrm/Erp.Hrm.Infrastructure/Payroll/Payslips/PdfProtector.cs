using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Erp.Hrm.Infrastructure.Payroll.Payslips;

/// <summary>Where the PDF encryption tool is and how long it may take (host settings <c>Pdf:QpdfPath</c>, <c>Pdf:QpdfTimeoutSeconds</c>; runbook <c>docs/runbooks/payslips.md</c>).</summary>
public sealed record PdfProtectorOptions(string? QpdfPath, int TimeoutSeconds = 30)
{
    private static readonly string[] Candidates = ["/usr/bin/qpdf", "/usr/local/bin/qpdf", "/opt/homebrew/bin/qpdf"];

    /// <summary>The configured program, else the first well-known place that has one; null when there is none.</summary>
    public string? Resolve() => !string.IsNullOrWhiteSpace(QpdfPath) ? QpdfPath : Candidates.FirstOrDefault(File.Exists);

    public static PdfProtectorOptions From(Func<string, string?> setting)
    {
        ArgumentNullException.ThrowIfNull(setting);
        return new PdfProtectorOptions(setting("Pdf:QpdfPath"), int.TryParse(setting("Pdf:QpdfTimeoutSeconds"), out var t) && t is > 0 and <= 300 ? t : 30);
    }
}

/// <summary>Makes the password-protected copy of a PDF (slice S1.40 Q2, Q3; FR-HRM-PAY-28).</summary>
public interface IPdfProtector
{
    /// <summary>Whether the tool is installed on this host.</summary>
    bool IsAvailable { get; }

    /// <summary>The PDF encrypted with AES-256 so that a reader needs <paramref name="password"/> to open it; printing stays allowed, changing does not. Throws <see cref="PdfProtectionException"/> when the tool is missing or fails.</summary>
    Task<byte[]> ProtectAsync(byte[] pdf, string password, CancellationToken cancellationToken);
}

/// <summary>The tool is missing or failed; the message is a localization key and never carries the password, the arguments or the document.</summary>
public sealed class PdfProtectionException(string errorKey) : Exception(errorKey)
{
    public string ErrorKey { get; } = errorKey;
}

/// <summary>
/// QPDF (Apache-2.0, a server tool installed like pg_dump and Chromium, not part of the product code; D-09, <c>docs/registers/dependencies.md</c>) run as a process. The password goes into a
/// one-use arguments file in a private temporary folder (never on the command line, where a process list would show it), the folder is removed afterwards, and neither the password nor the
/// tool's output is ever written to a log: a failure is logged with the exit code only. The owner password is random and thrown away: nobody can lift the restrictions of a copy.
/// </summary>
internal sealed partial class QpdfProtector(PdfProtectorOptions options, ILogger<QpdfProtector> logger) : IPdfProtector
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "The PDF encryption tool did not finish in {Seconds} seconds.")]
    private partial void LogTimeout(int seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The PDF encryption tool failed with exit code {Code}: {Reason}")]
    private partial void LogFailed(int code, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The temporary folder of a protected payslip could not be removed.")]
    private partial void LogCleanup();

    /// <summary>The tool's first error line, cut short and with the password taken out, so a failure can be understood without the password ever reaching a log.</summary>
    private static string Reason(string text, string password)
    {
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        line = line.Replace(password, "***", StringComparison.Ordinal);
        return line.Length <= 200 ? line : line[..200];
    }

    public bool IsAvailable => options.Resolve() is { } path && File.Exists(path);

    public async Task<byte[]> ProtectAsync(byte[] pdf, string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentException.ThrowIfNullOrEmpty(password);
        if (password.Any(char.IsControl))
        {
            throw new PdfProtectionException("errors.hrm.payslip.password_invalid");
        }

        var program = options.Resolve();
        if (program is null || !File.Exists(program))
        {
            throw new PdfProtectionException("errors.hrm.payslip.protector_unavailable");
        }

        var folder = Directory.CreateTempSubdirectory("slip-");
        try
        {
            var input = Path.Combine(folder.FullName, "in.pdf");
            var output = Path.Combine(folder.FullName, "out.pdf");
            await File.WriteAllBytesAsync(input, pdf, cancellationToken).ConfigureAwait(false);
            var owner = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
            var start = new ProcessStartInfo(program) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("@-"); // the arguments (with the password) go in through standard input, never on the command line
            using var process = new Process { StartInfo = start };
            try
            {
                process.Start();
                foreach (var line in new[] { input, output, "--encrypt", "--user-password=" + password, "--owner-password=" + owner, "--bits=256", "--print=full", "--modify=none", "--" })
                {
                    await process.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
                }

                process.StandardInput.Close();
            }
            catch (Win32Exception)
            {
                throw new PdfProtectionException("errors.hrm.payslip.protector_unavailable");
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var discard = Task.WhenAll(process.StandardOutput.ReadToEndAsync(CancellationToken.None), errors);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                await discard.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
                LogTimeout(options.TimeoutSeconds);
                throw new PdfProtectionException("errors.hrm.payslip.protector_unavailable");
            }

            // Exit code 3 is "finished with warnings": the output exists.
            if (process.ExitCode is not (0 or 3) || !File.Exists(output))
            {
                LogFailed(process.ExitCode, Reason(errors.IsCompletedSuccessfully ? errors.Result : string.Empty, password));
                throw new PdfProtectionException("errors.hrm.payslip.protector_unavailable");
            }

            return await File.ReadAllBytesAsync(output, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                folder.Delete(recursive: true);
            }
            catch (IOException)
            {
                LogCleanup();
            }
        }
    }
}
