using System.Text.Json;

namespace Palim.Core;

/// <summary>One UTF-8 JSON-RPC message per line. Only the tools capability is advertised.</summary>
public sealed class McpServer(Func<BackupCommand, Task<JsonElement>> send)
{
    public const string ProtocolVersion = "2025-11-25";
    private bool initialized;

    public async Task RunAsync(TextReader input, TextWriter output)
    {
        while (await input.ReadLineAsync() is { } line)
        {
            var response = await RespondAsync(line);
            if (response != null)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(response));
                await output.FlushAsync();
            }
        }
    }

    private async Task<object?> RespondAsync(string line)
    {
        JsonElement? id = null;
        object Error(int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
        object Result(object result) => new { jsonrpc = "2.0", id, result };
        JsonElement request;
        try { request = JsonSerializer.Deserialize<JsonElement>(line); }
        catch (JsonException) { return Error(-32700, L.T("JSON が不正です。")); }
        if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("jsonrpc", out var rpc)
            || rpc.ValueKind != JsonValueKind.String || !rpc.ValueEquals("2.0"u8) || !request.TryGetProperty("method", out var method)
            || method.ValueKind != JsonValueKind.String)
            return Error(-32600, L.T("コマンドが不正です。"));
        if (!request.TryGetProperty("id", out var key)) return null;
        if (key.ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
            return Error(-32600, L.T("コマンドが不正です。"));
        id = key;
        request.TryGetProperty("params", out var parameters);
        try
        {
            switch (method.GetString())
            {
                case "initialize":
                    initialized = true;
                    return Result(new
                    {
                        protocolVersion = ProtocolVersion, capabilities = new { tools = new { } },
                        serverInfo = new { name = "palim-cli", version = typeof(McpServer).Assembly.GetName().Version!.ToString() }
                    });
                case "ping": return Result(new { });
                case "tools/list" when initialized:
                    var names = await send(new BackupCommand("tools", Mcp: true));
                    return Result(new { tools = names.EnumerateArray().Select(n => Describe(n.GetString()!)).ToArray() });
                case "tools/call" when initialized:
                    var name = parameters.GetProperty("name").GetString();
                    if (name == null || name == "tools") return Error(-32602, L.T("コマンドが不正です。"));
                    parameters.TryGetProperty("arguments", out var args);
                    string? folder = null, version = null;
                    var yes = false;
                    if (args.ValueKind != JsonValueKind.Undefined)
                    {
                        foreach (var arg in args.EnumerateObject())
                            switch (arg.Name)
                            {
                                case "folder": folder = arg.Value.GetString(); break;
                                case "version" when name is "read" or "diff" or "restore": version = arg.Value.GetString(); break;
                                case "yes" when name == "restore": yes = arg.Value.GetBoolean(); break;
                                default: return Error(-32602, L.T("コマンドが不正です。"));
                            }
                    }
                    if ((name != "status" && folder == null) || (name is "read" or "diff" or "restore" && version == null))
                        return Error(-32602, L.T("コマンドが不正です。"));
                    try
                    {
                        var value = await send(new BackupCommand(name, folder, version, yes, Mcp: true));
                        return Result(Content(value.GetRawText(), false));
                    }
                    catch (Exception error) { return Result(Content(CopyError.Describe(error), true)); }
                default: return Error(-32601, L.T("コマンドが不正です。"));
            }
        }
        catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException)
        {
            return Error(-32602, L.T("コマンドが不正です。"));
        }
        catch (Exception error) { return Error(-32603, CopyError.Describe(error)); }
    }

    private static object Content(string text, bool isError) => new { content = new[] { new { type = "text", text } }, isError };

    private static object Describe(string name)
    {
        var properties = new Dictionary<string, object>
        {
            ["folder"] = new { type = "string", description = "status[].Id" }
        };
        if (name is "read" or "diff" or "restore")
            properties["version"] = new { type = "string", description = "history[].PreservedPath" };
        if (name == "restore") properties["yes"] = new { type = "boolean", @const = true, description = L.T("復元の確認") };
        var required = name == "status" ? Array.Empty<string>() : properties.Keys.ToArray();
        var description = name switch
        {
            "status" => L.T("バックアップの状態とフォルダー ID を表示します。"),
            "history" => L.T("履歴と退避した版の一覧を表示します。"),
            "read" => L.T("退避したテキストを読み取ります（最大 256 KiB）。"),
            "diff" => L.T("退避した版と現在の作業元を比較します。"),
            "backup" => L.T("今すぐバックアップを実行します。"),
            "pause" => L.T("一時停止"),
            "resume" => L.T("再開"),
            "verify" => L.T("整合性を確認"),
            _ => L.T("現在の内容を退避して指定した版に戻し、自動コピーを停止します。")
        };
        return new { name, description, inputSchema = new { type = "object", properties, required, additionalProperties = false } };
    }
}
