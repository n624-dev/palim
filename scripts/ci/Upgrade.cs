using System.Security.Cryptography;

partial class Smoke
{
    static void Upgrade()
    {
        App = Combine(Work, "install");
        void Install(string setup) => Run(GetFullPath(setup),
            "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/SP-", "/DIR=" + App);
        // Keep the downloaded release out of the installer artifact.
        Install("artifacts/old/palim-1.0.0-x64-Setup.exe");
        Run("dotnet", "build", "scripts/ci/legacy/Seed.csproj", "-c", "Release",
            "-p:InstalledCore=" + Combine(App, "Palim.Core.dll"));
        Run("dotnet", "scripts/ci/legacy/bin/Release/net10.0/Seed.dll", Work);
        var path = Combine(Data, "folders.json");
        var original = JsonFiles.Read<CatalogData>(path);
        Check(original.Folders.Count == 2 && original.Retention == null, "Expected legacy catalog");
        resident = Start(Combine(App, "Palim.exe"), "--background");
        foreach (var profile in original.Folders)
        {
            File.WriteAllText(Combine(profile.SourceDirectory, "old.txt"), "old");
            Expect(Combine(profile.BackupDirectory, "old.txt"), "old");
        }
        File.WriteAllText(Combine(Source, "old.txt"), "updated");
        Expect(Combine(Copy, "old.txt"), "updated");

        CloseApp();
        static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        var preserved = original.Folders.SelectMany(p => Directory.GetFiles(p.RecoveryDirectory, "*", SearchOption.AllDirectories))
            .ToDictionary(file => file, Hash);
        Check(preserved.Keys.Any(f => GetFileName(f) == "old.txt" && File.ReadAllText(f) == "old"), "No preserved overwrite");
        Log("Legacy watcher and recovery data verified");
        Install("artifacts/release/palim-1.0.0-dev.0-x64-Setup.exe");
        Check(Hash(Combine(App, "Palim.dll")) == Hash("artifacts/publish-x64/Palim.dll"), "Wrong installed build");
        Check(File.Exists(Combine(App, "palim-cli.exe")), "Upgrade missing CLI");
        resident = Start(Combine(App, "Palim.exe"), "--background");
        foreach (var profile in original.Folders)
        {
            File.WriteAllText(Combine(profile.SourceDirectory, "new.txt"), "new");
            Expect(Combine(profile.BackupDirectory, "new.txt"), "new");
            foreach (var root in new[] { profile.SourceDirectory, profile.BackupDirectory })
            {
                Expect(Combine(root, "keep.txt"), root.EndsWith("-extra") ? "original-extra" : "original");
                Expect(Combine(root, "old.txt"), root.EndsWith("-extra") ? "old" : "updated");
                Expect(Combine(root, "new.txt"), "new");
            }
        }
        Check(JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Combine(Data, "ui.json"))).GetProperty("Layout").GetString() == "B", "Layout lost");
        var current = JsonFiles.Read<CatalogData>(path);
        Check(current.Retention == new RetentionSettings(), "Expected unlimited retention");
        Check(JsonSerializer.Serialize(current.Folders) == JsonSerializer.Serialize(original.Folders), "Profiles changed");
        var first = original.Folders[0];
        var entry = Cli("history", first.Id).EnumerateArray().First(row =>
            row.GetProperty("RelativePath").GetString() == "old.txt" && row.GetProperty("PreservedPath").GetString() != null);
        Check(Cli("read", first.Id, entry.GetProperty("PreservedPath").GetString()!).GetProperty("text").GetString() == "old",
            "Upgraded app cannot read legacy history");
        Check(preserved.All(pair => Hash(pair.Key) == pair.Value), "Recovery data changed");
    }
}
