namespace Palim.Core;

internal sealed class SourceRestoringException() : IOException(L.T("同じ作業元を復元中のため、コピーを保留しています。"));

public sealed partial class BackupEngine
{
    // Serialize entry into restore mode with the entire scan, including its writes.
    private static readonly List<BackupEngine> openEngines = [];
    private SemaphoreSlim sourceGate = null!;

    private void RegisterSource()
    {
        lock (openEngines)
        {
            var shared = openEngines.FirstOrDefault(e => SharesSource(e.profile));
            openEngines.Add(this);
            sourceGate = shared?.sourceGate ?? new SemaphoreSlim(1);
        }
    }

    private bool SharesSource(BackupProfile other) =>
        PathSafety.Within(profile.SourceDirectory, other.SourceDirectory)
        && PathSafety.Within(other.SourceDirectory, profile.SourceDirectory);

    internal sealed class SourceLease(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore.Release();
    }

    internal async Task<SourceLease> LockSourceAsync(CancellationToken token, bool copying = true)
    {
        await sourceGate.WaitAsync(token);
        var lease = new SourceLease(sourceGate);
        try
        {
            if (copying && IsRestoringElsewhere()) throw new SourceRestoringException();
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private bool IsRestoringElsewhere()
    {
        if (catalog?.HasPendingTakeover(profile) == true) return true;
        BackupEngine[] siblings;
        lock (openEngines)
            siblings = openEngines.Where(e => e != this && e.sourceGate == sourceGate).ToArray();
        if (siblings.Any(e => e.Status.Mode == BackupMode.Restoring)) return true;

        // Standalone commands open only the requested profile. Restore mode survives restart.
        foreach (var other in catalog?.ActiveProfiles ?? [])
        {
            if (other.Id == profile.Id || siblings.Any(e => e.profile.Id == other.Id) || !SharesSource(other)) continue;
            if (SavedRestore(other)) return true;
        }
        return false;
    }

    internal static bool SavedRestore(BackupProfile other)
    {
        var path = Path.Combine(other.StateDirectory, "state.json");
        PathSafety.EnsureNoLinks(path);
        try { return JsonFiles.Read<BackupState>(path).Mode == BackupMode.Restoring; }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        return false;
    }
}
