global using System;
global using System.Diagnostics;
global using System.IO;
global using System.Linq;
global using System.Text.Json;
global using System.Threading;
global using Palim.Core;
global using static System.IO.Path;

partial class Smoke
{
    static readonly string Work = Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "test-" + Guid.NewGuid().ToString("N"));
    static readonly string Output = GetFullPath("artifacts/checks");
    static string App = GetFullPath("artifacts/app");
    static readonly string Source = Combine(Work, "source");
    static string Copy = Combine(Work, "copy");
    static string Data => Environment.GetEnvironmentVariable("PALIM_DATA")!;
    static string id = "", label = "";
    static BackupProfile Profile = null!;
    static Process? resident;

    static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            throw new InvalidOperationException("Disposable Windows runner required.");
        label = string.Join("-", args);
        Directory.CreateDirectory(Output);
        Directory.CreateDirectory(Work);
        Environment.SetEnvironmentVariable("PALIM_DATA", Combine(Work, "data"));
        Environment.SetEnvironmentVariable("PALIM_LANG", args[0] is "ui" or "states" ? args[1] : "en");
        try
        {
            Log("Starting");
            switch (args[0])
            {
                case "upgrade": Upgrade(); break;
                case "cli": EndToEnd(); break;
                case "unc": Unc(); break;
                case "mcp": Mcp(Enum.Parse<McpPermission>(args[1])); break;
                case "ui": Ui(args[2], args[3]); break;
                case "states": States(args[2], args[3]); break;
                case "tray": Tray(); break;
                case "crash": Crash(); break;
                case "startup": Startup(); break;
                case "editor": Editor(); break;
                case "drives": Drives(); break;
                default: throw new ArgumentException();
            }
            CloseApp();
            Log("Passed");
            return 0;
        }
        catch (Exception ex)
        {
            if (window != 0 && resident?.HasExited == false)
            {
                try { Shot("failure"); }
                catch (Exception) { Log("Failure screenshot unavailable"); }
            }
            Log($"{ex.GetType().Name} {ex.Message}\n{ex.StackTrace}");
            return 1;
        }
        finally { Stop(); }
    }

    static void Log(string message)
    {
        Console.WriteLine($"{label} {message}");
        File.AppendAllText(Combine(Output, label + ".log"), $"{DateTime.UtcNow:O} {message}\n");
    }

    static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    static void Alive() => Check(resident?.HasExited != true, "Palim exited unexpectedly");

    static void Wait(string description, Func<bool> ready, int seconds = 60)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed.TotalSeconds < seconds)
        {
            Alive();
            if (ready()) return;
            Thread.Sleep(250);
        }
        throw new TimeoutException(description);
    }

    static void Expect(string path, string text) =>
        Wait("Expected contents of " + GetFileName(path), () =>
        {
            try { return File.ReadAllText(path) == text; }
            catch (IOException) { return false; }
        });

    static Process Start(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info)!;
    }

    static void Run(string file, params string[] args)
    {
        using var child = Start(file, args);
        if (!child.WaitForExit(180000)) { child.Kill(true); throw new TimeoutException(GetFileName(file)); }
        Check(child.ExitCode == 0, GetFileName(file) + " failed");
    }

    static void CloseApp()
    {
        if (resident == null) return;
        Alive();
        Run(resident.StartInfo.FileName, "--exit");
        Check(resident.WaitForExit(15000) && resident.ExitCode == 0, "Resident shutdown failed");
        Stop();
    }

    // Emergency cleanup if a test failed with a dialog still open.
    static void Stop()
    {
        if (resident == null) return;
        if (!resident.HasExited) resident.Kill(true);
        resident.WaitForExit();
        resident.Dispose();
        resident = null;
    }

    static void Seed(McpPermission permission = McpPermission.ReadOnly, bool unc = false)
    {
        Directory.CreateDirectory(Source);
        File.WriteAllText(Combine(Source, "note.txt"), "before");
        File.WriteAllText(Combine(Source, "keep.txt"), "keep");
        var catalog = new FolderCatalog(Data) { McpPermission = permission };
        var destination = unc ? @"\\localhost\" + Copy.Replace(':', '$') : Copy;
        var profile = catalog.Propose(Source, destination, new()) with { QuietSeconds = 1, ScanIntervalSeconds = 8 };
        id = profile.Id;
        Profile = profile;
        catalog.Add(profile);
        using var engine = new BackupEngine(profile);
        engine.InitializeAsync().GetAwaiter().GetResult();
        ResidentPreferences.Save(catalog.ResumePath(id), id, true);
    }

    static void Launch(bool visible = false)
    {
        resident = Start(Combine(App, "Palim.exe"), visible ? [] : ["--background"]);
        // A CLI call without a resident can silently run locally. Require the watcher first.
        Copies("note.txt", "after");
        Wait("resident ready", () => Health() == "UpToDate");
    }

    static void Copies(string relative, string text)
    {
        File.WriteAllText(Combine(Source, relative), text);
        Expect(Combine(Copy, relative), text);
    }

    static string Health() => Cli("status", id)[0].GetProperty("Health").GetString()!;

    static JsonElement Cli(params string[] args)
    {
        Alive();
        var info = new ProcessStartInfo(Combine(App, "palim-cli.exe"))
            { UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        info.ArgumentList.Add("--json");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(60000)) { process.Kill(); throw new TimeoutException(args[0]); }
        Alive();
        Check(process.ExitCode == 0, args[0] + " failed: " + output.Result);
        return JsonSerializer.Deserialize<JsonElement>(output.Result);
    }

    static string VersionPath() => Cli("history", id).EnumerateArray()
        .First(row => row.GetProperty("RelativePath").GetString() == "note.txt" &&
                      row.GetProperty("PreservedPath").GetString() != null)
        .GetProperty("PreservedPath").GetString()!;
}
