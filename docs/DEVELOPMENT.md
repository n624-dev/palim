# 開発メモ

## ビルドとテスト

Windows と .NET 10 SDK が必要です。

```powershell
dotnet build -c Release
dotnet run --project tests/Palim.Tests/Palim.Tests.csproj -c Release
dotnet publish src/Palim.App/Palim.App.csproj -c Release -o artifacts/app
dotnet publish src/Palim.Cli/Palim.Cli.csproj -c Release -r win-x64 -o artifacts/app
```

`artifacts/app/Palim.exe` は、同じディレクトリの依存ファイルと一緒に使います。環境変数 `PALIM_DATA` に別のフォルダーを指定すると、導入済みのアプリと設定を分けて起動できます。

テストは、自分で作ったテスト用データだけを使います。実際のユーザーのファイルやアプリ設定には触れません。

| 場所 | 内容 |
|---|---|
| `src/Palim.Core` | コピー、復元、安全確認（画面に依存しない部分） |
| `src/Palim.App` | WinUI 3 の画面、タスクトレイ、自動開始 |
| `packaging`、`scripts` | Inno Setup のインストーラーと、その試験 |

インストーラーは GitHub Actions の `Release installers` を、版を指定して手動で実行すると作成・公開します。`scripts/test-installer.ps1` は現在のユーザーのレジストリを変更するため、CI でだけ実行できます。 リリースの本文は `docs/releases/<版>.md` をそのまま使います。先に書かないと実行は失敗します。

画面の文字は、コード内の日本語をキーにしています。`L.T("…")` と `L.F($"…")` で表示し、英語は `src/Palim.Core/Translations.cs` にあります。訳の抜けはテストで検出します。`PALIM_LANG=en` で英語の表示を確認できます。

## 状態

```text
未初期化 -- 初回退避とコピー --> Stopped
Stopped -- 開始 --> Running
Running -- 停止 / アプリ終了 --> Stopped
Running -- コピー先の外部変更 --> NeedsReview
Stopped / Running / NeedsReview -- 復元モード開始 --> Restoring
Restoring -- 明示的に完了 --> Stopped
NeedsReview / Stopped / Restoring -- 退避付き再同期準備 --> Stopped
```

アプリの終了時にコピー中だったフォルダーは、次の起動で通常の開始の検査を通してから再開します。`Restoring` と `NeedsReview` はそのまま保持します。

## コピー

1. 作業元を列挙し、内容を SHA-256 で比較します。列挙の失敗は削除とみなしません。
2. 記録済みのコピー先が外部で変更されていれば、止まります。
3. 作業元に変化がないことを確認して、ローカルのステージへ保存します。
4. コピー先を排他的に開き、想定した内容のままか再確認します。
5. コピー先の旧内容を別のファイルへ退避して照合します。
6. 同じコピー先ファイルへ書き込み、フラッシュして照合します。上書きにするのは、OneDrive の版の履歴を同じファイルに残すためです。
7. ファイルごとに管理記録を更新します。

6 と 7 の間でプロセス停止や電源断が起きると、次回はコピー先と記録が一致しないため、自動の上書きを止めます。旧内容は退避先に残ります。

作業元の監視に加えて、通知の漏れに備えて定期的にも照合します（標準では、変更の 3 秒後と 5 分ごと）。

## 復元

開始時は現在のコピーの完了を待ち、状態を `Restoring` にします。プレビューで復元するデータをローカルに確保し、適用時に作業元が変わっていないことを再確認して、対象をすべて退避してから書き込みます。対象外のファイルは変更しません。

複数ファイルの復元は一括のトランザクションではありません。途中で失敗した場合は復元モードのままになり、退避先の記録で適用済みのファイルを確認できます。

## データ

```text
folders.json                      登録したフォルダーと条件
ui.json                           画面の形
profiles/<profile-id>/state/      管理記録、実行ログ、多重起動ロック
profiles/<profile-id>/recovery/   初回退避、上書き前の内容、復元データ
```

退避データの保持期間は新規インストールでは 90 日、以前の版からの更新では無期限です。復元中も削除予定の容量と件数を計算しますが、自動削除は行いません。

コピー先の管理ファイル名 `.msys-backup-*` は、以前の版が作ったコピーを引き続き使えるようにそのままにしています。

## OneDrive との結合テスト

手動でだけ実行します。OneDrive 内に専用の `_MsysBackupVerification_<日付>_<ID>` フォルダーを作り、生成したテストファイルだけをアップロードして、終了時にごみ箱へ移します。

```powershell
dotnet run --project tests/Palim.LiveTests/Palim.LiveTests.csproj -c Release -- --cloud-root '<OneDrive 同期ルートの絶対パス>' --msys-bin '<MSYS2 の usr/bin の絶対パス>'
```

以前の版で、初回コピー、更新、アプリ内の復元、OneDrive が同期済みと報告することを確認しています。OneDrive のバージョン履歴画面から戻す操作と、クラウドからの再ダウンロードは確認していません。
