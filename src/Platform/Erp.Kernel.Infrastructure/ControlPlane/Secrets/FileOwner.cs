using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Erp.Kernel.Infrastructure.ControlPlane.Secrets;

/// <summary>
/// The owner and group of a file on Linux (R-3778). A file that takes another one's place keeps them: an operator command runs as root, and the hosts, which run as a service user, read the
/// secret store after it. Work is done on the open file, never on a name, because the folder belongs to that service user.
/// </summary>
internal static class FileOwner
{
    private const int CurrentFolder = -100, DoNotFollow = 0x100;
    private const uint OwnerAndGroup = 0x18;

    /// <summary>Owner and group of <paramref name="path"/> (a link is not followed); null where the system does not say.</summary>
    public static (uint User, uint Group)? Of(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        var answer = new byte[256]; // struct statx has the same layout on every processor: stx_uid at 20, stx_gid at 24
        return Statx(CurrentFolder, Encoding.UTF8.GetBytes(path + "\0"), DoNotFollow, OwnerAndGroup, answer) == 0
            ? (MemoryMarshal.Read<uint>(answer.AsSpan(20)), MemoryMarshal.Read<uint>(answer.AsSpan(24)))
            : null;
    }

    /// <summary>
    /// Gives an open file, made by this process, that owner and group. Only root can give a file away: for root a failure stops the change, for a service user the file simply stays its own.
    /// </summary>
    public static void Give(SafeFileHandle file, (uint User, uint Group)? owner)
    {
        if (owner is not { } o || !Environment.IsPrivilegedProcess)
        {
            return;
        }

        if (Fchown(file, o.User, o.Group) != 0)
        {
            throw new IOException($"The owner of the secret store's file could not be kept (error {Marshal.GetLastPInvokeError()}); nothing was changed.");
        }
    }

#pragma warning disable SYSLIB1054 // the source generator needs unsafe code in the project; these two calls take only numbers, bytes and a handle
    [DllImport("libc", EntryPoint = "statx", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Statx(int folder, byte[] path, int flags, uint mask, [Out] byte[] answer);

    [DllImport("libc", EntryPoint = "fchown", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Fchown(SafeFileHandle file, uint user, uint group);
#pragma warning restore SYSLIB1054
}
