namespace Palim.Core;

public sealed class BackupWorker(BackupEngine engine) : IAsyncDisposable
{
    private readonly SemaphoreSlim wake = new(0, 1);
    private CancellationTokenSource? cancellation;
    private FileSystemWatcher? watcher;
    private Task? loop;
    public bool IsRunning => loop != null && !loop.IsCompleted;
    public event Action<string>? Message;
    public event Action? StatusChanged;
    public string? LastError { get; private set; }
    public bool HasSynced { get; private set; }

    public async Task StartAsync()
    {
        if (IsRunning) return;
        if (loop != null) await StopAsync();
        await engine.ResumeAsync();
        LastError = null;
        HasSynced = false;
        try
        {
            cancellation = new CancellationTokenSource();
            watcher = new FileSystemWatcher(engine.Profile.SourceDirectory)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 16384
            };
            watcher.Changed += (_, _) => Signal();
            watcher.Created += (_, _) => Signal();
            watcher.Deleted += (_, _) => Signal();
            watcher.Renamed += (_, _) => Signal();
            watcher.Error += (_, _) => { Message?.Invoke(L.T("監視通知に欠落があるため、全体照合を行います。")); Signal(); };
            watcher.EnableRaisingEvents = true;
            var token = cancellation.Token;
            loop = Task.Run(() => RunAsync(token));
            Signal();
        }
        catch
        {
            watcher?.Dispose();
            cancellation?.Dispose();
            cancellation = null;
            await engine.StopAsync();
            throw;
        }
    }

    public void Signal()
    {
        try { wake.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var seconds = engine.Profile.ScanIntervalSeconds;
                if (engine.Status.PendingCount > 0) seconds = Math.Min(seconds, 15);
                var notified = await wake.WaitAsync(TimeSpan.FromSeconds(seconds), token);
                if (notified)
                {
                    var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
                    while (DateTimeOffset.UtcNow < deadline
                        && await wake.WaitAsync(TimeSpan.FromSeconds(engine.Profile.QuietSeconds), token)) { }
                }
                if (engine.Status.Mode != BackupMode.Running) break;
                await engine.SyncAsync(token);
                LastError = null;
                HasSynced = true;
                StatusChanged?.Invoke();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (SourceRestoringException error)
            {
                LastError = error.Message;
                StatusChanged?.Invoke();
                await Task.Delay(TimeSpan.FromSeconds(1), token);
                Signal();
            }
            catch (Exception error)
            {
                if (engine.Status.MassChange != null)
                {
                    LastError = null;
                    StatusChanged?.Invoke();
                    break;
                }
                LastError = error.Message;
                Message?.Invoke(L.T("処理を保留しました: ") + error.Message);
                StatusChanged?.Invoke();
                if (engine.Status.Mode != BackupMode.Running) break;
                await Task.Delay(TimeSpan.FromSeconds(15), token);
                Signal();
            }
        }
    }

    public async Task StopAsync()
    {
        cancellation?.Cancel();
        watcher?.Dispose();
        watcher = null;
        if (loop != null)
        {
            try { await loop; }
            catch (OperationCanceledException) { }
        }
        loop = null;
        cancellation?.Dispose();
        cancellation = null;
        await engine.StopAsync();
        StatusChanged?.Invoke();
    }

    public async ValueTask DisposeAsync() { await StopAsync(); wake.Dispose(); }
}
