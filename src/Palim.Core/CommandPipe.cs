using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Palim.Core;

public sealed class CommandPipe : IAsyncDisposable
{
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private readonly CancellationTokenSource stop = new();
    private readonly Task listener;
    private sealed record Reply(JsonElement? Result, string? Error);

    private static string Name(string directory)
    {
        var path = PathSafety.Normalize(directory);
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        return "palim-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..32];
    }

    public CommandPipe(string directory, Func<BackupCommand, Task<JsonElement>> handle)
    {
        listener = ListenAsync(Name(directory), handle, stop.Token);
    }

    private static async Task ListenAsync(string name, Func<BackupCommand, Task<JsonElement>> handle, CancellationToken token)
    {
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, Options);
        while (!token.IsCancellationRequested)
        {
            await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
            try
            {
                using var reader = new StreamReader(pipe, leaveOpen: true);
                using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var line = await reader.ReadLineAsync(timeout.Token);
                if (line == null) continue;
                Reply reply;
                try
                {
                    var command = JsonSerializer.Deserialize<BackupCommand>(line) ?? throw new JsonException();
                    reply = new(await handle(command), null);
                }
                catch (Exception error) { reply = new(null, error.Message); }
                await writer.WriteLineAsync(JsonSerializer.Serialize(reply).AsMemory(), token);
                // Windows discards unread bytes on Disconnect. Wait for the client to close.
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await reader.ReadLineAsync(timeout.Token);
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            finally { pipe.Disconnect(); }
        }
    }

    public static async Task<JsonElement> SendAsync(string directory, BackupCommand command)
    {
        using var pipe = new NamedPipeClientStream(".", Name(directory), PipeDirection.InOut, Options,
            System.Security.Principal.TokenImpersonationLevel.Identification);
        // Only fall back before sending. A dropped reply must never repeat a write.
        try { await pipe.ConnectAsync(300); }
        catch (TimeoutException) { return await command.RunAsync(new FolderCatalog(directory)); }
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(command));
        var reply = JsonSerializer.Deserialize<Reply>(await reader.ReadLineAsync() ?? throw new EndOfStreamException());
        return reply?.Result ?? throw new SafetyException(reply?.Error ?? L.T("コマンドが不正です。"));
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await listener; }
        catch (OperationCanceledException) { }
        finally { stop.Dispose(); }
    }
}
