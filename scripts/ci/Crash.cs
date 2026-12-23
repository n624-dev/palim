using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

partial class Smoke
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint SendMessageTimeoutW(nint window, uint message, nint param, nint value, uint flags, uint timeout, out nuint result);

    const int Tracked = 120, Changed = 30; // Few enough not to look like a mass change.

    // Ends real copying processes at arbitrary points. Whatever the timing, no unchanged destination may
    // ask for a review, and every overwritten version must be listed exactly once.
    static void Crash()
    {
        Directory.CreateDirectory(Source);
        static string Body(int file, int version) =>
            $"file {file} version {version} " + new string((char)('a' + version % 26), file % 4 == 0 ? 2_000_000 : 2_000);
        static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        var versions = new int[Tracked];
        for (var i = 0; i < Tracked; i++) File.WriteAllText(Combine(Source, $"f{i}"), Body(i, 0));
        Seed();
        var random = new Random();
        int partial = 0, torn = 0;

        void Round(int round, string kind, Func<Process> start, Action<Process> end)
        {
            var files = Enumerable.Range(0, Tracked).OrderBy(_ => random.Next()).Take(Changed).ToArray();
            var before = (int[])versions.Clone();
            foreach (var i in files) File.WriteAllText(Combine(Source, $"f{i}"), Body(i, versions[i] = round));
            // Counting preserved versions shows the progress without opening any file of the running scan.
            int Preserved() => Directory.GetDirectories(Profile.RecoveryDirectory, "backup-before-update-*").Length;
            var target = Preserved() + random.Next(1, Changed);
            using (var process = start())
            {
                var timer = Stopwatch.StartNew();
                while (!process.HasExited && Preserved() < target)
                {
                    Check(timer.Elapsed.TotalSeconds < 60, "Copying did not start");
                    Thread.Sleep(1);
                }
                Thread.Sleep(random.Next(0, 12));
                end(process);
                process.WaitForExit();
            }

            var written = new List<int>();
            var half = false;
            foreach (var i in files)
            {
                var hash = FileInventory.HashIfExists(Combine(Copy, $"f{i}"));
                if (hash == Hash(Body(i, before[i]))) continue;
                written.Add(i);
                half |= hash != Hash(Body(i, round));
            }
            if (written.Count is > 0 and < Changed) partial++;
            if (half) torn++;

            using var engine = new BackupEngine(Profile);
            void Listed(IEnumerable<int> expected)
            {
                var history = engine.ReadHistoryAsync().GetAwaiter().GetResult();
                foreach (var i in expected)
                {
                    var old = Hash(Body(i, before[i]));
                    var rows = history.Where(e => e.RelativePath == $"f{i}" && e.Kind == HistoryKind.Updated && e.PreservedHash == old).ToArray();
                    Check(rows.Length == 1, $"{kind} {round}: previous version of f{i} is listed {rows.Length} times");
                    Check(FileInventory.HashIfExists(engine.GetPreservedPath(rows[0])!) == old, $"{kind} {round}: damaged version of f{i}");
                }
            }
            Listed(written);
            try { engine.ResumeAsync().GetAwaiter().GetResult(); }
            catch (SafetyException error)
            {
                Check(half, $"{kind} {round}: review without a half-written file: {error.Message}");
                engine.PreserveDestinationAndReconcileAsync().GetAwaiter().GetResult();
                engine.ResumeAsync().GetAwaiter().GetResult();
            }
            engine.SyncAsync().GetAwaiter().GetResult();
            foreach (var i in files) Check(FileInventory.HashIfExists(Combine(Copy, $"f{i}")) == Hash(Body(i, round)), $"{kind} {round}: f{i} was not copied");
            Listed(files);
            engine.StopAsync().GetAwaiter().GetResult();
        }

        const int cli = 30, app = 5;
        for (var round = 1; round <= cli; round++)
            Round(round, "CLI", () => Start(Combine(App, "palim-cli.exe"), "backup", id), process => process.Kill());
        Log($"CLI: {cli} rounds, {partial} ended midway, {torn} half-written");
        Check(partial >= cli / 3, "Too few rounds ended while copying");
        for (var round = cli + 1; round <= cli + app; round++)
            Round(round, "App", () => Start(Combine(App, "Palim.exe"), "--background"), process => process.Kill());
        Round(cli + app + 1, "Sign-out", () => Start(Combine(App, "Palim.exe"), "--background"), process =>
        {
            // What Windows sends at sign-out: the window may finish within a few seconds, then the process ends.
            var handle = WindowOf(process.Id);
            Check(handle != 0, "No window to notify");
            SendMessageTimeoutW(handle, 0x11, 0, 0, 0, 10000, out _);
            SendMessageTimeoutW(handle, 0x16, 1, 0, 0, 10000, out _);
            if (!process.HasExited) process.Kill();
        });
        Log($"All: {cli + app + 1} rounds, {partial} ended midway, {torn} half-written");
    }

    static nint WindowOf(int process)
    {
        for (nint handle = 0; (handle = FindWindowEx(0, handle, null, "Palim")) != 0;)
        {
            GetWindowThreadProcessId(handle, out var owner);
            if (owner == process) return handle;
        }
        return 0;
    }
}
