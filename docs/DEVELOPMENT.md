# 開発メモ

- [ビルドとテスト](#ビルドとテスト)
- [コードの構成](#コードの構成)
- [仕組み](#仕組み)
- [データの置き場所](#データの置き場所)
- [リリース](#リリース)
- [CI の試験](#ci-の試験)
- [手動の結合テスト](#手動の結合テスト)

## ビルドとテスト

Windows と .NET 10 SDK が必要です。

```powershell
dotnet build -c Release
dotnet run --project tests/Palim.Tests/Palim.Tests.csproj -c Release
dotnet publish src/Palim.App/Palim.App.csproj -c Release -o artifacts/app
dotnet publish src/Palim.Cli/Palim.Cli.csproj -c Release -r win-x64 -o artifacts/app
```

- `artifacts/app/Palim.exe` は、同じフォルダーの依存ファイルと一緒に使います。
- `PALIM_DATA` に別のフォルダーを指定すると、導入済みのアプリとデータを分けて起動できます。自動起動の登録は分かれません。
- `PALIM_LANG=en` で英語の表示を確認できます。
- テストは、自分で作ったテスト用データだけを使います。実際のファイルやアプリの設定には触れません。

## コードの構成

| 場所 | 内容 |
|---|---|
| `src/Palim.Core` | コピー、復元、安全確認など、画面に依存しない部分 |
| `src/Palim.App` | WinUI 3 の画面、タスクトレイ、自動開始 |
| `src/Palim.Cli` | `palim-cli` と MCP サーバー |
| `packaging`、`scripts` | インストーラーと、その試験 |
| `scripts/ci` | 実際の Windows でアプリを動かす CI の試験 |

**画面の文字**は、コード内の日本語をキーにしています。`L.T("…")` と `L.F($"…")` で表示し、英訳は `src/Palim.Core/Translations.cs` に足します。訳の抜けはテストで検出します。

**アイコン**は `scripts/make-icons.cjs` で描きます。直したら Playwright のある環境で実行し、`src/Palim.App/*.ico` をコミットします。

## 仕組み

### 状態

```text
未初期化 -- 初回退避とコピー --> Stopped
Stopped -- 開始 --> Running
Running -- 停止 / アプリ終了 --> Stopped
Running -- コピー先の外部変更 --> NeedsReview
Stopped / Running / NeedsReview -- 復元モード開始 --> Restoring
Restoring -- 明示的に完了 --> Stopped
NeedsReview / Stopped / Restoring -- 退避付き再同期準備 --> Stopped
```

- 多くのファイルが一度に変わると、`Stopped` にして確認を待ちます。
- アプリの終了時にコピー中だったフォルダーは、次の起動で通常の開始の検査を通してから再開します。
- `Restoring` と `NeedsReview` は、再起動してもそのまま保持します。

### コピー

1. 作業元を列挙し、内容を SHA-256 で比較します。列挙の失敗は削除とみなしません。
2. 記録済みのコピー先が外部で変更されていれば、止まります。
3. 作業元に変化がないことを確認して、ローカルのステージへ保存します。
4. コピー先を排他的に開き、想定した内容のままか確認し直します。
5. コピー先の古い内容を別のファイルへ退避して照合します。
6. これから書く内容と退避先を、書き込みの記録（`sync-<ID>.jsonl`）へ1行追記してフラッシュします。
7. 同じコピー先ファイルへ書き込み、フラッシュして照合します。上書きにするのは、OneDrive の版の履歴を同じファイルに残すためです。
8. 全ファイルのあと、または途中で止まるときに、管理記録（`state.json`）と履歴をまとめて保存し、書き込みの記録を消します。

8 の前に強制終了や電源断が起きると、次の起動で書き込みの記録を管理記録へ反映します。最後の1件だけは書き終えたか分からないため、コピー先の内容と比べます。

| コピー先の内容 | 扱い |
|---|---|
| 新しい内容 | コピー済みとして記録し、履歴に載せます |
| 古い内容 | 書き込み前とみなし、次の照合でコピーし直します |
| どちらでもない | 自動の上書きを止めて確認を求めます。退避した直前の版は履歴に載せます |

コピー先を読めない間は、判断を保留して退避データの自動削除も止めます。

作業元の監視に加えて、通知の漏れに備えて定期的にも照合します（標準では、変更の 3 秒後と 5 分ごと）。

### 復元

1. 実行中のコピーの完了を待ち、状態を `Restoring` にします。
2. 復元するデータをローカルに確保してプレビューします。
3. 適用時に作業元が変わっていないことを確認し直し、対象をすべて退避してから書き込みます。

対象外のファイルは変更しません。複数ファイルの復元は一括のトランザクションではないため、途中で失敗した場合は復元モードのままになります。適用済みのファイルは退避先の記録で確認できます。

## データの置き場所

```text
folders.json                        登録したフォルダーと条件
ui.json                             画面の形
profiles/<profile-id>/state/        管理記録、書き込みの記録、history.jsonl、実行ログ、多重起動ロック
profiles/<profile-id>/state/snapshots/  スナップショット（保存場所を変えていない場合）
profiles/<profile-id>/recovery/     初回退避、上書き前の内容、復元データ
```

- 退避データの保持期間は、新規インストールでは 90 日、以前の版からの更新では無期限です。復元中は自動削除をしません。
- コピー先の管理ファイル名 `.msys-backup-*` は、以前の版が作ったコピーを引き続き使えるように、そのままにしています。

## リリース

1. 本文を `docs/releases/<版>.md` に書きます。このファイルがそのまま公開されます。
2. GitHub Actions の `Release installers` を、版を指定して手動で実行します。インストーラーの作成、試験、公開まで進みます。

`scripts/test-installer.ps1` は現在のユーザーのレジストリを変更するため、CI でだけ実行できます。

## CI の試験

push のたびに、x64 と Arm の Windows で次の試験をします。スクリーンショットと記録は、各ジョブの成果物に残ります。

| 試験 | 内容 |
|---|---|
| `tests` | `tests/Palim.Tests` |
| `installer` | 導入、更新、移動、削除と、公開済みの 1.0.0 からの更新 |
| `crash` | コピー中の強制終了とサインアウト |
| `drives` | ドライブとネットワーク共有の切断、再接続、書き込み中の取り外し、空き容量不足 |
| `startup`、`editor` | CLI や MCP と同時の起動、Vim で開いているファイル |
| `states`、`ui` | 警告、保留、確認待ち、復元、設定などの画面 |
| `cli`、`unc`、`mcp`、`tray` | CLI、ネットワーク共有、MCP の権限、通知領域 |

試験の本体は `scripts/ci`、組み合わせは `.github/workflows/build.yml` にあります。Arm で試す画面は一部です。

## 手動の結合テスト

CI で試せないものだけを、手元の Windows で確認します。

### OneDrive

OneDrive 内に専用の `_MsysBackupVerification_<日付>_<ID>` フォルダーを作り、生成したテストファイルだけをアップロードして、終了時にごみ箱へ移します。

```powershell
dotnet run --project tests/Palim.LiveTests/Palim.LiveTests.csproj -c Release -- --cloud-root '<OneDrive 同期ルートの絶対パス>' --msys-bin '<MSYS2 の usr/bin の絶対パス>'
```

以前の版で、初回コピー、更新、アプリ内の復元、OneDrive が同期済みと報告することを確認しています。OneDrive のバージョン履歴画面から戻す操作と、クラウドからの再ダウンロードは確認していません。
