using System.Security.Cryptography;
using System.Text.Json;

namespace Palim.Core;

public enum McpPermission { ReadOnly, Write, Execute }

public sealed partial class FolderCatalog
{
    public McpPermission McpPermission
    {
        get => Enum.IsDefined(data.McpPermission) ? data.McpPermission : McpPermission.ReadOnly;
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            var updated = data with { McpPermission = value };
            Save(updated);
            data = updated;
        }
    }
}

public sealed partial class BackupEngine
{
    internal async Task<HistoryEntry> VersionAsync(string? version)
    {
        var entry = (await ReadHistoryAsync()).FirstOrDefault(e => version != null && e.PreservedPath == version);
        await gate.WaitAsync();
        try
        {
            if (entry == null || !state.Files.TryGetValue(entry.RelativePath, out var record)
                || record.BackupHash == null || GetPreservedPath(entry) == null)
                throw new SafetyException(L.T("退避した履歴ファイルが見つかりません。"));
            return entry;
        }
        finally { gate.Release(); }
    }

    internal async Task<object> ReadVersionAsync(HistoryEntry entry, bool diff)
    {
        var past = GetPreservedPath(entry) ?? throw new SafetyException(L.T("退避した履歴ファイルが見つかりません。"));
        if (diff)
        {
            if (PathSafety.DirectoryIdentity(profile.SourceDirectory) != state.SourceIdentity)
                throw new SafetyException(L.T("作業元のフォルダーが入れ替わっています。自動処理を中止します。"));
            var result = await FileDiff.CompareAsync(past, PathSafety.Resolve(profile.SourceDirectory, entry.RelativePath));
            if (result.Past.Hash != entry.PreservedHash) throw new SafetyException(L.T("退避データが変更されています。"));
            return result;
        }
        using var input = FileDiff.Open(past);
        if (input.Length > 256 * 1024) throw new SafetyException(L.T("読み取れるのは 256 KiB 以下のテキストだけです。"));
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != entry.PreservedHash)
            throw new SafetyException(L.T("退避データが変更されています。"));
        var text = FileDiff.Decode(bytes);
        if (text == null || text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new SafetyException(L.T("読み取れるのは 256 KiB 以下のテキストだけです。"));
        return new { text };
    }
}

public sealed record BackupCommand(string Name, string? Folder = null, string? Version = null,
    bool Yes = false, bool Mcp = false)
{
    private static readonly Dictionary<string, McpPermission> Tools = new()
    {
        ["status"] = McpPermission.ReadOnly, ["history"] = McpPermission.ReadOnly,
        ["read"] = McpPermission.ReadOnly, ["diff"] = McpPermission.ReadOnly,
        ["backup"] = McpPermission.Write, ["pause"] = McpPermission.Write,
        ["resume"] = McpPermission.Write, ["verify"] = McpPermission.Write,
        ["restore"] = McpPermission.Execute
    };

    public async Task<JsonElement> RunAsync(FolderCatalog catalog, IReadOnlyList<FolderSession>? sessions = null)
    {
        if (Name == "tools")
            return JsonSerializer.SerializeToElement(Tools.Where(t => t.Value <= catalog.McpPermission).Select(t => t.Key));
        if (Mcp && (!Tools.TryGetValue(Name, out var level) || level > catalog.McpPermission))
            throw new SafetyException(L.T("このツールは許可されていません。"));
        if (Name == "restore" && !Yes) throw new SafetyException(L.T("復元には明示的な確認が必要です（--yes）。"));
        if (Name == "list")
            return JsonSerializer.SerializeToElement(catalog.Folders.Select(p => new { p.Id, p.SourceDirectory, p.BackupDirectory }));

        var profiles = catalog.Folders.Where(p => Folder == null || p.Id == Folder).ToArray();
        if (profiles.Length != 1 && (Folder != null || Name != "status"))
            throw new SafetyException(L.T("フォルダー ID を指定してください。"));
        var rows = new List<object>();
        foreach (var profile in profiles)
        {
            await using var local = sessions == null ? new FolderSession(catalog, profile, Name is "backup" or "resume") : null;
            var session = local ?? sessions!.Single(s => s.Profile.Id == profile.Id);
            if (session.LoadError != null) throw new SafetyException(session.LoadError);
            if (Name == "status")
            {
                rows.Add(new { profile.Id, profile.SourceDirectory, profile.BackupDirectory, session.Health, session.Status, session.Problem });
                continue;
            }
            var result = await ExecuteAsync(session, local != null);
            return JsonSerializer.SerializeToElement(result, JsonFiles.Options);
        }
        return JsonSerializer.SerializeToElement(rows, JsonFiles.Options);
    }

    private async Task<object> ExecuteAsync(FolderSession session, bool local)
    {
        var engine = session.Engine;
        switch (Name)
        {
            case "pending": return session.PendingFiles;
            case "history": return await engine.ReadHistoryAsync();
            case "read":
            case "diff": return await engine.ReadVersionAsync(await engine.VersionAsync(Version), Name == "diff");
            case "verify": return await engine.VerifyIntegrityAsync();
            case "pause":
                await session.PauseAsync();
                return engine.Status;
        }
        if (engine.Status.Mode is BackupMode.NeedsReview or BackupMode.Restoring || session.MassChange != null)
            throw new SafetyException(session.Problem ?? L.T("アプリで状態を確認してください。"));
        switch (Name)
        {
            case "resume" when !local:
                await session.StartAsync();
                return engine.Status;
            case "resume":
            case "backup":
                var running = session.IsRunning;
                if (!running) await engine.ResumeAsync();
                ScanResult scan;
                try { scan = await engine.FullSyncAsync(); }
                finally { if (!running) await engine.StopAsync(); }
                if (Name == "resume") session.Remember(true);
                return new { scan.Copied, scan.RetainedDeleted, scan.CompletedUtc, engine.Status };
            case "restore":
                var entry = await engine.VersionAsync(Version);
                // A running scan may have entered review while we waited for the journal.
                await session.PauseAsync();
                if (engine.Status.Mode != BackupMode.Stopped || session.MassChange != null)
                    throw new SafetyException(session.Problem ?? L.T("アプリで状態を確認してください。"));
                await engine.BeginRestoreAsync();
                var plan = await engine.PrepareHistoryRestoreAsync(entry);
                var receipt = await engine.ApplyRestoreAsync(plan);
                try { await engine.CompleteRestoreAsync(); }
                catch (Exception error)
                {
                    receipt.Warning = L.F($"復元を適用しましたが、復元モードを終了できませんでした: {error.Message}");
                }
                return receipt;
            default: throw new SafetyException(L.T("コマンドが不正です。"));
        }
    }
}
