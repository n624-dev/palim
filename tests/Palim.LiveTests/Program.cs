using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Microsoft.VisualBasic.FileIO;
using Palim.Core;

// Deliberately excluded from automatic CI execution: an explicit cloud root is required.
if (args is not ["--cloud-root", var cloudRoot, "--msys-bin", var msysBin])
{
    Console.Error.WriteLine("Usage: --cloud-root <existing OneDrive sync root> --msys-bin <existing MSYS usr/bin>");
    return 2;
}
cloudRoot = PathSafety.Normalize(cloudRoot);
msysBin = PathSafety.Normalize(msysBin);
PathSafety.EnsureNoLinks(cloudRoot);
if (!Directory.Exists(cloudRoot) || !File.Exists(Path.Combine(msysBin, "vim.exe")))
    throw new SafetyException("OneDrive root or MSYS Vim is unavailable.");
var rootState = CloudState.Read(cloudRoot);
Console.WriteLine($"Cloud root metadata: attributes=0x{rootState.Attributes:X}, tag=0x{rootState.ReparseTag:X}, state=0x{rootState.State:X}");
CloudState.RequireRegisteredRoot(cloudRoot);
var id = Guid.NewGuid().ToString("N");
var testName = "_PalimVerification_" + DateTimeOffset.Now.ToString("yyyyMMdd") + "_" + id[..12];
var localRoot = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "live-" + id);
var profile = new BackupProfile
{
    Id = id,
    SourceDirectory = Path.Combine(localRoot, "source"),
    BackupDirectory = Path.Combine(cloudRoot, testName),
    StateDirectory = Path.Combine(localRoot, "state"),
    RecoveryDirectory = Path.Combine(localRoot, "recovery"),
    QuietSeconds = 3,
    ScanIntervalSeconds = 30
};
PathSafety.Validate(profile);
if (Directory.Exists(profile.BackupDirectory)) throw new SafetyException("Refusing an existing test destination.");
Directory.CreateDirectory(Path.Combine(profile.SourceDirectory, "docs"));
Directory.CreateDirectory(Path.Combine(profile.SourceDirectory, "日本語"));
File.WriteAllText(Path.Combine(profile.SourceDirectory, "docs", "note.txt"), "First text.\n");
File.WriteAllText(Path.Combine(profile.SourceDirectory, "delete-me.txt"), "Generated disposable integration fixture.\n");
File.WriteAllText(Path.Combine(profile.SourceDirectory, "日本語", "説明.txt"), "検証専用データ。個人のファイルは含みません。\n");
var report = new LiveReport { TestName = testName, StartedUtc = DateTimeOffset.UtcNow };
BackupEngine? engine = null;
BackupWorker? worker = null;
var failed = false;
try
{
    engine = new BackupEngine(profile);
    engine.Message += Console.WriteLine;
    var checkpoint = await engine.InitializeAsync();
    report.Checks.Add("Initial local checkpoint and copy are byte-identical.");
    var cloudFiles = new[] { "docs/note.txt", "delete-me.txt", "日本語/説明.txt", PathSafety.MarkerName };
    report.CloudObservations.Add(await WaitForCloudAsync(profile.BackupDirectory, cloudFiles, "initial-upload"));
    var originalFileId = CloudState.FileIdentity(Path.Combine(profile.BackupDirectory, "docs", "note.txt"));
    worker = new BackupWorker(engine);
    worker.Message += Console.WriteLine;
    await worker.StartAsync();

    var startInfo = new ProcessStartInfo(Path.Combine(msysBin, "vim.exe"))
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
    };
    foreach (var argument in new[] { "-Nu", "NONE", "-n", "-i", "NONE", "-es", "-c", "normal! gg0rX", "-c", "wq!",
        Path.Combine(profile.SourceDirectory, "docs", "note.txt").Replace('\\', '/') })
        startInfo.ArgumentList.Add(argument);
    using (var vim = Process.Start(startInfo) ?? throw new IOException("Failed to start MSYS Vim."))
    {
        await vim.WaitForExitAsync();
        if (vim.ExitCode != 0) throw new IOException("MSYS Vim failed: " + await vim.StandardError.ReadToEndAsync());
    }
    const string secondVersion = "Xirst text.\n";
    Check(File.ReadAllText(Path.Combine(profile.SourceDirectory, "docs", "note.txt")) == secondVersion, "MSYS Vim saved the expected content.");
    await WaitForContentAsync(Path.Combine(profile.BackupDirectory, "docs", "note.txt"), secondVersion);
    report.Checks.Add("MSYS Vim write was copied by the actual FileSystemWatcher worker.");
    report.CloudObservations.Add(await WaitForCloudAsync(profile.BackupDirectory, cloudFiles, "vim-update-upload"));
    Check(originalFileId == CloudState.FileIdentity(Path.Combine(profile.BackupDirectory, "docs", "note.txt")),
        "Destination identity changed during overwrite.");
    report.Checks.Add("Existing destination file identity was preserved across the update.");

    File.Delete(Path.Combine(profile.SourceDirectory, "delete-me.txt"));
    worker.Signal();
    var deletionDeadline = DateTimeOffset.UtcNow.AddSeconds(45);
    while (engine.Status.RetainedDeleted != 1 && DateTimeOffset.UtcNow < deletionDeadline) await Task.Delay(500);
    Check(engine.Status.RetainedDeleted == 1, "Source deletion was not recorded.");
    Check(File.Exists(Path.Combine(profile.BackupDirectory, "delete-me.txt")), "Source deletion removed the backup.");
    report.Checks.Add("Deleting a disposable source fixture retained its OneDrive backup.");

    await worker.DisposeAsync();
    worker = null;
    await engine.BeginRestoreAsync();
    engine.Dispose();
    engine = new BackupEngine(profile);
    Check(engine.Status.Mode == BackupMode.Restoring, "Restore mode did not survive restart.");
    report.Checks.Add("Restore pause persisted across an engine restart.");
    // The user declined browser sign-in. This exercises application restoration with a
    // preserved old version, and is NOT claimed as a OneDrive version-history restore.
    var plan = await engine.PrepareRestoreAsync(["docs/note.txt", "delete-me.txt"], checkpoint);
    var receipt = await engine.ApplyRestoreAsync(plan);
    Check(receipt.Completed, "Restore did not complete.");
    Check(File.ReadAllText(Path.Combine(profile.SourceDirectory, "docs", "note.txt")) == "First text.\n", "Source was not restored.");
    Check(File.ReadAllText(Path.Combine(receipt.OriginalDirectory, "docs", "note.txt")) == secondVersion, "Current source was not preserved.");
    Check(File.Exists(Path.Combine(profile.SourceDirectory, "delete-me.txt")), "Deleted source was not restored.");
    Check(File.ReadAllText(Path.Combine(profile.BackupDirectory, "docs", "note.txt")) == secondVersion,
        "Restoration resumed the copy before explicit completion.");
    report.Checks.Add("Selected old-version and deleted-file restore succeeded; current source was preserved.");
    await engine.CompleteRestoreAsync();
    Check(engine.Status.Mode == BackupMode.Stopped, "Restore completion restarted automatic copying.");
    await engine.ResumeAsync();
    var restoredCopy = await engine.SyncAsync();
    Check(restoredCopy.Copied == 1, "Expected exactly one restored-version upload.");
    report.CloudObservations.Add(await WaitForCloudAsync(profile.BackupDirectory, cloudFiles, "restored-content-upload"));
    Check(originalFileId == CloudState.FileIdentity(Path.Combine(profile.BackupDirectory, "docs", "note.txt")),
        "Destination identity changed after restoration.");
    await engine.StopAsync();
    report.FinalMode = engine.Status.Mode.ToString();
    Check(engine.Status.Mode == BackupMode.Stopped, "Engine was not stopped.");
    report.Checks.Add("Restored content reached provider-reported IN_SYNC without pause/restart of OneDrive.");
    report.Success = true;
}
catch (Exception error)
{
    failed = true;
    report.Error = error.ToString();
    Console.Error.WriteLine(error);
}
finally
{
    if (worker != null) await worker.DisposeAsync();
    if (engine != null) { await engine.StopAsync(); engine.Dispose(); }
    try
    {
        // Cleanup only the freshly generated, marker-owned test folder, reversibly.
        if (Directory.Exists(profile.BackupDirectory))
        {
            if (!PathSafety.Within(profile.BackupDirectory, cloudRoot)
                || Path.GetFileName(profile.BackupDirectory) != testName)
                throw new SafetyException("Cleanup target escaped the generated test folder.");
            PathSafety.EnsureNoLinks(profile.BackupDirectory);
            var ownerPath = Path.Combine(profile.BackupDirectory, PathSafety.MarkerName);
            PathSafety.EnsureNoLinks(ownerPath);
            var owner = JsonFiles.Read<BackupOwner>(ownerPath);
            if (owner.ProfileId != id) throw new SafetyException("Cleanup marker does not belong to this test.");
            FileSystem.DeleteDirectory(profile.BackupDirectory, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            report.TestFolderRemovedLocally = !Directory.Exists(profile.BackupDirectory);
        }
    }
    catch (Exception cleanupError) { report.CleanupError = cleanupError.Message; }
    report.CompletedUtc = DateTimeOffset.UtcNow;
    JsonFiles.Write(Path.Combine(localRoot, "live-report.json"), report);
    Console.WriteLine($"Report: {Path.Combine(localRoot, "live-report.json")}");
    Console.WriteLine($"Success={report.Success}; TestFolderRemovedLocally={report.TestFolderRemovedLocally}; FinalMode={report.FinalMode}");
    Console.WriteLine("OneDrive browser version-history restore was NOT tested; no production profile or startup task was created.");
}
return failed ? 1 : 0;

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
static async Task WaitForContentAsync(string path, string expected)
{
    var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
    while (DateTimeOffset.UtcNow < deadline)
    {
        try { if (File.ReadAllText(path) == expected) return; }
        catch (IOException) { }
        await Task.Delay(500);
    }
    throw new TimeoutException("Watcher copy did not reach expected content.");
}

static async Task<CloudObservation> WaitForCloudAsync(string root, IEnumerable<string> relativePaths, string phase)
{
    var started = DateTimeOffset.UtcNow;
    var deadline = started.AddSeconds(180);
    var paths = relativePaths.ToArray();
    var nextProgress = started;
    while (DateTimeOffset.UtcNow < deadline)
    {
        var states = paths.ToDictionary(path => path, path => CloudState.Read(Path.Combine(root, path)));
        if (states.Values.All(value => value.IsPlaceholder && value.IsInSync))
        {
            Console.WriteLine($"PASS {phase}: all {paths.Length} test files report Cloud Files IN_SYNC.");
            return new CloudObservation(phase, DateTimeOffset.UtcNow, states);
        }
        if (DateTimeOffset.UtcNow >= nextProgress)
        {
            Console.WriteLine($"Waiting {phase}: " + string.Join(", ", states.Select(pair => $"{pair.Key}: InSync={pair.Value.InSyncState?.ToString() ?? "pending-placeholder"}")));
            nextProgress = DateTimeOffset.UtcNow.AddSeconds(20);
        }
        await Task.Delay(2000);
    }
    throw new TimeoutException($"OneDrive did not report IN_SYNC within 180 seconds: {phase}");
}

sealed class LiveReport
{
    public required string TestName { get; init; }
    public DateTimeOffset StartedUtc { get; init; }
    public DateTimeOffset CompletedUtc { get; set; }
    public List<string> Checks { get; } = [];
    public List<CloudObservation> CloudObservations { get; } = [];
    public bool Success { get; set; }
    public string? FinalMode { get; set; }
    public bool TestFolderRemovedLocally { get; set; }
    public string? Error { get; set; }
    public string? CleanupError { get; set; }
    public bool OneDriveVersionHistoryRestored => false;
}
sealed record CloudObservation(string Phase, DateTimeOffset ConfirmedUtc, Dictionary<string, CloudState> Files);
sealed record CloudState(uint Attributes, uint ReparseTag, uint State, int? InSyncState = null)
{
    public bool IsPlaceholder => InSyncState != null || (State != uint.MaxValue && (State & 1) != 0);
    public bool IsInSync => InSyncState == 1 || (InSyncState == null && State != uint.MaxValue && (State & 8) != 0);
    public static CloudState Read(string path)
    {
        // Cloud attributes may be hidden by Windows compatibility behavior. Keep these
        // as diagnostics and use CfGetPlaceholderInfo for the actual provider sync state.
        var handle = Native.FindFirstFileW(path, out var info);
        if (handle == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var state = Native.CfGetPlaceholderStateFromAttributeTag(info.Attributes, info.Reserved0);
            // Compatibility mode may disguise placeholder attributes on a thread-pool thread.
            // Query the Cloud Files API directly instead of changing any process/system mode.
            using var file = Native.CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            if (file.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            var buffer = new byte[65536];
            var result = Native.CfGetPlaceholderInfo(file, 0, buffer, buffer.Length, out _);
            return new CloudState(info.Attributes, info.Reserved0, state,
                result == 0 ? BitConverter.ToInt32(buffer, 4) : null);
        }
        finally { Native.FindClose(handle); }
    }
    public static string FileIdentity(string path)
    {
        using var handle = Native.CreateFileW(path, 0, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid || !Native.GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return $"{info.VolumeSerial:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}";
    }
    public static void RequireRegisteredRoot(string path)
    {
        // A sync root need not itself have the PLACEHOLDER flag. Query its registration.
        var result = Native.CfGetSyncRootInfoByPath(path, 0, new byte[4096], 4096, out _);
        if (result != 0) throw new SafetyException($"Not a registered Cloud Files sync root (HRESULT 0x{result:X8}).");
    }
}
static class Native
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct FindData
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint SizeHigh, SizeLow, Reserved0, Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string FileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateFileName;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct HandleInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindFirstFileW(string path, out FindData information);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindClose(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo information);
    [DllImport("CldApi.dll")]
    public static extern uint CfGetPlaceholderStateFromAttributeTag(uint attributes, uint reparseTag);
    [DllImport("CldApi.dll", CharSet = CharSet.Unicode)]
    public static extern int CfGetSyncRootInfoByPath(string path, int infoClass, byte[] information, int length, out int returnedLength);
    [DllImport("CldApi.dll")]
    public static extern int CfGetPlaceholderInfo(SafeFileHandle file, int infoClass, byte[] information, int length, out int returnedLength);
}
