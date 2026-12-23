using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Palim.Core;

public sealed partial record FileStamp
{
    public long? ChangeTime { get; init; }
    public string? FileId { get; init; }

    // Missing metadata (old states or unsupported filesystems) cannot prove a cache hit.
    internal bool Matches(FileStamp? previous) => ChangeTime is > 0 && FileId != null && this == previous;

    // File times move in steps of up to 16 ms, so another edit within the same step would look unchanged.
    // Call this after reading the content and before closing the file. A fresh stamp then only costs one more read.
    internal FileStamp Settled() => Settled(DateTime.UtcNow);

    internal FileStamp Settled(DateTime now) =>
        ChangeTime is > 0 and var time && now.ToFileTimeUtc() - time < TimeSpan.FromMilliseconds(100).Ticks ? this with { ChangeTime = null } : this;

    internal static FileStamp Read(FileStream input)
    {
        var handle = input.SafeFileHandle;
        var stamp = new FileStamp(input.Length, File.GetLastWriteTimeUtc(handle));
        if (!OperatingSystem.IsWindows()
            || !GetFileInformationByHandleEx(handle, 0, out BasicInfo basic, Marshal.SizeOf<BasicInfo>())
            || !GetFileInformationByHandleEx(handle, 18, out IdInfo id, Marshal.SizeOf<IdInfo>()))
            return stamp;
        return stamp with { ChangeTime = basic.ChangeTime, FileId = $"{id.Volume:X16}:{id.High:X16}{id.Low:X16}" };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long Creation, Access, Write, ChangeTime;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IdInfo
    {
        public ulong Volume, Low, High;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out BasicInfo info, int size);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out IdInfo info, int size);
}
