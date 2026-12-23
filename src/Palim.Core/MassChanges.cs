using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Palim.Core;

public enum MassChangeSensitivity { Off, Low, Normal, High }

public sealed record MassChangeHold(int Tracked, int Overwrites, int Deletions, ImmutableArray<string> Paths, string Fingerprint)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Problem => L.F($"大量の変更を検出したため、自動コピーを停止しました。上書き予定 {Overwrites} 件、作業元で削除 {Deletions} 件。");
}

public sealed partial class BackupEngine
{
    internal Func<MassChangeSensitivity>? ReadSensitivity { get; init; }

    /// <summary>Approve only the held changes. Resume separately to run the next comparison.</summary>
    public async Task ApproveMassChange(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            if (state.Mode != BackupMode.Stopped || state.MassChange == null)
                throw new SafetyException(L.T("承認できる大量の変更はありません。"));
            var hold = state.MassChange;
            state.ApprovedMassChange = hold.Fingerprint;
            state.MassChange = null;
            state.Notice = null;
            try { Save(); }
            catch
            {
                state.ApprovedMassChange = null;
                state.MassChange = hold;
                state.Notice = hold.Problem;
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private bool MatchesBackup(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            return state.Files.TryGetValue(path, out var record) && record.BackupHash != null
                && FileInventory.HashIfExists(PathSafety.Resolve(profile.SourceDirectory, path)) == record.BackupHash;
        }
        catch (Exception error) when (IsReadError(error)) { return false; }
    }

    private sealed record AffectedFile(string Path, string? BackupHash, string? SourceHash);

    private void CheckMassChanges(FileInventory inventory, PendingSet held)
    {
        var (minimum, percent) = (ReadSensitivity?.Invoke() ?? MassChangeSensitivity.Normal) switch
        {
            MassChangeSensitivity.Off => (0, 0),
            MassChangeSensitivity.Low => (200, 50),
            MassChangeSensitivity.High => (20, 15),
            _ => (50, 30)
        };
        var tracked = state.Files.Count(pair => pair.Value.DeletedFromSourceUtc == null
            && (inventory.Files.ContainsKey(pair.Key) || !inventory.Scan.IsExcluded(pair.Key, pair.Value.Length)));
        var affected = new List<AffectedFile>();
        if (minimum > 0 && tracked >= minimum)
        {
            foreach (var (path, record) in state.Files)
            {
                if (held.Contains(path)) continue;
                if (inventory.Files.TryGetValue(path, out var file))
                {
                    if (record.BackupHash != null && record.BackupHash != file.Hash)
                        affected.Add(new(path, record.BackupHash, file.Hash));
                }
                else if (record.DeletedFromSourceUtc == null && !inventory.Scan.IsExcluded(path, record.Length))
                    affected.Add(new(path, record.BackupHash, null));
            }
        }

        // Consume approval before the first write, even if this scan no longer reaches the threshold.
        var approved = state.ApprovedMassChange;
        state.ApprovedMassChange = null;
        if (minimum > 0 && affected.Count >= minimum && affected.Count * 100L >= tracked * (long)percent)
        {
            affected.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            var fingerprint = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(affected)));
            if (fingerprint != approved)
            {
                var deleted = affected.Count(f => f.SourceHash == null);
                state.MassChange = new(tracked, affected.Count - deleted, deleted,
                    affected.Select(f => f.Path).ToImmutableArray(), fingerprint);
                state.Mode = BackupMode.Stopped;
                state.Notice = state.MassChange.Problem;
                Save();
                throw new SafetyException(state.Notice);
            }
        }
        if (approved != null) Save();
    }
}
