using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Palim.Core;

public static class PathSafety
{
    // The ".msys-backup-" names are the on-disk format of existing copies, so the rename keeps them.
    public const string MarkerName = ".msys-backup-owner.json";

    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new SafetyException(L.T("絶対パスを指定してください。"));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static bool Within(string child, string parent)
    {
        var inner = ExpandMappedDrive(Normalize(child));
        var outer = ExpandMappedDrive(Normalize(parent));
        if (ContainsPath(inner, outer)) return true;
        if (!OperatingSystem.IsWindows()) return false;

        // A SUBST root can itself lie below the parent. Resolve the deepest
        // existing directory, keeping any suffix that has yet to be created.
        var physicalChild = PhysicalPath(child);
        var physicalParent = PhysicalPath(parent);
        if (physicalChild == null || physicalParent == null)
            return WithinWithoutFinalNames(inner, outer, DriveTarget);
        return ContainsPath(physicalChild, physicalParent) || WithinByIdentity(child, parent);
    }

    internal static bool WithinWithoutFinalNames(string child, string parent, Func<string, string> driveTarget)
    {
        // Expand SUBST so the ancestor walk also sees directories above the alias.
        child = ExpandSubst(child, driveTarget);
        parent = ExpandSubst(parent, driveTarget);
        return ContainsPath(child, parent) || WithinByIdentity(child, parent);
    }

    private static bool WithinByIdentity(string child, string parent)
    {
        if (!Directory.Exists(parent)) return false;
        var identity = WindowsIdentity(parent);
        for (string? path = Normalize(child); path != null; path = Path.GetDirectoryName(path))
            if (Directory.Exists(path) && WindowsIdentity(path) == identity) return true;
        return false;
    }

    private static bool ContainsPath(string inner, string outer) =>
        inner.Equals(outer, StringComparison.OrdinalIgnoreCase)
        || inner.StartsWith(Path.EndsInDirectorySeparator(outer) ? outer : outer + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static string ExpandSubst(string path, Func<string, string> target)
    {
        for (var depth = 0; path.Length >= 3 && path[1] == ':'; depth++)
        {
            if (depth >= 26) throw new Win32Exception(1142); // ERROR_TOO_MANY_LINKS
            var device = target(path[..2]);
            if (!device.StartsWith(@"\??\", StringComparison.Ordinal)) break;
            path = Normalize(Path.Combine(device[4..], path[3..]));
        }
        return path;
    }

    private static string DriveTarget(string drive)
    {
        var buffer = new char[32768];
        if (QueryDosDeviceW(drive, buffer, buffer.Length) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return new string(buffer, 0, Array.IndexOf(buffer, '\0'));
    }

    private static string? PhysicalPath(string path)
    {
        var full = Normalize(path);
        for (string? dir = full; dir != null; dir = Path.GetDirectoryName(dir))
        {
            if (!Directory.Exists(dir)) continue;
            using var handle = CreateFileW(Extended(dir), 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            var buffer = new char[512];
            var length = GetFinalPathNameByHandleW(handle, buffer, buffer.Length, 0);
            if (length >= buffer.Length)
            {
                buffer = new char[length + 1];
                length = GetFinalPathNameByHandleW(handle, buffer, buffer.Length, 0);
            }
            if (length == 0 || length >= buffer.Length)
            {
                var error = Marshal.GetLastWin32Error();
                // SMB servers may not support normalized names. Compare ancestor IDs below.
                if (ExpandMappedDrive(dir).StartsWith(@"\\", StringComparison.Ordinal)) return full;
                // Invalid function, not supported, invalid parameter, or not implemented.
                if (length == 0 && error is 1 or 50 or 87 or 120) return null;
                throw new Win32Exception(error);
            }
            return Path.TrimEndingDirectorySeparator(Path.Combine(new string(buffer, 0, (int)length),
                full[dir.Length..].TrimStart(Path.DirectorySeparatorChar)));
        }
        return full;
    }

    // Z:\folder and \\server\share\folder can be the same place, so overlap checks compare the latter.
    private static string ExpandMappedDrive(string path)
    {
        if (!OperatingSystem.IsWindows() || path.Length < 2 || path[1] != ':') return path;
        var share = new char[1024];
        var length = share.Length;
        if (WNetGetConnectionW(path[..2], share, ref length) != 0) return path;
        return new string(share, 0, Array.IndexOf(share, '\0')) + path[2..];
    }

    internal static void ValidateRelative(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)
            || relative.Split(['/', '\\']).Any(p => p is "" or "." or "..")
            || relative.Contains(':') || relative.Split(['/', '\\']).Any(p => p.EndsWith(' ') || p.EndsWith('.')))
            throw new SafetyException(L.F($"不正な相対パスです: {relative}"));
        if (relative.Split(['/', '\\'])[0].StartsWith(".msys-backup-", StringComparison.OrdinalIgnoreCase))
            throw new SafetyException(L.F($"アプリの予約名です: {relative}"));
    }

    public static string Resolve(string root, string relative)
    {
        ValidateRelative(relative);
        var full = Path.GetFullPath(Path.Combine(Normalize(root), relative));
        if (!Within(full, root)) throw new SafetyException(L.T("パスが対象フォルダー外に出ています。"));
        EnsureNoLinks(full);
        return full;
    }

    public static void Validate(BackupProfile profile) => Validate(profile, false);

    internal static void Validate(BackupProfile profile, bool skipDestination)
    {
        if (!Guid.TryParseExact(profile.Id, "N", out _)) throw new SafetyException(L.T("プロファイル ID が不正です。"));
        if (profile.QuietSeconds < 1 || profile.ScanIntervalSeconds < 1)
            throw new SafetyException(L.T("監視間隔は正の値で指定してください。"));
        ValidateRoots([profile.SourceDirectory, profile.BackupDirectory, profile.StateDirectory, profile.RecoveryDirectory],
            skipDestination ? Normalize(profile.BackupDirectory) : null);
    }

    internal static void ValidateRoots(string[] paths, string? offline)
    {
        var roots = paths.Select(Normalize).ToArray();
        foreach (var root in roots)
        {
            // The root of a drive or of a share is refused, and so are device paths.
            if (root == Path.TrimEndingDirectorySeparator(Path.GetPathRoot(root)!) || root == Path.GetPathRoot(root)
                || root.StartsWith(@"\\?\", StringComparison.Ordinal) || root.StartsWith(@"\\.\", StringComparison.Ordinal))
                throw new SafetyException(L.T("ドライブ全体や共有フォルダーの直下は対象にできません。その中のフォルダーを指定してください。"));
            if (root != offline) EnsureNoLinks(root);
        }
        for (var i = 0; i < roots.Length; i++)
            for (var j = i + 1; j < roots.Length; j++)
                if (Within(roots[i], roots[j]) || Within(roots[j], roots[i]))
                    throw new SafetyException(L.T("作業元・コピー先・管理用・退避用フォルダーは、重ならない別の場所にしてください。"));
    }

    // Cloud placeholders are reparse points too. Accept only Microsoft's cloud tags,
    // and reject junctions, symlinks and unknown redirection providers, including ancestors.
    public static void EnsureNoLinks(string path)
    {
        var current = Normalize(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                var info = Directory.Exists(current) ? (FileSystemInfo)new DirectoryInfo(current) : new FileInfo(current);
                if (info.LinkTarget != null) throw new SafetyException(L.F($"リンクは対象にできません: {current}"));
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if (!OperatingSystem.IsWindows() || !IsCloudTag(GetReparseTag(current)))
                        throw new SafetyException(L.F($"未対応の再解析ポイントです: {current}"));
                }
            }
            else
            {
                // File.Exists returns false for dangling links; inspect attributes as well.
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new SafetyException(L.F($"参照先がないリンクは対象にできません: {current}"));
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
            current = Path.GetDirectoryName(current);
        }
    }

    public static string DirectoryIdentity(string path)
    {
        EnsureNoLinks(path);
        if (!Directory.Exists(path)) throw new SafetyException(L.F($"フォルダーが見つかりません: {path}"));
        if (!OperatingSystem.IsWindows()) return new DirectoryInfo(path).CreationTimeUtc.Ticks.ToString();
        return WindowsIdentity(path);
    }

    private static string WindowsIdentity(string path)
    {
        using var handle = CreateFileW(Extended(path), 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var data))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return $"{data.VolumeSerialNumber:X8}:{data.FileIndexHigh:X8}{data.FileIndexLow:X8}";
    }

    internal static bool StillAtPath(FileStream file)
    {
        EnsureSingleLinkForWrite(file.Name);
        if (OperatingSystem.IsWindows())
            return GetFileInformationByHandle(file.SafeFileHandle, out var data)
                && WindowsIdentity(file.Name) == $"{data.VolumeSerialNumber:X8}:{data.FileIndexHigh:X8}{data.FileIndexLow:X8}";
        return OperatingSystem.IsLinux()
            && new FileInfo($"/proc/self/fd/{file.SafeFileHandle.DangerousGetHandle()}").LinkTarget == file.Name;
    }

    public static void EnsureSingleLinkForWrite(string path)
    {
        EnsureNoLinks(path);
        if (!File.Exists(path) || !OperatingSystem.IsWindows()) return;
        using var handle = CreateFileW(Extended(path), 0, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var data))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (data.NumberOfLinks > 1) throw new SafetyException(L.F($"ハードリンクへの上書きは行いません: {path}"));
    }

    // Direct Win32 calls stop at MAX_PATH without the extended prefix; .NET file APIs add it themselves.
    private static string Extended(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.Length < 248 || full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    private static bool IsCloudTag(uint tag) => (tag & 0xFFFF0FFF) == 0x9000001A;
    private static uint GetReparseTag(string path)
    {
        using var handle = CreateFileW(Extended(path), 0, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var buffer = new byte[16384];
        if (!DeviceIoControl(handle, 0x000900A8, IntPtr.Zero, 0, buffer, buffer.Length, out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return BitConverter.ToUInt32(buffer);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnectionW(string localName, [Out] char[] remoteName, ref int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string device, [Out] char[] target, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, int length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInformation information);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
}
