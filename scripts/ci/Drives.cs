using System.Collections.Generic;
using static Palim.Core.L;

partial class Smoke
{
    static string Problem() => Cli("status", id)[0].GetProperty("Problem").GetString() ?? "";

    // What the app thought when a check failed.
    static void Explain()
    {
        try
        {
            Log(Cli("status", id).ToString());
            foreach (var line in File.ReadLines(Combine(Profile.StateDirectory, "activity.log")).TakeLast(20)) Log(line);
        }
        catch (Exception error) { Log("No status: " + error.Message); }
    }

    // Destinations that go away and come back: a SUBST letter, a network share and removable volumes made from virtual disks.
    static void Drives(int rounds)
    {
        var failures = new List<string>();
        void Case(string name, Action test)
        {
            try { test(); CloseApp(); Log(name + " passed"); }
            catch (Exception error)
            {
                failures.Add(name);
                Log($"{name} failed: {error.Message}\n{error.StackTrace}");
                Explain();
                Stop();
            }
            Environment.SetEnvironmentVariable("PALIM_DATA", Combine(Work, "data-after-" + name));
            foreach (var folder in Directory.GetDirectories(Source)) Directory.Delete(folder, true);
            foreach (var file in Directory.GetFiles(Source)) File.Delete(file);
        }
        Case("subst", Substituted);
        Case("share", Shared);
        Case("ntfs", () => Removable("ntfs", rounds));
        Case("exfat", () => Removable("exfat", rounds));
        Check(failures.Count == 0, "Failed: " + string.Join(", ", failures));
    }

    static char FreeLetter() => Enumerable.Range('P', 10).Select(c => (char)c).First(c => !Directory.Exists(c + @":\"));

    static void Substituted()
    {
        var letter = FreeLetter() + ":";
        Returning(letter, target => Run("subst", letter, target), () => Run("subst", letter, "/d"));
    }

    // Deleting a share also cuts the connections that are open.
    static void Shared()
    {
        var name = "palim-" + Guid.NewGuid().ToString("N")[..8];
        Returning(@"\\localhost\" + name, target => Run("net", "share", $"{name}={target}", $"/grant:{Environment.UserDomainName}\\{Environment.UserName},full"),
            () => Run("net", "share", name, "/delete", "/y"));
    }

    static void Returning(string root, Action<string> connect, Action disconnect)
    {
        var target = Directory.CreateDirectory(Combine(Work, "target-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        connect(target);
        try
        {
            Copy = root + @"\copy";
            Seed();
            Launch();
            disconnect();
            File.WriteAllText(Combine(Source, "away.txt"), "while away");
            Wait("missing destination reported", () => Health() == "NeedsAttention");
            Log(Problem());
            connect(target);
            Expect(Combine(Copy, "away.txt"), "while away");
            Wait("resident ready", () => Health() == "UpToDate");
        }
        finally { if (Directory.Exists(root + @"\")) disconnect(); }
    }

    static void DiskPart(params string[] lines)
    {
        var script = Combine(Work, "diskpart.txt");
        File.WriteAllLines(script, lines);
        using var process = Process.Start(new ProcessStartInfo("diskpart", ["/s", script]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Check(process.ExitCode == 0, "diskpart failed: " + output);
    }

    static void Removable(string format, int rounds)
    {
        var letter = FreeLetter();
        var disk = Combine(Work, format + ".vhd");
        var select = $"select vdisk file=\"{disk}\"";
        DiskPart($"create vdisk file=\"{disk}\" maximum=120 type=expandable", select, "attach vdisk", "create partition primary",
            $"format fs={format} quick", $"assign letter={letter}");
        void Detach() => DiskPart(select, "detach vdisk");
        void Attach()
        {
            DiskPart(select, "attach vdisk");
            var timer = Stopwatch.StartNew();
            while (!Directory.Exists(letter + @":\"))
            {
                if (timer.Elapsed.TotalSeconds > 10) { DiskPart(select, "select partition 1", $"assign letter={letter}"); break; }
                Thread.Sleep(250);
            }
        }

        try
        {
            Copy = letter + @":\copy";
            Seed();
            Launch();

            Detach();
            File.WriteAllText(Combine(Source, "note.txt"), "while away");
            Wait("missing drive reported", () => Health() == "NeedsAttention");
            Log(Problem());
            Attach();
            Expect(Combine(Copy, "note.txt"), "while away");
            Wait("resident ready", () => Health() == "UpToDate");
            Log(format + " reconnected");

            // The drive is not there yet when the app starts.
            CloseApp();
            Detach();
            resident = Start(Combine(App, "Palim.exe"), "--background");
            Wait("app started", () => File.Exists(Combine(Data, "commands.lock")));
            Thread.Sleep(5000);
            Attach();
            File.WriteAllText(Combine(Source, "note.txt"), "late drive");
            Expect(Combine(Copy, "note.txt"), "late drive");
            Wait("resident ready", () => Health() == "UpToDate");
            Log(format + " connected after the start");

            // Full destination: earlier files stay intact, and copying goes on once there is room.
            var large = Combine(Source, "large.bin");
            using (var file = File.Create(large)) file.SetLength(150L << 20);
            Wait("full drive reported", () => Problem() == T("コピー先の空き容量が足りません。空きができると再開します。"), 90);
            Check(!File.Exists(Combine(Copy, "large.bin")), "Partial copy exposed");
            Check(!Directory.GetFiles(Copy, ".msys-backup-takeover-*").Any(), "Partial copies left on the full drive");
            File.Delete(large);
            Copies("room.txt", "enough room");
            Wait("resident ready", () => Health() == "UpToDate");
            Log(format + " recovered from a full drive");

            // A half-written file stops the folder for a review, so nothing is left to pull out.
            for (var round = 0; round < rounds && Health() == "UpToDate"; round++) Unplug($"{format} {round}", Detach, Attach);
        }
        finally
        {
            Stop();
            try { Detach(); } catch (InvalidOperationException) { }
        }
    }

    // Pulls the drive out while it is written to.
    static void Unplug(string format, Action detach, Action attach)
    {
        const int files = 16;
        static string Body(int file, string version) => $"{file} {version} " + new string(version[0], 3_000_000);
        for (var i = 0; i < files; i++) File.WriteAllText(Combine(Source, $"f{i}"), Body(i, "old"));
        for (var i = 0; i < files; i++) Expect(Combine(Copy, $"f{i}"), Body(i, "old"));
        Wait("resident ready", () => Health() == "UpToDate");
        int Listed(int file) => Cli("history", id).EnumerateArray().Count(row =>
            row.GetProperty("RelativePath").GetString() == $"f{file}" && row.GetProperty("Kind").GetString() == "Updated");
        var listed = Enumerable.Range(0, files).Select(Listed).ToArray();
        int Preserved() => Directory.GetDirectories(Profile.RecoveryDirectory, "backup-before-update-*").Length;
        var before = Preserved();
        for (var i = 0; i < files; i++) File.WriteAllText(Combine(Source, $"f{i}"), Body(i, "new"));
        var timer = Stopwatch.StartNew();
        while (Preserved() < before + 4) { Check(timer.Elapsed.TotalSeconds < 60, "Copying did not start"); Thread.Sleep(1); }
        detach();
        Wait("missing drive reported", () => Health() == "NeedsAttention");
        attach();
        var kept = Enumerable.Range(0, files).Count(i => File.ReadAllText(Combine(Copy, $"f{i}")) == Body(i, "old"));
        Wait("settled", () => Health() == "UpToDate" || Cli("status", id)[0].GetProperty("Status").GetProperty("Mode").GetString() == "NeedsReview", 90);
        var contents = Enumerable.Range(0, files).Select(i => File.ReadAllText(Combine(Copy, $"f{i}"))).ToArray();
        var torn = contents.Where((text, i) => text != Body(i, "old") && text != Body(i, "new")).Count();
        var review = Health() != "UpToDate";
        Log($"{format} unplugged: {files - kept} of {files} touched, {torn} half-written, review: {review}");
        Check(!review || torn > 0, "Review without a half-written file: " + Problem());
        for (var i = 0; i < files; i++)
        {
            if (contents[i] == Body(i, "old")) continue;
            var rows = Listed(i) - listed[i];
            Check(rows == 1, $"Previous version of f{i} is listed {rows} times");
        }
    }
}
