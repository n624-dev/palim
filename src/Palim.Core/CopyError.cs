using System.ComponentModel;

namespace Palim.Core;

public enum CopyLocation { Source, Destination, Local }

public static class CopyError
{
    private sealed record Context(string RelativePath, CopyLocation Location);

    // Annotate without wrapping or handling the exception. In particular, recovery and
    // enumeration failures must still abort a scan, even for sharing violations.
    internal static void At(Exception error, string relative, CopyLocation location)
    {
        error.Data[typeof(Context)] ??= new Context(relative, location);
    }

    internal static int Code(Exception error)
    {
        if (error is UnauthorizedAccessException) return 5;
        if (error is IOException { HResult: 11 } && !OperatingSystem.IsWindows()) return 32;
        var code = error is Win32Exception native ? native.NativeErrorCode : error.HResult;
        return (uint)code >> 16 == 0x8007 ? code & 0xffff : code;
    }

    public static string Describe(Exception error, string? relative = null, CopyLocation location = CopyLocation.Destination,
        bool retrying = false)
    {
        if (error is SafetyException or SourceRestoringException) return error.Message;
        if (error.Data[typeof(Context)] is Context context)
        {
            relative ??= context.RelativePath;
            location = context.Location;
        }
        relative ??= location switch
        {
            CopyLocation.Source => L.T("コピー元"),
            CopyLocation.Local => L.T("このPC"),
            _ => L.T("コピー先")
        };
        var original = error is Win32Exception native ? native.NativeErrorCode : error.HResult;
        return Code(error) switch
        {
            32 or 33 => L.F($"{relative} は別のアプリが使用中です。閉じるとコピーします。"),
            5 => L.F($"{relative} へのアクセスが拒否されました。権限を確認してください。"),
            39 or 112 when location == CopyLocation.Destination => retrying
                ? L.T("コピー先の空き容量が足りません。空きができると再開します。")
                : L.T("コピー先の空き容量が足りません。"),
            39 or 112 => retrying
                ? L.T("このPCの空き容量が足りません。空きができると再開します。")
                : L.T("このPCの空き容量が足りません。"),
            2 or 3 or 15 or 21 when location == CopyLocation.Source => L.T("コピー元のフォルダーが見つかりません。移動や削除をしていないか確認してください。"),
            2 or 3 or 15 or 21 when location == CopyLocation.Destination => L.T("コピー先が見つかりません。ドライブの接続を確認してください。"),
            51 or 53 or 54 or 55 or 59 or 64 or 67 or 121 or 1203 or 1222 or 1231 or 1232 or 1236 or 2250 =>
                retrying ? L.T("ネットワークに接続できません。つながると再開します。") : L.T("ネットワークに接続できません。"),
            65 or 86 or 1219 or 1244 or 1326 or 1327 or 1330 or 1331 or 1385 or 1909 =>
                L.T("ネットワークの共有にサインインできません。エクスプローラーで開いて確認してください。"),
            206 => L.F($"{relative} はパスが長すぎます。名前かフォルダーの階層を短くしてください。"),
            223 => L.F($"{relative} は大きすぎて、このコピー先に保存できません。"),
            19 => L.T("コピー先が書き込み禁止になっています。"),
            23 or 27 or 29 or 30 or 31 or 1117 or 1392 or 1393 =>
                L.F($"{relative} の読み書きに失敗しました。ドライブに問題がないか確認してください。"),
            362 => L.F($"OneDrive などの同期アプリが動いていないため、{relative} を読めません。起動してください。"),
            225 or 226 => L.F($"ウイルス対策ソフトが {relative} の処理を止めました。"),
            _ => L.F($"{relative} をコピーできませんでした。") + Environment.NewLine + $"{error.Message} (0x{original:X8})"
        };
    }
}
