using System.Text;
using System.Text.Json;
using Palim.Core;

Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
var directory = Environment.GetEnvironmentVariable("PALIM_DATA");
if (string.IsNullOrEmpty(directory))
{
    var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    directory = Path.Combine(local, "Palim");
    var legacy = Path.Combine(local, "MsysOneDriveBackup");
    if (!Directory.Exists(directory) && Directory.Exists(legacy)) directory = legacy;
}
Task<JsonElement> Send(BackupCommand command) => CommandPipe.SendAsync(directory, command);

if (args is ["mcp"])
{
    await new McpServer(Send).RunAsync(Console.In, Console.Out);
    return 0;
}

var json = args.Contains("--json");
var yes = args.Contains("--yes");
var words = args.Where(a => a is not ("--json" or "--yes")).ToArray();
const string usage = """
    palim-cli [--json] list | status [ID]
    palim-cli [--json] pending|history|backup|pause|resume|verify ID
    palim-cli [--json] read|diff ID PreservedPath
    palim-cli [--json] restore ID PreservedPath --yes
    palim-cli mcp
    """;
if (words is [] or ["--help"] or ["-h"])
{
    Console.WriteLine(usage);
    return 0;
}
try
{
    BackupCommand command = words switch
    {
        ["list"] or ["folders"] or ["list", "folders"] => new("list"),
        ["status"] => new("status"),
        ["status" or "pending" or "history" or "backup" or "pause" or "resume" or "verify", var id] => new(words[0], id),
        ["read" or "diff" or "restore", var id, var version] => new(words[0], id, version, yes),
        _ => throw new SafetyException(L.T("コマンドが不正です。") + Environment.NewLine + usage)
    };
    var result = await Send(command);
    if (!json && result.ValueKind == JsonValueKind.Array)
    {
        foreach (var row in result.EnumerateArray())
        {
            if (command.Name == "history")
                Console.WriteLine($"{row.GetProperty("TimeUtc")}  {row.GetProperty("RelativePath")}  {row.GetProperty("PreservedPath")}");
            else if (command.Name == "pending")
                Console.WriteLine($"{row.GetProperty("RelativePath")}  {row.GetProperty("Reason")}");
            else
            {
                Console.WriteLine($"{row.GetProperty("Id")}  {row.GetProperty("SourceDirectory")} → {row.GetProperty("BackupDirectory")}");
                if (row.TryGetProperty("Health", out var health))
                {
                    var waiting = row.TryGetProperty("PendingCount", out var count) ? count.GetInt32() : 0;
                    var label = health.GetString() switch
                    {
                        "Paused" => L.T("一時停止中"),
                        "UpToDate" when waiting > 0 => FolderSession.WaitingText(waiting),
                        "UpToDate" => L.T("最新です"),
                        "Copying" => L.T("コピー中…"),
                        "Restoring" => L.T("復元の途中です"),
                        _ => L.T("確認が必要です")
                    };
                    var detail = row.GetProperty("Problem").GetString();
                    if (waiting > 0 && health.GetString() != "UpToDate")
                        detail ??= L.F($"{waiting} 件のファイルのコピーを保留しています。");
                    Console.WriteLine($"  {label}  {detail}");
                }
            }
        }
    }
    else if (!json && command.Name == "read") Console.Write(result.GetProperty("text").GetString());
    else if (!json && command.Name == "diff" && result.GetProperty("Lines").GetArrayLength() > 0)
    {
        foreach (var line in result.GetProperty("Lines").EnumerateArray())
        {
            var prefix = line.GetProperty("Kind").GetString() switch { "Added" => "+", "Removed" => "-", _ => " " };
            Console.WriteLine(prefix + line.GetProperty("Text").GetString());
        }
    }
    else Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions
    {
        WriteIndented = !json, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    }));
    return 0;
}
catch (Exception error)
{
    if (json) Console.WriteLine(JsonSerializer.Serialize(new { error = CopyError.Describe(error) }));
    else Console.Error.WriteLine(CopyError.Describe(error));
    return 1;
}
