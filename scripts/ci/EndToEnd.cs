partial class Smoke
{
    static void Unc()
    {
        Seed(unc: true);
        Launch();
        var folder = Cli("list").EnumerateArray().Single();
        Check(folder.GetProperty("Id").GetString() == id &&
            folder.GetProperty("BackupDirectory").GetString()!.StartsWith(@"\\localhost\"), "Expected UNC profile");
        File.WriteAllText(Combine(Source, "network.txt"), "through share");
        Cli("backup", id);
        Expect(Combine(Copy, "network.txt"), "through share");
        Expect(Combine(Source, "note.txt"), "after");
    }

    static void EndToEnd()
    {
        Seed();
        Launch();
        Check(Cli("list").EnumerateArray().Single().GetProperty("Id").GetString() == id, "Wrong profile");
        var version = VersionPath();
        var lines = Cli("diff", id, version).GetProperty("Lines").EnumerateArray();
        Check(lines.Any(l => l.GetProperty("Kind").GetString() == "Removed" && l.GetProperty("Text").GetString() == "before") &&
              lines.Any(l => l.GetProperty("Kind").GetString() == "Added" && l.GetProperty("Text").GetString() == "after"), "Wrong diff");
        Cli("pause", id);
        Check(Health() == "Paused", "Pause failed");
        var relative = Combine(new string('a', 100), new string('b', 100), new string('c', 80), "file.txt");
        Directory.CreateDirectory(GetDirectoryName(Combine(Source, relative))!);
        File.WriteAllText(Combine(Source, relative), "long");
        Thread.Sleep(2200);
        Check(!File.Exists(Combine(Copy, relative)), "Copied while paused");
        Cli("resume", id);
        Expect(Combine(Copy, relative), "long");
        Log("Diff, pause and long paths passed");

        // This process holds the exclusive handle while Palim.exe scans.
        using (var held = new FileStream(Combine(Source, "held.txt"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            held.Write("locked"u8);
            held.Flush();
            Cli("backup", id);
            Check(Cli("pending", id).EnumerateArray().Any(p => p.GetProperty("RelativePath").GetString() == "held.txt"),
                "Locked file not pending");
            Check(!File.Exists(Combine(Copy, "held.txt")), "Partial copy exposed");
        }
        Wait("retry", () => { Cli("backup", id); return Cli("pending", id).GetArrayLength() == 0; });
        Expect(Combine(Copy, "held.txt"), "locked");
        var report = Cli("verify", id);
        Check(report.GetProperty("VerifiedCount").GetInt32() >= 4 && report.GetProperty("Problems").GetArrayLength() == 0,
            "Integrity check failed");
        Check(Cli("restore", id, version, "--yes").GetProperty("Completed").GetBoolean(), "Restore failed");
        Expect(Combine(Source, "note.txt"), "before");
        Expect(Combine(Copy, "note.txt"), "after");
        Expect(Combine(Source, "keep.txt"), "keep");
    }
}
