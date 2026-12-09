using System.Runtime.InteropServices;

namespace TestProject.FileBrowser;

/// <summary>
/// Renames that never replace anything by accident, each one atomic.
/// <see cref="System.IO.File.Move(string, string)"/> and <see cref="System.IO.Directory.Move"/> check first and
/// rename after, and on macOS and Linux rename() silently replaces a file or an empty folder that appeared in
/// between, so two requests racing for one name could destroy data. macOS has renamex_np(RENAME_EXCL / RENAME_SWAP)
/// and Linux renameat2(RENAME_NOREPLACE / RENAME_EXCHANGE) for exactly this. Windows never replaces on a plain move,
/// so the .NET calls are already safe there.
/// </summary>
internal static class NoReplaceMove {
    private const uint MacExcl = 0x4;        // RENAME_EXCL, <stdio.h>
    private const uint MacSwap = 0x2;        // RENAME_SWAP
    private const uint LinuxNoReplace = 0x1; // RENAME_NOREPLACE, <linux/fs.h>
    private const uint LinuxExchange = 0x2;  // RENAME_EXCHANGE
    private const int AtFdCwd = -100;
    private const int EExist = 17;           // the same value on macOS and Linux
    private const int EInval = 22;           // also the same on both
    private const int ENoEnt = 2;
    private const int EPerm = 1;             // also the same on both
    private const int EAcces = 13;
    private const int EXDev = 18;            // different devices (a mount point inside home)
    private static readonly int ENotEmpty = OperatingSystem.IsMacOS() ? 66 : 39;
    private static readonly int ENoSys = OperatingSystem.IsMacOS() ? 78 : 38;
    private static readonly int ENotSup = OperatingSystem.IsMacOS() ? 45 : 95;

    private static volatile bool _unsupported; // set only when the C library lacks the call

    [DllImport("libc", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int RenameXNp([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(int fromDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string from, int toDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);

    /// <summary>Moves folder <paramref name="source"/> to <paramref name="target"/>; throws <see cref="IOException"/> if the target exists.</summary>
    public static void Directory(string source, string target) => Move(source, target, isDirectory: true);

    /// <summary>Moves file <paramref name="source"/> to <paramref name="target"/>; throws <see cref="IOException"/> if the target exists.</summary>
    public static void File(string source, string target) => Move(source, target, isDirectory: false);

    private static void Move(string source, string target, bool isDirectory) {
        var errno = Call(source, target, OperatingSystem.IsMacOS() ? MacExcl : LinuxNoReplace);
        if (errno == 0) {
            return;
        }
        if (errno == EExist || errno == ENotEmpty) {
            throw new IOException($"Cannot move '{Path.GetFileName(source)}': '{Path.GetFileName(target)}' already exists.");
        }
        if (errno == EAcces || errno == EPerm) {
            throw new UnauthorizedAccessException($"Access to the path '{source}' is denied.");
        }
        // Not available here (old C library, or a file system such as NFS that answers EINVAL/ENOTSUP), or any other
        // error: the plain .NET move decides, per call, and throws its usual exception (it also refuses a folder
        // moved into itself, the other EINVAL). Nothing is remembered, so one odd request cannot weaken later ones.
        Plain(source, target, isDirectory);
    }

    /// <summary>
    /// The plain .NET move. A link to a folder must go through Directory.Move (File.Move reports it as missing);
    /// either one renames the link itself, never what it points to.
    /// </summary>
    public static void Plain(string source, string target, bool isDirectory = false) {
        if (isDirectory || System.IO.Directory.Exists(source)) System.IO.Directory.Move(source, target);
        else System.IO.File.Move(source, target);
    }

    /// <summary>
    /// Exchanges two existing entries in one step, so neither name is ever free. Returns false where the system
    /// cannot do that (Windows, or a file system without the call); throws <see cref="IOException"/> when either
    /// entry is missing or the exchange fails otherwise.
    /// </summary>
    public static bool TrySwap(string first, string second) {
        var errno = Call(first, second, OperatingSystem.IsMacOS() ? MacSwap : LinuxExchange);
        if (errno == 0) {
            return true;
        }
        if (errno == -1 || errno == ENoSys || errno == ENotSup || errno == EXDev || (errno == EInval && Path.Exists(first) && Path.Exists(second))) {
            return false; // the caller takes the set-aside route instead
        }
        if (errno == ENoEnt) {
            throw new DirectoryNotFoundException($"'{Path.GetFileName(first)}' or '{Path.GetFileName(second)}' no longer exists.");
        }
        throw new IOException($"Could not exchange '{Path.GetFileName(first)}' and '{Path.GetFileName(second)}' (error {errno}).");
    }

    /// <summary>0 on success, the errno on failure, or -1 when the call does not exist here.</summary>
    private static int Call(string from, string to, uint flags) {
        if (OperatingSystem.IsWindows() || _unsupported) {
            return -1;
        }
        try {
            var result = OperatingSystem.IsMacOS()
                ? RenameXNp(from, to, flags)
                : RenameAt2(AtFdCwd, from, AtFdCwd, to, flags);
            return result == 0 ? 0 : Marshal.GetLastPInvokeError();
        } catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) {
            _unsupported = true;
            return -1;
        }
    }
}
