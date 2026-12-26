using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Erp.IntegrationTests.FileExchange;

/// <summary>
/// A real OpenSSH server for one test: its own process, port, host key and user key, serving SFTP only, in a folder of its own. It runs as the user of the test run, who signs in with the key (a server without
/// root rights cannot check passwords). CI's Ubuntu image and any Linux with the package openssh-server have it.
/// </summary>
public sealed class SftpHost : IAsyncDisposable
{
    private readonly string _root;
    private Process? _server;

    private SftpHost(string root, int port) => (_root, Port) = (root, port);

    public int Port { get; }

    public static string Host => "127.0.0.1";

    public static string User => Environment.UserName;

    /// <summary>The folder a sign-in starts in.</summary>
    public string Home => Path.Combine(_root, "home");

    public string PrivateKey { get; private set; } = string.Empty;

    public string Fingerprint { get; private set; } = string.Empty;

    public static async Task<SftpHost> StartAsync(CancellationToken ct)
    {
        var root = Directory.CreateTempSubdirectory("erp-sftp-").FullName;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            var host = new SftpHost(root, ((IPEndPoint)probe.LocalEndpoint).Port);
            probe.Stop();
            Directory.CreateDirectory(host.Home);
            await RunAsync("ssh-keygen", ct, "-q", "-t", "ed25519", "-N", "", "-f", Path.Combine(root, "host"));
            await RunAsync("ssh-keygen", ct, "-q", "-t", "ed25519", "-N", "", "-f", Path.Combine(root, "user"));
            File.Copy(Path.Combine(root, "user.pub"), Path.Combine(root, "authorized"));
            host.PrivateKey = await File.ReadAllTextAsync(Path.Combine(root, "user"), ct);
            host.Fingerprint = (await RunAsync("ssh-keygen", ct, "-l", "-f", Path.Combine(root, "host.pub"))).Split(' ')[1];
            await host.UpAsync(ct);
            return host;
        }
    }

    /// <summary>Starts the server again with another host key, as an impostor at the same address would.</summary>
    public async Task ChangeHostKeyAsync(CancellationToken ct)
    {
        await DownAsync();
        File.Delete(Path.Combine(_root, "host"));
        File.Delete(Path.Combine(_root, "host.pub"));
        await RunAsync("ssh-keygen", ct, "-q", "-t", "ed25519", "-N", "", "-f", Path.Combine(_root, "host"));
        await UpAsync(ct);
    }

    public async Task UpAsync(CancellationToken ct)
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "config"), string.Create(CultureInfo.InvariantCulture, $"""
            Port {Port}
            ListenAddress {Host}
            HostKey {_root}/host
            PidFile none
            AuthorizedKeysFile {_root}/authorized
            StrictModes no
            UsePAM no
            PasswordAuthentication no
            KbdInteractiveAuthentication no
            PermitRootLogin prohibit-password
            Subsystem sftp internal-sftp -d {Home}
            ForceCommand internal-sftp -d {Home}

            """), ct);
        if (Environment.UserName == "root")
        {
            Directory.CreateDirectory("/run/sshd"); // the separation folder OpenSSH asks for when root starts it; the system service makes the same one
        }

        _server = Process.Start(new ProcessStartInfo("/usr/sbin/sshd", ["-D", "-e", "-f", Path.Combine(_root, "config")]) { RedirectStandardError = true })
            ?? throw new InvalidOperationException("sshd did not start: install openssh-server.");
        _ = _server.StandardError.ReadToEndAsync(CancellationToken.None);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Assert.False(_server.HasExited, "sshd ended at its start");
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(Host, Port, ct);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(50, ct);
            }
        }
    }

    public async Task DownAsync()
    {
        if (_server is { HasExited: false } running)
        {
            running.Kill(entireProcessTree: true);
            await running.WaitForExitAsync(CancellationToken.None);
        }

        _server?.Dispose();
        _server = null;
    }

    public async ValueTask DisposeAsync()
    {
        await DownAsync();
        Directory.Delete(_root, recursive: true);
    }

    private static async Task<string> RunAsync(string file, CancellationToken ct, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true })!;
        var output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        Assert.Equal(0, process.ExitCode);
        return output;
    }
}
