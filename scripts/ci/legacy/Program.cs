using Palim.Core;

// Compile and run against the DLL from the released installer.
var catalog = new FolderCatalog(Environment.GetEnvironmentVariable("PALIM_DATA")!);
foreach (var suffix in new[] { "", "-extra" })
{
    var source = Directory.CreateDirectory(Path.Combine(args[0], "source" + suffix)).FullName;
    File.WriteAllText(Path.Combine(source, "keep.txt"), "original" + suffix);
    var profile = catalog.Propose(source, Path.Combine(args[0], "copy" + suffix), new() { ExcludedFolders = ["ignored"] })
        with { QuietSeconds = 1, ScanIntervalSeconds = 17 };
    catalog.Add(profile);
    using var engine = new BackupEngine(profile);
    await engine.InitializeAsync();
    ResidentPreferences.Save(catalog.ResumePath(profile.Id), profile.Id, true);
}
JsonFiles.Write(Path.Combine(catalog.AppDirectory, "ui.json"), new { Layout = "B" });
