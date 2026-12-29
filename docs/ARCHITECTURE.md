# Lhamiel アーキテクチャドキュメント

## 概要

LhamielはWindows向けのアーカイブ圧縮・展開デスクトップアプリ。Avalonia 12 + MVVM（CommunityToolkit.Mvvm）で構築。UIは日本語で17言語対応。

## 技術スタック

- **フレームワーク**: .NET 11.0
- **UIフレームワーク**: Avalonia 12（AXAML、compiled bindings）
- **圧縮ライブラリ**: 1llum1n4t1s.Sevenzip（7z.dll ラッパー）。LHA/LZH は Kagayoi.UnLhaRe（unlhare.dll）
- **MVVM**: CommunityToolkit.Mvvm（`[ObservableProperty]` ソースジェネレーター）
- **自動更新**: Velopack（2 系統運用: `Program.cs --update-check` サイレント CLI 経路 + `App.Check4Update` UI 経路（VelopackUpdateDialog.Avalonia ダイアログ））
- **テーマ**: FluentTheme
- **ビルド**: Native AOT 対応（`PublishAot=true`）

## レイヤー構造

```
┌─────────────────────────────────────┐
│        View Layer (UI)              │
│  - MainWindow.axaml                 │
│  - ProgressWindow.axaml             │
│  - FileConflictDialog.axaml         │
│  - DiskSpaceDialog.axaml            │
└──────────────┬──────────────────────┘
               │
┌──────────────┴──────────────────────┐
│      ViewModel Layer                │
│  - MainWindowViewModel              │
└──────────────┬──────────────────────┘
               │
┌──────────────┴──────────────────────┐
│      Utility Layer (Business Logic) │
│  - ArchiveProcessor（オーケストレーター）│
│  - ArchiveExtractor（展開）         │
│  - ArchiveCompressor（圧縮）        │
│  - ArchiveErrorHandler（エラー分類）│
│  - DiskSpaceChecker（容量チェック） │
│  - Settings / SettingsManager       │
│  - Logger                           │
└──────────────┬──────────────────────┘
               │
┌──────────────┴──────────────────────┐
│    Infrastructure Layer             │
│  - FileAssociation（レジストリ）    │
│  - FileIconHelper（Shell API）      │
│  - ShortcutCreator（COM）           │
│  - StartupRegistration（HKCU\Run）  │
│  - ShellContextMenu（Win11/従来メニュー）│
│  - PathValidator                    │
│  - NativeLibraryManager（7z.dll）   │
│  - IpcService（Named Pipe）         │
│  - MotwPropagator（Zone.Identifier）│
│  - CrashHandler（MiniDump）         │
│  - TempCleanup（一時ファイル掃除）  │
│  - UpdateChecker（Velopack サイレント）│
│  - App.Check4Update（VelopackUpdateDialog UI）│
│  - LhamielUpdateStrings（IUpdateDialogStrings）│
└─────────────────────────────────────┘
```

## 主要コンポーネント

### View Layer

| ファイル | 責務 |
|---------|------|
| `MainWindow.axaml` | メインウィンドウ。D&D、設定画面（タブ切替） |
| `ProgressWindow.axaml` | 展開/圧縮の進捗表示。キャンセル機能、ディスク容量警告表示 |
| `FileConflictDialog.axaml` | ファイル衝突解決。展開時（2ペイン比較）と圧縮時（グリッドリスト）の両モード |
| `ArchiveOverwriteDialog.axaml` | 圧縮の出力先アーカイブが既存のときの上書き確認（上書き／キャンセル） |
| `DiskSpaceDialog.axaml` | ディスク容量不足時の一時停止・再開/キャンセル |
| `PasswordDialog.axaml` | パスワード保護アーカイブの入力ダイアログ。誤入力時は再試行表示、最大 3 回で自動キャンセル |

### ViewModel Layer

`MainWindowViewModel` — 全設定バインディング、D&Dからの処理振り分け、フォルダオープン

### Utility Layer

| クラス | 責務 |
|--------|------|
| `ArchiveProcessor` | オーケストレーター。展開/圧縮の判定、並列処理制御（SemaphoreSlim） |
| `ArchiveExtractor` | 展開ロジック。スマート解凍（二重フォルダ防止）、一時フォルダ方式 |
| `ArchiveCompressor` | 圧縮ロジック。ファイルスキャン、衝突検出、リネーム解決 |
| `ArchiveErrorHandler` | エラー分類（Critical/Recoverable/Warning） |
| `DiskSpaceChecker` | 事前容量チェック + 定期監視（10秒間隔） |
| `Settings` / `SettingsManager` | JSON設定。シングルトン管理、`MutateAndSave` で atomic 更新（Round 3c で追加） |
| `IpcService` | Named Pipe による二重起動引数の引き継ぎ。`PipeOptions.CurrentUserOnly` |
| `MotwPropagator` | 展開後ファイルへ Zone.Identifier ADS 伝播 |
| `CrashHandler` | 未処理例外時の MiniDump 生成 |
| `TempCleanup` | 起動時に `%TEMP%\Lhamiel_Temp_*` の残骸を MinAge=30 分超で削除 |
| `App.Check4Update` | Velopack 自動更新の UI 経路。`Settings.Check4UpdatesOnStartup=true` で起動時 + 「アップデート確認」ボタンから手動起動。`VelopackUpdateDialog.UpdateDialogWindow` 経由 |
| `LhamielUpdateStrings` | `VelopackUpdateDialog.IUpdateDialogStrings` の Lhamiel 実装（シングルトン、`App.Text` 動的解決） |
| `UpdateChecker` | Velopack 自動更新のサイレント CLI 経路 (`--update-check`)。`StartupRegistration` の HKCU\Run 経由で Windows ログイン時に起動 |

詳細なクラス責務は [DESIGN.md](../DESIGN.md#major-components-and-responsibilities) を参照（こちらが single source of truth）。

## データフロー

### 展開フロー

```
D&D → MainWindowViewModel.ProcessDroppedPathsAsync
  → CompressionWorkerLauncher.RunExtractionAsync（書庫ごとに展開 worker プロセスを起動）
  → worker 内: ArchiveProcessor（LZH は UnLhaRe、他は 7z.dll）
    → GetArchiveStructureInfo（構造解析。書庫を含まない EXE は非対応として失敗）
    → 圧縮済み TAR（.tar.gz・.tgz 等）: StageInnerTarAsync で外側を一時フォルダーへ展開し、以降は中の TAR を対象にする
      （中身が TAR でなければ元のファイルのまま続ける）
    → 出力先決定:
        CreateArchiveNameFolder=ON:
          ルートフォルダがアーカイブ名と一致 → フォルダ作成スキップ（baseDir直接展開）
          それ以外 → baseDir/アーカイブ名/ を作成して展開
        CreateArchiveNameFolder=OFF:
          常に baseDir
    → DiskSpaceChecker.EnsureDiskSpaceAsync（容量チェック）
    → 既存ファイルあり？ → ExtractViaTempFolderAsync:
        一時フォルダに展開 → 衝突検出 → FileConflictDialog → 選択的移動
      既存ファイルなし？ → ExtractArchive（直接展開）
        └─ 暗号化エントリ検出時:
           ArchiveReader が ICryptoGetTextPassword コールバック発火
             → AsyncPasswordQuery → PasswordDialog.ShowFromBackgroundAsync
               → OK: パスワードを 7z.dll に返却 / NG: 次回再試行（最大 3 回）
               → Cancel or 上限超過: userCancelledPassword=1 → EncryptionException を
                 OperationCanceledException に変換して上位へ伝搬
```

### 圧縮フロー

```
D&D → MainWindowViewModel.ProcessDroppedPathsAsync
  → CompressionWorkerLauncher.RunAsync（圧縮 worker プロセスを起動）
  → worker 内: CompressMultipleAsOne かつ複数入力?
    YES → ArchiveProcessor.CompressMergedAsync
      → ScanSourceFiles（DirectoryStructureMode適用）
      → DetectConflicts → 衝突あり？ → FileConflictDialog
      → ArchiveCompressor.CompressFilesCoreAsync
    NO → ArchiveProcessor.CompressItemsAsync
      → 各ファイルに CompressItemAsync（ScanSourceFiles → DetectConflicts → 衝突あり？ → FileConflictDialog）→ ArchiveCompressor.CompressFilesCoreAsync
```

圧縮・展開は受付ごとに別プロセス（worker）で行い、起動元は受付時の設定スナップショットを渡す。`CompressFilesCoreAsync` は LZH なら UnLhaRe、それ以外は 7z.dll で書き出す。

展開は出力先と同じボリュームの一時フォルダーへ書き出してから展開先へ移す。置き場所は出力先の親、出力先の中（出力先のボリュームを GUID で特定できないネットワーク共有などでは親より先）、同じボリュームの `%TEMP%` の順に選び、`%TEMP%` が別ボリュームなら失敗にする。展開先に既存ファイルがあるときは、その手前でもう一段の一時フォルダーへ展開し、衝突を選んでから移す。

## ファイル衝突解決

`FileConflictDialog` が展開・圧縮両方の衝突を統合処理:

- **展開時（2ペイン）**: 左「現在の場所」右「宛先の場所」でファイル比較。ヘッダーチェックで一括選択
- **圧縮時（グリッド）**: 同名ファイルをグループ表示。グループヘッダーチェックで一括選択。「すべて残す」はスキップの状態に関係なく全件を選んで確定し、2件目以降に番号を付ける
- **スキップ機能**: 日付とサイズが同じファイルを飛ばす。展開では既存のファイルを残し、圧縮では先頭の1件をアーカイブに入れる（フォルダーは同じとみなさない）

出力アーカイブが既に存在する圧縮の上書き確認は `ArchiveOverwriteDialog`（`CanOverwriteFromBackgroundAsync(sourcePaths, outputPath, owner)`）が担当する。既存ファイルと新しく圧縮する内容（名前・更新日時・圧縮前の合計サイズとファイル数。合計は背景で列挙しリパースポイントを辿らない）を示し、「上書き」だけが true、Esc・×・キャンセルは false を返す。

## ローカライズ

17言語対応。`Resources/Locales/*.axaml` で ResourceDictionary 方式。
`App.SetLocale()` で実行時切替。`App.Text(key)` で文字列取得（自動で `Text.` プレフィックス付与）。

## CI/CD

リリースは版タグで起動する CI の `.github/workflows/release.yml` が行う。署名・R2 配信・再開の手順は [DESIGN.md の Local signed releases to R2](../DESIGN.md#local-signed-releases-to-r2) と [Update and release](../DESIGN.md#update-and-release) を正本とする。ここには DESIGN.md にない補足だけを置く。

- **PRビルド**: `.github/workflows/dotnet-build.yml`
- **バージョン**: `Directory.Build.props` の `<Version>` タグで一元管理

## Velopack 自動更新 (配信戦略)

配信元・配信フロー・旧クライアント向け踏み台の扱いは [DESIGN.md の Update and release](../DESIGN.md#update-and-release) と [Local signed releases to R2](../DESIGN.md#local-signed-releases-to-r2) を Single Source of Truth として参照する。以下は DESIGN.md にない実装上の補足。

- **配信バケット**: Cloudflare R2 の `lhamiel-updates` バケットを `https://lhamiel.kagayoi.com` で公開している。
- **旧ドメインからの移行理由**: 旧 `lhamiel.1llum1n4t1.com` はクラウド/企業 egress の SNI フィルタで false positive を起こすため、中立ドメイン `kagayoi.com` に移行した。旧 GithubSource クライアントは v1.0.167 以下。
- **2 系統経路**: (1) `Program.cs --update-check` サイレント CLI 経路（`StartupRegistration` HKCU\Run から発火、UI 無し）、(2) `App.Check4Update` UI 経路（`VelopackUpdateDialog.Avalonia` 経由、`Check4UpdatesOnStartup=true` で起動時自動 + メニューから手動）。適用はインストール先の全プロセスを強制終了するため、(1) は他のプロセスが動作中なら見送り、(2) はダウンロード後に圧縮・展開が終わるまで待ってから適用する（待つ間は画面を閉じて取り消せる）。適用の判定から差し替えの完了までは `UpdateApplyGate` が新しい圧縮・展開の開始を止めるので、処理が途中で終了されることはない。
- **配信元固定の根拠**: `Settings.UpdateBaseUrl` は `[JsonIgnore]` + getter-only でハードコード固定 (`CanonicalUpdateBaseUrl`)、settings.json 改竄経由の悪意ある第三者ホスト誘導を防ぐ。
